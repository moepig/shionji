"""Verify the Windows package and its checksum before publication."""

import hashlib
import zipfile


def sha256(path):
    with path.open("rb") as stream:
        return "sha256:" + hashlib.file_digest(stream, "sha256").hexdigest()


def verify(directory, version):
    package = directory / f"shionji-{version.removeprefix('v')}-win-x64.zip"
    manifest = directory / "checksums.txt"
    digest = sha256(package)
    if manifest.read_text().splitlines() != [f"{digest.removeprefix('sha256:')}  {package.name}"]:
        raise ValueError("Unexpected Windows package or checksum")
    with zipfile.ZipFile(package) as archive:
        if archive.testzip() or "Shionji.exe" not in archive.namelist():
            raise ValueError("Invalid ZIP file")
    return {package.name: digest, manifest.name: sha256(manifest)}
