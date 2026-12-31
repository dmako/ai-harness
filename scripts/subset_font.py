"""Make harness ui's monospace font from the official JetBrains Mono release, or check it with --check.

The browser build has no system fonts, so src/Harness.Ui/Fonts holds JetBrains Mono NL (the variant without
ligatures), Regular and SemiBold, the two weights the UI shows. Its licence is the SIL OFL 1.1
(doc/third-party-notices/jetbrains-mono-license.txt); it declares no Reserved Font Name, so the smaller copy keeps
the name. Every character of the release stays (the UI shows names and code from any repository); left out are the
TrueType hinting, the glyph names and the alternate glyphs that only optional OpenType features reach. That takes a
weight from 84 to 49 KB Brotli.

Needs fonttools and brotli in a virtual environment (pip install fonttools==4.69.1 brotli):

  python scripts/subset_font.py          # download the release, check its SHA-256, write the two files
  python scripts/subset_font.py --check  # exit 1 when a committed file differs

For each weight this is:

  pyftsubset JetBrainsMonoNL-<weight>.ttf --unicodes=* --no-hinting --notdef-outline
      --layout-features=ccmp,locl,mark,mkmk --name-IDs=0,1,2,3,4,5,6,13,14,16,17 --output-file=<the same name>
"""
import argparse
import hashlib
import io
import sys
import tempfile
import urllib.request
import zipfile
from pathlib import Path

VERSION = "2.304"
URL = f"https://github.com/JetBrains/JetBrainsMono/releases/download/v{VERSION}/JetBrainsMono-{VERSION}.zip"
SHA256 = "6f6376c6ed2960ea8a963cd7387ec9d76e3f629125bc33d1fdcd7eb7012f7bbf"
WEIGHTS = ("Regular", "SemiBold")
OUTPUT = Path(__file__).resolve().parents[1] / "src" / "Harness.Ui" / "Fonts"
OPTIONS = (
    "--unicodes=*",
    "--no-hinting",
    "--notdef-outline",
    "--layout-features=ccmp,locl,mark,mkmk",
    "--name-IDs=0,1,2,3,4,5,6,13,14,16,17",
)


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("--check", action="store_true", help="compare with the committed files instead of writing them")
    a = p.parse_args()
    from fontTools import subset

    with urllib.request.urlopen(URL) as response:
        release = response.read()
    if hashlib.sha256(release).hexdigest() != SHA256:
        print("The downloaded release does not have the recorded SHA-256: " + URL, file=sys.stderr)
        return 1
    different = 0
    with tempfile.TemporaryDirectory() as work, zipfile.ZipFile(io.BytesIO(release)) as archive:
        for weight in WEIGHTS:
            name = f"JetBrainsMonoNL-{weight}.ttf"
            source, made = Path(work) / ("source-" + name), Path(work) / name
            source.write_bytes(archive.read("fonts/ttf/" + name))
            subset.main([str(source), *OPTIONS, "--output-file=" + str(made)])
            if not a.check:
                (OUTPUT / name).write_bytes(made.read_bytes())
            elif not (OUTPUT / name).is_file() or (OUTPUT / name).read_bytes() != made.read_bytes():
                print(f"{OUTPUT / name} differs from what the release gives", file=sys.stderr)
                different += 1
    return 1 if different else 0


if __name__ == "__main__":
    sys.exit(main())
