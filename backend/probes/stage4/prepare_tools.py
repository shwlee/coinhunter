"""Pinned portable tools for trusted probes, no PATH/user site/global SDK changes."""
import hashlib
import json
from pathlib import Path
import shutil
import sys
import tarfile
import urllib.request
import zipfile

ROOT = Path(__file__).resolve().parents[3]
DESTINATION = ROOT / "artifacts" / "runner-stage4-tools"
LOCK = json.loads(Path(__file__).with_name("tools.lock.json").read_text())


def download(entry, filename):
    path = DESTINATION / filename
    if not path.exists():
        temporary = path.with_suffix(path.suffix + ".partial")
        digest = hashlib.sha256()
        size = 0
        with urllib.request.urlopen(entry["url"], timeout=60) as response, temporary.open("wb") as output:
            while block := response.read(8 * 1024 * 1024):
                output.write(block)
                digest.update(block)
                size += len(block)
                if size % (64 * 1024 * 1024) == 0:
                    print(f"Downloaded {filename}: {size // 1024 // 1024} MiB", flush=True)
        if digest.hexdigest() != entry["sha256"]:
            raise RuntimeError("Download hash mismatch; not extracting")
        temporary.replace(path)
    with path.open("rb") as handle:
        if hashlib.file_digest(handle, "sha256").hexdigest() != entry["sha256"]:
            raise RuntimeError("Existing archive hash mismatch")
    return path


def main():
    if sys.platform != "win32":
        raise RuntimeError("This tool lock is for Windows x64; do not claim another platform was validated")
    DESTINATION.mkdir(parents=True, exist_ok=True)
    if not DESTINATION.resolve().is_relative_to((ROOT / "artifacts").resolve()):
        raise RuntimeError("Invalid tool destination")
    if shutil.disk_usage(DESTINATION).free < 5 * 1024**3:
        raise RuntimeError("At least 5 GiB free workspace storage is needed")
    wheel = download(LOCK["wasmtimePython"], "wasmtime.whl")
    package = DESTINATION / "python-package"
    with zipfile.ZipFile(wheel) as archive:
        for item in archive.infolist():
            if not (package / item.filename).resolve().is_relative_to(package.resolve()):
                raise RuntimeError("Unsafe package path")
        archive.extractall(package)
    print("Wasmtime verified and unpacked locally", flush=True)
    sdk = download(LOCK["wasiSdk"], "wasi-sdk.tar.gz")
    compiler = DESTINATION / LOCK["wasiSdk"]["directory"] / "bin" / "clang++.exe"
    if not compiler.exists():
        with tarfile.open(sdk) as archive:
            archive.extractall(DESTINATION, filter="data")
    if not compiler.exists():
        raise RuntimeError("Compiler not found after extraction")
    print("WASI SDK verified and unpacked locally", flush=True)


if __name__ == "__main__":
    main()
