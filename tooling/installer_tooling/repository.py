"""Independent publisher snapshots and conservative cross-repository selection."""
from __future__ import annotations

from contextlib import contextmanager
from dataclasses import dataclass
import itertools
import hashlib
import json
from pathlib import Path
import re
import shutil
import tempfile
import xml.etree.ElementTree as ET

from .common import (TARGETS, atomic_json, cached_file, canonical, digest, read_json_url,
                     resource_url, run, safe_path, sign, verify, version)
from .registry import validate_registry
from .dependencies import bounds, satisfies, qt_expressions
from .payload import inventory as payload_inventory, validate_records, validate_ownership


@contextmanager
def publication_lock(directory):
    directory = Path(directory)
    directory.mkdir(parents=True, exist_ok=True)
    lock = directory / ".publication-lock"
    try:
        lock.mkdir()
    except FileExistsError as exc:
        raise ValueError(f"Publication already in progress: {directory}") from exc
    try:
        yield
    finally:
        lock.rmdir()


def tool(ifw, name):
    directory = Path(ifw)
    if (directory / "bin").exists():
        directory /= "bin"
    exe = directory / (name + (".exe" if __import__("os").name == "nt" else ""))
    if not exe.is_file():
        raise ValueError(f"Missing Qt IFW tool: {exe}")
    return exe.resolve()


def xml_file(root, path):
    ET.indent(root)
    ET.ElementTree(root).write(path, encoding="utf-8", xml_declaration=True)


def validate_packages(packages, allowed):
    ids, files = set(), set()
    for p in packages:
        name = p["id"]
        if name not in allowed or name in ids or not re.fullmatch(r"[a-z][a-z0-9.]+", name):
            raise ValueError(f"Unauthorized or duplicate component: {name}")
        ids.add(name)
        version(p["version"])
        if "licenses" in p:
            from .package_licenses import validate as validate_licenses
            validate_licenses(p["licenses"])
        for dep, constraint in p.get("dependencies", {}).items():
            if not re.fullmatch(r"[a-z][a-z0-9.]+", dep):
                raise ValueError(f"Invalid dependency ID: {dep}")
            bounds(constraint)
        if "file_records" in p:
            validate_records(p["file_records"])
            if set(p["file_records"]) != set(p["owned_files"]):
                raise ValueError("Payload records differ from component ownership")
        for filename in p["owned_files"]:
            safe_path(filename)
            folded = filename.casefold()
            if folded in files:
                raise ValueError(f"Conflicting ownership: {filename}")
            files.add(folded)
    validate_ownership(files)


