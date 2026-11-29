"""Download exact public Qt IFW 4.11 tools; requires 7z or 7zz on PATH."""
import argparse
import hashlib
import json
from pathlib import Path
import platform
import shutil
import subprocess
import tempfile
from urllib.request import urlopen


def acquire(lock, cache):
    """Cache only the public IFW archive; recheck its pinned hash on every use."""
    cache = Path(cache)
    cache.mkdir(parents=True, exist_ok=True)
    archive = cache / (lock["sha256"] + ".7z")
    if archive.exists():
        with archive.open("rb") as stream:
            if hashlib.file_digest(stream, "sha256").hexdigest() == lock["sha256"]:
                return archive
        archive.unlink()
    with tempfile.TemporaryDirectory(prefix=".ifw-", dir=cache) as tmp:
        pending = Path(tmp) / "download.7z"
        with urlopen(lock["url"], timeout=180) as response, pending.open("wb") as output:
            digest = hashlib.sha256()
            while chunk := response.read(1024 * 1024):
                digest.update(chunk)
                output.write(chunk)
        if digest.hexdigest() != lock["sha256"]:
            raise ValueError("Qt IFW archive does not match the checked-in SHA-256")
        pending.replace(archive)
    return archive


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("--output", type=Path, default=Path(".tools/ifw"))
    p.add_argument("--cache", type=Path, default=Path(".tools/ifw-downloads"))
    args = p.parse_args()
    system = platform.system()
    if system in ("Linux", "Windows") and platform.machine().lower() not in ("x86_64", "amd64"):
        raise SystemExit("This tool lock covers Linux/Windows x64 and universal macOS. Supply a native IFW build on other hosts.")
    lock = json.loads(Path(__file__).with_name("ifw-lock.json").read_text())[system]
    extractor = shutil.which("7zz") or shutil.which("7z")
    if not extractor:
        raise SystemExit("Install 7-Zip (7z or 7zz) before running bootstrap_ifw.py")
    output = args.output.resolve()
    if output.exists():
        raise SystemExit(f"Output already exists; use it or choose a new directory: {output}")
    archive = acquire(lock, args.cache)
    subprocess.run([extractor, "x", "-y", f"-o{output}", str(archive)], check=True)
    print(output)


if __name__ == "__main__":
    main()
