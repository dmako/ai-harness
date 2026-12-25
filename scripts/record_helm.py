"""Record what the real helm renders for the fixture charts of the Helm tests.

    python scripts/record_helm.py --helm path/to/helm
    python scripts/record_helm.py --helm path/to/helm --check

It runs on Linux (WSL will do), where paths and the time zone are as harness has them.

Each folder of test/Harness.Unit/Fixtures/Helm holds one case: chart/, the value
files values-*.yaml applied in name order, and recorded.yaml, the output of

    helm template release chart --namespace fixtures -f values-1.yaml ...

test/Harness.Unit/Fixtures/HelmExpressions holds the one-line cases: cases.txt, the
chart they are tried in and recorded.json, what helm makes of each. The text of a
template passes through Helm's own toJson, so that it is recorded letter by letter;
a line after ! is a whole file and recorded as helm prints it. For a case helm
refuses, only that is recorded.

Recordings are never edited by hand. Helm needs no cluster, network or
configuration for this; it gets an empty home folder so that none is used.
"""

from __future__ import annotations

import argparse
import concurrent.futures
import json
import os
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path

VERSION = "v3.22.2"
FIXTURES = Path(__file__).resolve().parent.parent / "test" / "Harness.Unit" / "Fixtures"
CASES = FIXTURES / "Helm"
EXPRESSIONS = FIXTURES / "HelmExpressions"


def start(helm: Path, arguments: list[str], folder: Path, home: str) -> subprocess.CompletedProcess[bytes]:
    environment = {
        name: value
        for name, value in os.environ.items()
        if not name.upper().startswith(("HELM_", "KUBE")) and name.upper() not in ("HOME", "USERPROFILE", "APPDATA")
    }
    for name in ("HOME", "USERPROFILE", "APPDATA", "HELM_CACHE_HOME", "HELM_CONFIG_HOME", "HELM_DATA_HOME"):
        environment[name] = home
    environment["TZ"] = "UTC"
    return subprocess.run([str(helm), *arguments], cwd=folder, env=environment, capture_output=True)


def run(helm: Path, arguments: list[str], folder: Path, home: str) -> str:
    result = start(helm, arguments, folder, home)
    if result.returncode != 0:
        raise SystemExit(f"{folder.name}: helm failed\n{result.stderr.decode('utf-8', 'replace')}")
    return result.stdout.decode("utf-8")


def expression(helm: Path, case: str, home: str) -> dict[str, object]:
    whole = case.startswith("!")
    body = (case[1:] if whole else case).replace("\u23ce", "\n")
    text = body if whole else '{{- define "case" }}' + body + '{{ end }}\nr: {{ include "case" . | toJson }}\n'
    with tempfile.TemporaryDirectory() as folder:
        shutil.copytree(EXPRESSIONS / "chart", Path(folder) / "chart")
        (Path(folder) / "chart" / "templates" / "t.yaml").write_text(text, encoding="utf-8", newline="\n")
        result = start(helm, ["template", "release", "chart", "--namespace", "fixtures"], Path(folder), home)
    if result.returncode != 0:
        return {"case": case, "fails": True}
    output = result.stdout.decode("utf-8")
    if whole:
        return {"case": case, "output": output}
    return {"case": case, "output": json.loads(output.split("\nr: ", 1)[1])}


def expressions(helm: Path, home: str) -> str:
    lines = (EXPRESSIONS / "cases.txt").read_text(encoding="utf-8").splitlines()
    cases = [line for line in lines if line and not line.startswith("# ")]
    with concurrent.futures.ThreadPoolExecutor(8) as pool:
        recorded = list(pool.map(lambda case: expression(helm, case, home), cases))
    rows = ",\n".join("  " + json.dumps(row, ensure_ascii=True) for row in recorded)
    return f"[\n{rows}\n]\n"


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--helm", type=Path, required=True, help=f"the helm executable, version {VERSION}")
    parser.add_argument("--check", action="store_true", help="compare with the recordings instead of writing them")
    options = parser.parse_args()
    if sys.platform == "win32":
        raise SystemExit("record on Linux, for example in WSL: helm's os functions and local time differ on Windows")
    helm = options.helm.resolve()
    different = []
    with tempfile.TemporaryDirectory() as home:
        version = run(helm, ["version", "--template", "{{.Version}}"], CASES, home).strip()
        if version != VERSION:
            raise SystemExit(f"the recordings are made with helm {VERSION}, this is {version}")
        for case in sorted(path for path in CASES.iterdir() if path.is_dir()):
            arguments = ["template", "release", "chart", "--namespace", "fixtures"]
            for values in sorted(case.glob("values-*.yaml")):
                arguments += ["-f", values.name]
            output = run(helm, arguments, case, home)
            recorded = case / "recorded.yaml"
            if options.check:
                if not recorded.exists() or recorded.read_text(encoding="utf-8") != output:
                    different.append(case.name)
            else:
                recorded.write_text(output, encoding="utf-8", newline="\n")
                print(f"recorded {case.name}")
        output = expressions(helm, home)
        recorded = EXPRESSIONS / "recorded.json"
        if not options.check:
            recorded.write_text(output, encoding="utf-8", newline="\n")
            print("recorded the expressions")
        elif not recorded.exists() or recorded.read_text(encoding="utf-8") != output:
            different.append(EXPRESSIONS.name)
    if different:
        print("different from the recordings: " + ", ".join(different))
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