def publish(spec_path, store, key, registry, ifw, *, tuf_keys=None, update_tuf=True, external_inputs=None):
    """Build a complete immutable publisher revision; other publishers are untouched."""
    spec_path = Path(spec_path).resolve()
    spec = json.loads(spec_path.read_text())
    external_inputs = external_inputs or {}
    if set(external_inputs) - {p['external_archive']['sha256'] for p in spec['packages'] if 'external_archive' in p}:
        raise ValueError('Supplied external archive is not part of this publisher snapshot')
    if spec.get("requires_composition"):
        raise ValueError("Recipe fragment requires complete publisher composition before publication")
    validate_registry(registry)
    publisher, target = spec["publisher"], spec["target"]
    if publisher not in registry["repositories"] or target not in TARGETS:
        raise ValueError("Unknown publisher or target")
    revision = spec["revision"]
    if type(revision) is not int or revision < 1:
        raise ValueError("Revision must be a positive integer")
    if (spec["season"], spec["channel"], target) != (registry["season"], registry["channel"], registry["target"]):
        raise ValueError("Release and registry target/channel/season differ")
    root = Path(store).resolve() / target / publisher
    with publication_lock(root), tempfile.TemporaryDirectory(prefix="ifw-publish-") as tmp:
        index_path = root / "index.json"
        index = json.loads(index_path.read_text()) if index_path.exists() else {"revisions": []}
        if revision <= max(index["revisions"], default=0):
            raise ValueError("Repository revisions must increase")
        packages_dir = Path(tmp) / "packages"
        metadata = []
        for package in spec["packages"]:
            p = dict(package)
            if "external_archive" in p:
                from .external_assets import validate_source
                descriptor = p.pop("external_archive")
                if any(field in p for field in ("payload", "data_archive", "macos_xattrs", "macos_xattr_script")):
                    raise ValueError("External archive handoff must contain metadata only")
                validate_source({field: descriptor[field] for field in ("url", "download_name")},
                                registry["repositories"][publisher])
                validate_records(p["file_records"])
            else:
                payload = spec_path.parent / p.pop("payload")
                p.pop("data_archive", None)  # Local handoff paths are never release metadata.
                if not payload.is_dir():
                    raise ValueError(f"Missing payload directory: {payload}")
                p["file_records"] = payload_inventory(payload)
                if p.get("macos_xattrs"):
                    from .macos_metadata import records, restore_script
                    if not target.startswith("macos-"):
                        raise ValueError("macOS metadata requires a macOS package")
                    attributes = json.loads((payload / str(safe_path(p["macos_xattrs"]))).read_text())
                    script = payload / str(safe_path(p["macos_xattr_script"]))
                    if script.read_text() != restore_script(attributes):
                        raise ValueError("macOS restore script differs from its declared metadata")
                    for name, attrs in records(attributes).items():
                        if p["file_records"].get(name, {}).get("type") != "file":
                            raise ValueError("macOS metadata refers to an absent or non-regular payload")
                        p["file_records"][name]["xattrs"] = attrs
            p["owned_files"] = sorted(p["file_records"])
            metadata.append(p)
        validate_packages(metadata, registry["repositories"][publisher]["components"])
        preserved_archives, external_files = {}, {}
        for package, p in zip(spec["packages"], metadata):
            package_dir = packages_dir / p["id"]
            (package_dir / "meta").mkdir(parents=True)
            if "external_archive" in package:
                from .external_assets import stage
                descriptor = package["external_archive"]
                archive = stage(descriptor, p["file_records"], registry["repositories"][publisher], package_dir / "data",
                                local=external_inputs.get(descriptor['sha256']))
                name = p["id"] + "/" + p["version"] + archive.name
                preserved_archives[name] = descriptor
                external_files[name] = {field: descriptor[field] for field in ("url", "download_name")}
            elif "data_archive" in package:
                from .data_archives import stage
                archive = stage(package["data_archive"], spec_path.parent, p["file_records"], package_dir / "data")
                preserved_archives[p["id"] + "/" + p["version"] + archive.name] = package["data_archive"]
            else:
                shutil.copytree(spec_path.parent / package["payload"], package_dir / "data", symlinks=True)
            xml = ET.Element("Package")
            for tag, value in {"DisplayName": p["name"], "Description": p.get("description", p["name"]),
                               "Version": p["version"], "ReleaseDate": p.get("release_date", "2026-11-26"), "Default": "false"}.items():
                ET.SubElement(xml, tag).text = value
            script = "function Component() {}\n"
            if "data_archive" in package or "external_archive" in package:
                prefix = package.get("data_archive", package.get("external_archive"))["prefix"]
                script += ('Component.prototype.createOperationsForArchive = function(archive) {\n'
                           '    component.addOperation("Extract", archive, ' + json.dumps("@TargetDir@/" + prefix) + ');\n'
                           '};\n')
            replacements = package.get("external_archive", {}).get("text_replacements")
            if replacements is not None:
                from .archive_replacements import script as replacement_script
                script += ('Component.prototype.createOperations = function() {\n'
                           '    component.createOperations();\n' +
                           replacement_script(replacements, package['external_archive']['prefix']) + '};\n')
            if p.get("macos_xattr_script"):
                # Qt owns the files and their uninstall/rollback operations. The
                # extra operation restores attributes attached to those files;
                # deleting the owned files also deletes their attributes.
                path = "@TargetDir@/" + str(safe_path(p["macos_xattr_script"]))
                script += ('Component.prototype.createOperations = function() {\n'
                          '    component.createOperations();\n'
                          '    component.addOperation("Execute", "/bin/sh", ' + json.dumps(path) + ', "@TargetDir@");\n'
                          '};\n')
            if "data_archive" in package or "external_archive" in package or p.get("macos_xattr_script"):
                (package_dir / "meta" / "install.js").write_text(script, encoding="utf-8")
                ET.SubElement(xml, "Script").text = "install.js"
            deps = p.get("dependencies", {})
            if deps:
                ET.SubElement(xml, "Dependencies").text = ",".join(qt_expressions(deps))
            xml_file(xml, package_dir / "meta" / "package.xml")
        repo = Path(tmp) / "repository"
        archive_format = spec.get("archive_format", "7z")
        if archive_format not in ("7z", "tar.gz"):
            raise ValueError("Unsupported package archive format")
        run([tool(ifw, "repogen"), "--archive-format", archive_format, "-p", packages_dir, repo], timeout=900)
        files = {f.relative_to(repo).as_posix(): {"sha256": digest(f), "size": f.stat().st_size}
                 for f in sorted(repo.rglob("*")) if f.is_file()}
        for name, record in preserved_archives.items():
            if files.get(name) != {field: record[field] for field in ("sha256", "size")}:
                raise ValueError("Qt changed the locked data archive during publication")
        manifest = {"schema": 1, "publisher": publisher, "target": target,
                    "season": spec["season"], "channel": spec["channel"], "revision": revision,
                    "packages": metadata, "files": files}
        if external_files:
            manifest.update(schema=2, external_files=external_files)
            from .external_assets import validate_release
            validate_release(manifest, registry["repositories"][publisher])
        envelope = sign(manifest, key)
        verify(envelope, registry["repositories"][publisher]["public_key"])
        release_reference(envelope)  # Bound individual manifests before staging publication.
        atomic_json(repo / "release.json", envelope)
        destination = root / "releases" / str(revision)
        destination.parent.mkdir(parents=True, exist_ok=True)
        if destination.exists():
            raise ValueError(f"Immutable release already exists: {destination}")
        # Direct upstream archives never enter hosted output. Signed file records
        # still bind their exact bytes, while metadata/scripts remain hosted here.
        for name in external_files:
            (repo / name).unlink()
        # Local prototype storage. A remote publisher uploads files first, index last.
        shutil.copytree(repo, destination)
        index["revisions"].append(revision)
        atomic_json(index_path, index)
        if update_tuf and "tuf" in registry["repositories"][publisher]:
            from .tuf_repository import DirectoryStore, ROLES, publish_catalog
            keys = tuf_keys or {role: [Path(key).parent / (publisher + "-tuf") / (role + ".pem")] for role in ROLES}
            releases = [json.loads((root / "releases" / str(r) / "release.json").read_text())
                        for r in index["revisions"][-8:]]
            publish_catalog(DirectoryStore(root), registry["repositories"][publisher]["tuf"], keys,
                            publisher_catalog(registry, publisher, releases), initialize=len(index["revisions"]) == 1)
        return destination


