"""Compare SDK and NuGet versions without accepting changes to MSBuild logic."""

import json
import re
import subprocess
from xml.etree import ElementTree


def test_file(path):
    return path.startswith("tests/") and not path.endswith(".csproj")


def dependency_file(path):
    return path == "global.json" or (path.startswith(("src/", "tests/")) and path.endswith(".csproj"))


def read(sha, path):
    return subprocess.check_output(["git", "show", sha + ":" + path], text=True)


def project(text):
    xml = ElementTree.fromstring(text)
    packages = []
    for ref in xml.iter("PackageReference"):
        if "Version" in ref.attrib:
            packages.append(ref.attrib.pop("Version"))
    return ElementTree.tostring(xml), packages


def compatible(old, new, sdk):
    if not all(re.fullmatch(r"\d+\.\d+\.\d+(?:\.\d+)?", v) for v in (old, new)):
        return False
    a, b = (tuple(map(int, v.split("."))) for v in (old, new))
    if sdk:
        return a < b and a[:2] == b[:2] and a[2] // 100 == b[2] // 100
    return a < b and a[0] == b[0] and (a[0] > 0 or a[1] == b[1])


def compare(base, sha, files):
    updated = False
    for path in files:
        a, b = read(base, path), read(sha, path)
        sdk = path == "global.json"
        if sdk:
            before, after = json.loads(a), json.loads(b)
            old, new = [before["sdk"].pop("version")], [after["sdk"].pop("version")]
        else:
            (before, old), (after, new) = project(a), project(b)
        if before != after or len(old) != len(new):
            return "manual", "Build, runtime or project settings changed"
        for x, y in zip(old, new):
            if x != y:
                if not compatible(x, y, sdk):
                    return "manual", "Incompatible SDK or package change"
                updated = True
    if updated:
        return "candidate", "Compatible SDK or NuGet update"
    return "skipped", "Dependency versions unchanged"
