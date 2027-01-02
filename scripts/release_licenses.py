"""Collect the licenses of packages actually present in a published deps graph."""
import hashlib
import json
from pathlib import Path
import shutil
import xml.etree.ElementTree as ET


# What harness's own code is made from: the Unicode tables, the Go projects whose behaviour the renderer of Helm
# charts follows closely (src/Harness.Infrastructure/Architecture/Helm), and the monospace font of harness ui
# (scripts/subset_font.py). None of it is a package.
SOURCES = (
    ("Unicode Character Database", "18.0.0", "Unicode-3.0", ("unicode-license-v3.txt",)),
    ("Go standard library", "1.26.0", "BSD-3-Clause", ("go-license.txt",)),
    ("Helm", "3.22.2", "Apache-2.0", ("helm-license.txt",)),
    ("Masterminds/sprig", "3.3.0", "MIT", ("sprig-license.txt",)),
    ("Masterminds/goutils", "1.1.1", "Apache-2.0", ("goutils-license.txt",)),
    ("Masterminds/semver", "3.5.0", "MIT", ("semver-license.txt",)),
    ("huandu/xstrings", "1.5.0", "MIT", ("xstrings-license.txt",)),
    ("sigs.k8s.io/yaml", "1.6.0", "MIT AND BSD-3-Clause AND Apache-2.0", ("sigs-yaml-license.txt",)),
    ("go-yaml/yaml", "3.0.1", "MIT AND Apache-2.0", ("go-yaml-license.txt", "go-yaml-notice.txt")),
    ("BurntSushi/toml", "1.6.0", "MIT", ("burntsushi-toml-license.txt",)),
    ("dario.cat/mergo", "1.0.1", "BSD-3-Clause", ("mergo-license.txt",)),
    ("shopspring/decimal", "1.4.0", "MIT", ("decimal-license.txt",)),
    ("spf13/cast", "1.7.0", "MIT", ("cast-license.txt",)),
    ("JetBrains Mono NL", "2.304", "OFL-1.1", ("jetbrains-mono-license.txt",)),
)


def repository_notices(root, destination):
    destination.mkdir(parents=True, exist_ok=True)
    shutil.copyfile(root / "LICENSE", destination / "LICENSE")
    (destination / "NOTICE.md").write_text(
        "Harness is licensed under the MIT license in LICENSE. "
        "Third-party package, runtime, Unicode table and followed source notices are listed in "
        "THIRD_PARTY_NOTICES.json and LICENSES.\n", encoding="utf-8")
    entries = []
    for package, version, license, names in SOURCES:
        notices = []
        for name in names:
            relative = Path("LICENSES") / name
            notice = destination / relative
            notice.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(root / "doc/third-party-notices" / name, notice)
            notices.append({"file": relative.as_posix(), "sha256": hashlib.sha256(notice.read_bytes()).hexdigest()})
        entries.append({"package": package, "version": version, "kind": "source",
                        "license_type": "expression", "license": license, "nuget_sha512": None,
                        "notices": notices})
    return entries


def inventory(deps, packages, destination):
    graph = json.loads(deps.read_text(encoding="utf-8"))
    destination.mkdir(parents=True, exist_ok=True)
    entries = []
    for identity, library in sorted(graph["libraries"].items()):
        if library["type"] not in ("package", "runtimepack"):
            continue
        name, version = identity.removeprefix("runtimepack.").rsplit("/", 1)
        directory = packages / name.lower() / version.lower()
        specifications = list(directory.glob("*.nuspec"))
        if len(specifications) != 1:
            raise ValueError("Missing package license metadata: " + identity)
        xml = ET.parse(specifications[0])
        license = xml.find(".//{*}license")
        url = xml.find(".//{*}licenseUrl")
        if license is None and url is None:
            raise ValueError("No license metadata for " + identity)
        entry = {"package": name, "version": version, "kind": library["type"], "license_type": license.get("type") if license is not None else "url", "license": license.text if license is not None else url.text, "nuget_sha512": None, "notices": []}
        hashes = list(directory.glob("*.nupkg.sha512"))
        if hashes:
            entry["nuget_sha512"] = hashes[0].read_text(encoding="utf-8").strip()
        candidates = {p for p in directory.rglob("*") if p.is_file() and p.name.upper() in ("LICENSE", "LICENSE.TXT", "LICENSE.MD", "THIRD-PARTY-NOTICES.TXT", "THIRD_PARTY_NOTICES.TXT", "NOTICE", "NOTICE.TXT")}
        if license is not None and license.get("type") == "file":
            candidates.add(directory / (license.text or ""))
        for source in sorted(candidates):
            if not source.resolve().is_relative_to(directory.resolve()) or not source.is_file():
                raise ValueError("Invalid package license file")
            relative = Path(name + "-" + version) / source.relative_to(directory)
            target = destination / relative
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes(source.read_bytes())
            entry["notices"].append({"file": "LICENSES/" + relative.as_posix(), "sha256": hashlib.sha256(source.read_bytes()).hexdigest()})
        entries.append(entry)
    return entries