@dataclass
class Snapshot:
    manifest: dict
    envelope: dict
    base: str
    tuf_evidence: dict | None = None

    @property
    def publisher(self):
        return self.manifest["publisher"]

    def file(self, name, cache, *, external_online=False):
        if name in self.manifest.get("external_files", {}):
            from .external_assets import acquire
            return acquire(self.manifest["external_files"][name], self.manifest["files"][name], cache, online=external_online)
        return cached_file(self.base, name, self.manifest["files"][name], cache)


def load_snapshot(envelope, base, publisher, registry):
    validate_registry(registry)
    trust = registry["repositories"][publisher]
    m = verify(envelope, trust["public_key"])
    from .external_assets import validate_release
    validate_release(m, trust)
    if m["publisher"] != publisher:
        raise ValueError("Wrong repository identity/schema")
    for field in ("target", "season", "channel"):
        if m[field] != registry[field]:
            raise ValueError(f"Repository {field} mismatch")
    if type(m["revision"]) is not int or m["revision"] < trust.get("minimum_revision", 1):
        raise ValueError("Repository revision below trusted floor")
    validate_packages(m["packages"], trust["components"])
    for path in m["files"]:
        safe_path(path)
    if "Updates.xml" not in m["files"]:
        raise ValueError("Missing IFW index")
    return Snapshot(m, envelope, base)


MAX_RELEASE_METADATA = 8 * 1024 * 1024


