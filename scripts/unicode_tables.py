"""Generate src/Harness.Core/Memory/UnicodeCharacters.cs from the Unicode Character Database, or check it with --check.

Memory normalization and similarity use harness's own Unicode tables, not the host's ICU/NLS, so that memory hashes
stay the same on every host. This script makes them reproducible from UnicodeData.txt of a named Unicode version:

- LowerRanges: the simple lowercase mapping (UnicodeData field 13), as (First, Last, Stride, Delta) runs. A run holds
  mapped code points with the same delta (lowercase - code point), each `Stride` (1 or 2) after the previous one; the
  stride is set by the run's second code point. Code points are taken in order and a run grows while the next mapped
  code point is `Stride` after its last one and has its delta; otherwise it starts a new run.
- WordRanges: code points of general category Lu, Ll, Lt, Lm, Lo (letters) or Nd (decimal digits), as (First, Last)
  ranges of consecutive code points. Ranges given in UnicodeData as <..., First> / <..., Last> pairs are included whole.

The output is CSharpier-formatted as written. Changing the Unicode version changes MemoryText.Normalize and so the
stored content hashes: add a database migration that recomputes them (see 0029_unicode_18_content_hashes).

  python scripts/unicode_tables.py --version 18.0.0              # download from unicode.org and write the file
  python scripts/unicode_tables.py --version 18.0.0 --input DIR  # read DIR/UnicodeData.txt instead (offline)
  python scripts/unicode_tables.py --version 18.0.0 --check      # exit 1 when the committed file differs
"""
import argparse
import difflib
import sys
import urllib.request
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
OUTPUT = ROOT / "src" / "Harness.Core" / "Memory" / "UnicodeCharacters.cs"
URL = "https://www.unicode.org/Public/{version}/ucd/UnicodeData.txt"
WORD_CATEGORIES = {"Lu", "Ll", "Lt", "Lm", "Lo", "Nd"}

FOOTER = """
    public static Rune ToLower(Rune rune)
    {
        var scalar = rune.Value;
        var low = 0;
        var high = LowerRanges.Length - 1;
        while (low <= high)
        {
            var middle = low + ((high - low) / 2);
            var range = LowerRanges[middle];
            if (scalar < range.First)
            {
                high = middle - 1;
            }
            else if (scalar > range.Last)
            {
                low = middle + 1;
            }
            else
            {
                return (scalar - range.First) % range.Stride is 0 ? new Rune(scalar + range.Delta) : rune;
            }
        }

        return rune;
    }

    public static bool IsLetterOrDigit(Rune rune)
    {
        var scalar = rune.Value;
        var low = 0;
        var high = WordRanges.Length - 1;
        while (low <= high)
        {
            var middle = low + ((high - low) / 2);
            var range = WordRanges[middle];
            if (scalar < range.First)
            {
                high = middle - 1;
            }
            else if (scalar > range.Last)
            {
                low = middle + 1;
            }
            else
            {
                return true;
            }
        }

        return false;
    }
}
"""


def read_data(version, folder):
    """UnicodeData.txt of the version, from the folder when given, else from unicode.org."""
    if folder:
        return (Path(folder) / "UnicodeData.txt").read_text(encoding="utf-8")
    with urllib.request.urlopen(URL.format(version=version), timeout=60) as response:
        return response.read().decode("utf-8")


def parse(text):
    """(word code points, {code point: simple lowercase}) from UnicodeData.txt."""
    words, lower = set(), {}
    first = None
    for line in text.splitlines():
        if not line.strip():
            continue
        fields = line.split(";")
        code, name, category = int(fields[0], 16), fields[1], fields[2]
        if name.endswith(", First>"):
            first = code
            continue
        start = first if name.endswith(", Last>") else code
        first = None
        if category in WORD_CATEGORIES:
            words.update(range(start, code + 1))
        if fields[13]:
            lower[code] = int(fields[13], 16)
    return words, lower


def lower_runs(lower):
    """The (First, Last, Stride, Delta) runs of the simple lowercase mapping."""
    runs = []
    for code in sorted(lower):
        delta = lower[code] - code
        if runs and runs[-1][3] == delta:
            run = runs[-1]
            if run[0] == run[1] and code - run[1] in (1, 2):
                run[1], run[2] = code, code - run[1]
                continue
            if code - run[1] == run[2]:
                run[1] = code
                continue
        runs.append([code, code, 1, delta])
    return runs


def word_ranges(words):
    """The (First, Last) ranges of consecutive word code points."""
    ranges = []
    for code in sorted(words):
        if ranges and ranges[-1][1] == code - 1:
            ranges[-1][1] = code
        else:
            ranges.append([code, code])
    return ranges


def render(version, words, lower):
    """The C# source, formatted as CSharpier formats it."""
    lines = [
        f"// Unicode {version} case and word-character tables.",
        "using System.Text;",
        "",
        "namespace Harness.Core.Memory;",
        "",
        "internal static class UnicodeCharacters",
        "{",
        "    private static readonly (int First, int Last, int Stride, int Delta)[] LowerRanges =",
        "    [",
    ]
    lines += [f"        (0x{a:X}, 0x{b:X}, {s}, {d})," for a, b, s, d in lower_runs(lower)]
    lines += ["    ];", "", "    private static readonly (int First, int Last)[] WordRanges =", "    ["]
    lines += [f"        (0x{a:X}, 0x{b:X})," for a, b in word_ranges(words)]
    lines += ["    ];"]
    return "\n".join(lines) + "\n" + FOOTER


def main():
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("--version", required=True, help="the Unicode version, e.g. 18.0.0")
    p.add_argument("--input", type=Path, help="a folder holding that version's UnicodeData.txt (no download)")
    p.add_argument("--output", type=Path, default=OUTPUT, help="the C# file to write or check")
    p.add_argument("--check", action="store_true", help="exit 1 when the file differs from what would be generated")
    args = p.parse_args()
    words, lower = parse(read_data(args.version, args.input))
    generated = render(args.version, words, lower)
    current = args.output.read_text(encoding="utf-8").replace("\r\n", "\n") if args.output.is_file() else ""
    if args.check:
        if current == generated:
            print(f"{args.output} matches Unicode {args.version}.")
            return 0
        sys.stdout.writelines(difflib.unified_diff(
            current.splitlines(keepends=True), generated.splitlines(keepends=True),
            str(args.output), f"Unicode {args.version}", n=1))
        print(f"{args.output} differs from Unicode {args.version}; regenerate it without --check.", file=sys.stderr)
        return 1
    # The working tree keeps the file's line endings (CRLF under core.autocrlf on Windows).
    newline = "\r\n" if b"\r\n" in (args.output.read_bytes() if args.output.is_file() else b"") else "\n"
    args.output.write_bytes(generated.replace("\n", newline).encode("utf-8"))
    print(f"Wrote {args.output} for Unicode {args.version}: {len(lower_runs(lower))} case runs, "
          f"{len(word_ranges(words))} word ranges.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
