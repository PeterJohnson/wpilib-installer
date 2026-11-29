"""Required native lifecycle gate: two signed fixture bundles and a real version upgrade."""
import argparse
import json
from pathlib import Path
import shutil
import sys

from installer_tooling.bundle_publication import paths, prepare_bundle, render_page
from installer_tooling.common import atomic_json
from installer_tooling.demo import create, write_spec
from installer_tooling.offline_acceptance import check_candidate, host_target
from installer_tooling.publication_storage import Object
from installer_tooling.repository import publish
from installer_tooling.registry_updates import publish_registry


DOCUMENTATION = "org.wpilib.fixture.documentation"
NATIVE_TOOL = "org.wpilib.fixture.native"


def mixed_catalog(demo, registry, source, ifw, revision):
    """Add real entry-point shapes without impersonating an SDK/tool release.

    The copied interpreter is only a native executable-header fixture. We never
    run it or claim that this proves compiler or standalone Python functionality.
    Its version and bytes remain fixed while the documentation changes versions.
    """
    spec = json.loads((demo / "specs/core-1.json").read_text())
    spec["revision"] = revision + 1
    base = demo / "specs/payloads"
    native = base / "native-entry"
    executable = "fixture/bin/native-tool" + (".exe" if sys.platform == "win32" else "")
    if not native.exists():
        path = native / executable
        path.parent.mkdir(parents=True)
        shutil.copy2(Path(sys.executable).resolve(), path)
    docs = base / f"documentation-{revision}"
    entry = "fixture/documentation/index.html"
    (docs / entry).parent.mkdir(parents=True)
    (docs / entry).write_text(f"<h1>Fixture documentation {revision}</h1>")
    # The gate must verify that the revision-1-only file disappears on upgrade.
    (docs / f"fixture/documentation/revision-{revision}.txt").write_text(str(revision))
    notice = [{"name": "Acceptance fixture", "text": "Synthetic acceptance fixture; not an SDK release."}]
    spec["packages"].extend([
        {"id": NATIVE_TOOL, "name": "Native entry-point fixture", "version": "1.0.0",
         "description": "Native binary structure fixture; never executed", "licenses": notice,
         "dependencies": {}, "payload": native.relative_to(demo / "specs").as_posix(),
         "upstream": {"executable": executable}},
        {"id": DOCUMENTATION, "name": "Documentation entry-point fixture", "version": f"{revision}.0.0",
         "description": "Local documentation fixture", "licenses": notice,
         "dependencies": {}, "payload": docs.relative_to(demo / "specs").as_posix(),
         "upstream": {"tag": f"fixture-{revision}", "entry_point": entry}},
    ])
    if revision == 1:
        registry["repositories"]["core"]["components"].extend([DOCUMENTATION, NATIVE_TOOL])
        registry["profiles"]["documentation-fixture"] = [DOCUMENTATION]
        registry["profiles"]["native-fixture"] = [NATIVE_TOOL]
        atomic_json(demo / "registry.json", registry)
        publish_registry(registry, source, demo / "keys/registry.pem", 2,
                         demo / "store" / registry["target"] / "registry")
    spec_path = demo / "specs" / f"mixed-core-{revision}.json"
    atomic_json(spec_path, spec)
    publish(spec_path, demo / "store", demo / "keys/core.pem", registry, ifw)


def fixture(ifw, root, report):
    root = Path(root).resolve()
    if root.exists():
        raise ValueError("Fixture workspace must be new")
    target = host_target()
    demo = root / "demo"
    registry = create(demo, target, ifw, enable_tuf=True)
    source_path = demo / "registry-source.json"
    source = json.loads(source_path.read_text())
    mixed_catalog(demo, registry, source, ifw, 1)
    key = demo / "keys/bundle.pem"
    public = root / "public"
    public.mkdir()

    class Origin:
        def get(self, name):
            path = public / name
            return Object(path.read_bytes(), "fixture") if path.exists() else None

    initial = prepare_bundle(source, Origin(), key, root / "cache", root / "initial", public.as_uri(), initialize=True)
    record = initial["current"]
    publication = record["publication"]["signed"]
    destination = public / paths(publication)["bundle"]
    destination.parent.mkdir(parents=True)
    shutil.copyfile(root / "initial/current" / (publication["id"] + ".zip"), destination)
    (public / "index.html").write_bytes(render_page({"current": record}))
    spec = write_spec(demo / "specs", "elastic", target, 2)
    publish(spec, demo / "store", demo / "keys/elastic.pem", registry, ifw)
    mixed_catalog(demo, registry, source, ifw, 2)
    candidate = root / "candidate"
    prepare_bundle(source, Origin(), key, root / "cache", candidate, public.as_uri())
    result = check_candidate(candidate, source_path, ifw, root / "native", report)
    if result["inventory"]["org.wpilib.elastic"] != "2.0.0":
        raise ValueError("Fixture did not exercise a real component version upgrade")
    if result["inventory"][DOCUMENTATION] != "2.0.0":
        raise ValueError("Fixture did not upgrade its documentation component")
    if result["package_validation"][DOCUMENTATION]["checks"] != ["owned-files", "entry-point"]:
        raise ValueError("Fixture did not validate the installed documentation entry point")
    native = result["package_validation"][NATIVE_TOOL]
    if target.split("-")[1] not in native["native"]["architectures"]:
        raise ValueError("Fixture did not validate the standalone native executable")
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--ifw", type=Path, required=True)
    parser.add_argument("--work", type=Path, required=True)
    parser.add_argument("--report", type=Path, required=True)
    args = parser.parse_args()
    fixture(args.ifw, args.work, args.report)


if __name__ == "__main__":
    main()