def release_reference(envelope):
    # release.json is the canonical envelope followed by the publication newline.
    # Hash the bytes on disk, not a reconstructed subset of its package metadata.
    data = canonical(envelope) + b"\n"
    if len(data) > MAX_RELEASE_METADATA:
        raise ValueError("Publisher release manifest exceeds 8 MiB")
    return {"revision": envelope["signed"]["revision"],
            "manifest": {"size": len(data), "sha256": hashlib.sha256(data).hexdigest()}}


def publisher_catalog(registry, publisher, releases):
    # Keep TUF's small catalog bounded as file inventories grow. Immutable signed
    # release manifests already live beside their archives; authenticate their
    # exact bytes here instead of repeating every inventory in retained history.
    return {"kind": "publisher-catalog", "schema": 2, "publisher": publisher,
            **{k: registry[k] for k in ("target", "season", "channel")},
            "releases": [release_reference(r) for r in releases]}


def catalog_releases(catalog, registry, publisher, *, read_release=None, cache=None):
    if (catalog.get("kind") != "publisher-catalog" or catalog.get("schema") not in (1, 2)
            or catalog.get("publisher") != publisher
            or any(catalog.get(k) != registry[k] for k in ("target", "season", "channel"))):
        raise ValueError("TUF publisher catalog scope mismatch")
    rows = catalog["releases"]
    if not isinstance(rows, list) or not 1 <= len(rows) <= 8:
        raise ValueError("Invalid TUF publisher release history")
    releases = rows
    if catalog["schema"] == 2:
        releases, previous = [], 0
        for row in rows:
            if (not isinstance(row, dict) or set(row) != {"revision", "manifest"}
                    or type(row["revision"]) is not int or row["revision"] <= previous):
                raise ValueError("Invalid referenced publisher history")
            previous = row["revision"]
            record = row["manifest"]
            if (not isinstance(record, dict) or set(record) != {"size", "sha256"}
                    or type(record["size"]) is not int or not 0 < record["size"] <= MAX_RELEASE_METADATA
                    or not isinstance(record["sha256"], str) or not re.fullmatch(r"[0-9a-f]{64}", record["sha256"])):
                raise ValueError("Invalid publisher manifest reference")
            name = f"releases/{previous}/release.json"
            if read_release is None:
                path = cached_file(registry["repositories"][publisher]["url"], name, record,
                                   cache or Path("build/cache"))
                data = path.read_bytes()
            else:
                data = read_release(name)
            if data is None or len(data) != record["size"] or hashlib.sha256(data).hexdigest() != record["sha256"]:
                raise ValueError("Publisher manifest differs from authenticated catalog")
            envelope = json.loads(data)
            if envelope.get("signed", {}).get("revision") != previous:
                raise ValueError("Publisher manifest revision differs from catalog reference")
            releases.append(envelope)
    # Older inline catalogs remain readable, including already accepted caches.
    # Retained history below the current floor is authenticated but not selectable.
    import copy
    history_registry = copy.deepcopy(registry)
    history_registry["repositories"][publisher]["minimum_revision"] = 1
    revisions = [load_snapshot(r, "", publisher, history_registry).manifest["revision"] for r in releases]
    if revisions != sorted(set(revisions)):
        raise ValueError("TUF release revisions must be unique and increasing")
    return releases


def stored_catalog_releases(store, catalog, registry, publisher):
    """Publication/renewal reads exact immutable manifests from its own backend."""
    def read(name):
        item = store.get(name)
        return item.data if item is not None else None
    return catalog_releases(catalog, registry, publisher, read_release=read)


def candidates(registry, cache=None):
    result = {}
    for publisher in validate_registry(registry):
        repo = registry["repositories"][publisher]
        if "tuf" in repo:
            from .tuf_repository import fetch_catalog
            catalog, _, evidence = fetch_catalog(repo["tuf"], cache or Path("build/cache"))
            result[publisher] = []
            for envelope in reversed(catalog_releases(catalog, registry, publisher, cache=cache)):
                rev = envelope["signed"]["revision"]
                if rev < repo.get("minimum_revision", 1):
                    continue
                snapshot = load_snapshot(envelope, resource_url(repo["url"], f"releases/{rev}"), publisher, registry)
                snapshot.tuf_evidence = evidence
                result[publisher].append(snapshot)
            if not result[publisher]:
                raise ValueError(f"No authorized TUF revisions: {publisher}")
            continue
        index = read_json_url(resource_url(repo["url"], "index.json"))
        revisions = index["revisions"]
        if not revisions or len(revisions) > 256 or any(type(r) is not int or r < 1 for r in revisions):
            raise ValueError(f"Invalid or oversized revision index: {publisher}")
        result[publisher] = []
        # Keep the search bounded; production needs retention/selection policy.
        for rev in sorted(set(revisions), reverse=True)[:8]:
            if rev < repo.get("minimum_revision", 1):
                continue
            base = resource_url(repo["url"], f"releases/{rev}")
            envelope = read_json_url(resource_url(base, "release.json"))
            snapshot = load_snapshot(envelope, base, publisher, registry)
            if snapshot.manifest["revision"] != rev:
                raise ValueError("Index points to a different revision")
            result[publisher].append(snapshot)
        if not result[publisher]:
            raise ValueError(f"No authorized revisions: {publisher}")
    return result


def package_map(snapshots):
    packages, owned = {}, set()
    for snapshot in snapshots:
        for p in snapshot.manifest["packages"]:
            if p["id"] in packages:
                raise ValueError(f"Duplicate component: {p['id']}")
            packages[p["id"]] = p
            for name in p["owned_files"]:
                name = name.casefold()
                if name in owned:
                    raise ValueError(f"Cross-repository file collision: {name}")
                owned.add(name)
    validate_ownership(owned)
    return packages


def compatible(snapshots):
    packages = package_map(snapshots)
    for p in packages.values():
        for dep, constraint in p.get("dependencies", {}).items():
            if dep not in packages or not satisfies(packages[dep]["version"], constraint):
                return False
    return True


def select(registry, cache=None):
    available = candidates(registry, cache) if cache is not None else candidates(registry)
    # candidates() preserves explicit registry precedence (alphabetical by default).
    for attempt, choice in enumerate(itertools.product(*available.values())):
        if attempt >= 4096:
            raise ValueError("Compatibility search exceeded 4096 combinations; narrow repository history or constraints")
        if compatible(choice):
            held = [{"publisher": s.publisher, "selected": s.manifest["revision"],
                     "latest": available[s.publisher][0].manifest["revision"],
                     "reason": "Newer repository revision is incompatible with this set"}
                    for s in choice if s is not available[s.publisher][0]]
            return list(choice), held
    raise ValueError("No complete compatible repository set")


def validate_index(snapshot, cache):
    """Verify IFW metadata before exposing it; prevent redirects outside the adapter."""
    return validate_index_xml(snapshot, snapshot.file("Updates.xml", cache).read_bytes())


def validate_index_xml(snapshot, data):
    root = ET.fromstring(data)
    if root.find("RepositoryUpdate") is not None or root.find("RepositoryCategories") is not None:
        raise ValueError("Repository redirects/categories are not allowed")
    expected = {p["id"]: p for p in snapshot.manifest["packages"]}
    seen, archives = set(), set()
    for entry in root.findall("PackageUpdate"):
        name, rev = entry.findtext("Name"), entry.findtext("Version")
        if name not in expected or name in seen or rev != expected[name]["version"]:
            raise ValueError("IFW index differs from signed package manifest")
        seen.add(name)
        deps = ",".join(qt_expressions(expected[name].get("dependencies", {})))
        if set(filter(None, (entry.findtext("Dependencies") or "").split(","))) != set(filter(None, deps.split(","))):
            raise ValueError("IFW dependencies differ from signed package manifest")
        for archive in (entry.findtext("DownloadableArchives") or "").split(","):
            if archive:
                archives.add(f"{name}/{rev}{archive}")
            if archive and f"{name}/{rev}{archive}" not in snapshot.manifest["files"]:
                raise ValueError("Missing referenced package archive")
    if seen != set(expected):
        raise ValueError("IFW index omits signed components")
    if not set(snapshot.manifest.get("external_files", {})) <= archives:
        raise ValueError("Only Qt data archives may have external sources")
    return archives
