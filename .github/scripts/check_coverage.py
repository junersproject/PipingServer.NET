#!/usr/bin/env python3
"""Merge cobertura reports from all test projects (union) and enforce
coverage thresholds.

The gate is evaluated on the line-level union of all reports.

Generated sources (*.g.cs / *.generated.cs, anything under obj/) are
excluded. An empty union, or a required assembly missing from every
report, is a failure: that is what a broken coverage setup (for
example PDB source paths rewritten by PathMap) looks like, and it
must not pass as a vacuous 100%.

Branch coverage is merged conservatively: for each line the largest
covered-condition count among the reports wins, which can understate
the true union when different reports cover different conditions of
the same line.
"""

import argparse
import sys
import xml.etree.ElementTree as ET
from collections import defaultdict


def is_generated(filename):
    normalized = filename.replace("\\", "/")
    return (
        normalized.endswith(".g.cs")
        or normalized.endswith(".generated.cs")
        or "/obj/" in normalized
        or normalized.startswith("obj/")
    )


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("reports", nargs="+", help="cobertura XML reports to merge")
    parser.add_argument("--min-line", type=float, default=100.0,
                        help="minimum line coverage percent (default: 100)")
    parser.add_argument("--min-branch", type=float, default=0.0,
                        help="minimum branch coverage percent (default: 0)")
    parser.add_argument("--require-assembly", action="append", default=[],
                        metavar="NAME",
                        help="assembly that must appear in the merged reports")
    parser.add_argument("--summary-markdown", metavar="PATH",
                        help="also write a Markdown coverage table to PATH "
                             "(for $GITHUB_STEP_SUMMARY / PR comments); "
                             "written even when a threshold fails")
    args = parser.parse_args()

    def write_failure_summary(message):
        # So a PR comment can still report a broken collection setup
        # instead of silently showing the previous run's numbers.
        if not args.summary_markdown:
            return
        try:
            with open(args.summary_markdown, "w", encoding="utf-8") as fh:
                fh.write("## Coverage\n\n**Gate: ❌ failed**\n\n"
                         f"{message}\n")
        except OSError as error:
            print(f"warning: cannot write summary "
                  f"{args.summary_markdown}: {error}", file=sys.stderr)

    # (assembly, class, filename, line) -> [hits, branch_covered, branch_total]
    # Class name is part of the key so compiler-generated classes
    # (lambdas, state machines) sharing a line with their enclosing
    # method are not masked by the enclosing method's hits.
    lines = {}
    excluded = set()
    for path in args.reports:
        try:
            root = ET.parse(path).getroot()
        except (OSError, ET.ParseError) as error:
            print(f"error: cannot read coverage report {path}: {error}",
                  file=sys.stderr)
            write_failure_summary(
                f"Coverage report could not be read: `{path}`.")
            return 1
        for package in root.iter("package"):
            assembly = package.get("name")
            for cls in package.iter("class"):
                filename = (cls.get("filename") or "").replace("\\", "/")
                if not filename:
                    print(f"error: class without filename in {path}",
                          file=sys.stderr)
                    return 1
                if is_generated(filename):
                    excluded.add(filename)
                    continue
                class_lines = cls.find("lines")
                if class_lines is None:
                    continue
                for line in class_lines.iter("line"):
                    hits = int(line.get("hits"))
                    branch_covered = branch_total = 0
                    condition = line.get("condition-coverage")
                    if line.get("branch") == "true" and not condition:
                        print(f"error: branch line without condition-coverage "
                              f"in {path}: {filename}:{line.get('number')}",
                              file=sys.stderr)
                        return 1
                    if condition:  # e.g. "50% (1/2)"
                        try:
                            inner = condition.split("(", 1)[1].rstrip(")")
                            branch_covered, branch_total = map(
                                int, inner.split("/"))
                        except (IndexError, ValueError):
                            print(f"error: unparsable condition-coverage "
                                  f"{condition!r} in {path}", file=sys.stderr)
                            return 1
                    key = (assembly, cls.get("name") or "", filename, int(line.get("number")))
                    existing = lines.get(key)
                    if existing is None:
                        lines[key] = [hits, branch_covered, branch_total]
                    else:
                        existing[0] = max(existing[0], hits)
                        existing[1] = max(existing[1], branch_covered)
                        existing[2] = max(existing[2], branch_total)

    for filename in sorted(excluded):
        print(f"excluded generated source: {filename}")

    if not lines:
        print("error: merged coverage is empty; coverage collection is broken",
              file=sys.stderr)
        write_failure_summary(
            "Merged coverage is empty; coverage collection is broken.")
        return 1

    per_assembly = defaultdict(lambda: [0, 0, 0, 0])  # line cov/total, branch cov/total
    uncovered = defaultdict(list)
    for (assembly, _cls, filename, number), (hits, bc, bt) in sorted(lines.items()):
        stats = per_assembly[assembly]
        stats[1] += 1
        stats[2] += bc
        stats[3] += bt
        if hits > 0:
            stats[0] += 1
        else:
            uncovered[(assembly, filename)].append(number)

    total = [0, 0, 0, 0]
    for assembly, stats in sorted(per_assembly.items()):
        line_pct = 100.0 * stats[0] / stats[1]
        branch_pct = 100.0 * stats[2] / stats[3] if stats[3] else 100.0
        print(f"{assembly}: line {stats[0]}/{stats[1]} = {line_pct:.2f}%  "
              f"branch {stats[2]}/{stats[3]} = {branch_pct:.2f}%")
        for i in range(4):
            total[i] += stats[i]

    line_pct = 100.0 * total[0] / total[1]
    branch_pct = 100.0 * total[2] / total[3] if total[3] else 100.0
    print(f"TOTAL: line {total[0]}/{total[1]} = {line_pct:.2f}%  "
          f"branch {total[2]}/{total[3]} = {branch_pct:.2f}%")

    failed = False
    for assembly in args.require_assembly:
        if assembly in per_assembly and per_assembly[assembly][1] == 0:
            print(f"error: required assembly has no lines: {assembly}",
                  file=sys.stderr)
            failed = True
        if assembly not in per_assembly:
            print(f"error: required assembly missing from coverage: {assembly}",
                  file=sys.stderr)
            failed = True
    if args.require_assembly:
        # An assembly that is not listed would dilute (or inflate) the
        # totals; fail loudly so the gate configuration gets updated
        # instead of silently covering the wrong set of assemblies.
        for assembly in sorted(set(per_assembly) - set(args.require_assembly)):
            print(f"error: unexpected assembly in coverage: {assembly} "
                  f"(add it to --require-assembly or exclude it)",
                  file=sys.stderr)
            failed = True
    if args.min_branch > 0 and total[3] == 0:
        print("error: no branch data in coverage reports; "
              "branch coverage cannot be verified", file=sys.stderr)
        failed = True
    for (assembly, filename), numbers in sorted(uncovered.items()):
        print(f"uncovered {assembly} {filename}: {numbers}")
    if line_pct < args.min_line:
        print(f"error: line coverage {line_pct:.2f}% is below {args.min_line}%",
              file=sys.stderr)
        failed = True
    if branch_pct < args.min_branch:
        print(f"error: branch coverage {branch_pct:.2f}% is below {args.min_branch}%",
              file=sys.stderr)
        failed = True
    if args.summary_markdown:
        def cell(text):
            return str(text).replace("|", "\\|").replace("\r", " ").replace("\n", " ")
        rows = []
        for assembly, stats in sorted(per_assembly.items()):
            a_line = 100.0 * stats[0] / stats[1]
            a_branch = 100.0 * stats[2] / stats[3] if stats[3] else 100.0
            rows.append(
                f"| {cell(assembly)} | {stats[0]}/{stats[1]} ({a_line:.2f}%) "
                f"| {stats[2]}/{stats[3]} ({a_branch:.2f}%) |")
        rows.append(
            f"| **TOTAL (product)** | **{total[0]}/{total[1]} "
            f"({line_pct:.2f}%)** | **{total[2]}/{total[3]} "
            f"({branch_pct:.2f}%)** |")
        # Uncovered lines, deduplicated per file (several classes can
        # share a source line), capped so a badly broken change does
        # not produce an enormous PR comment.
        uncovered_locations = set()
        for (_assembly, filename), numbers in uncovered.items():
            for number in numbers:
                uncovered_locations.add((filename, number))
        uncovered_entries = [
            f"{filename}:{number}"
            for filename, number in sorted(uncovered_locations)]
        max_uncovered = 50
        if uncovered_entries:
            shown = uncovered_entries[:max_uncovered]
            uncovered_lines = [
                f"Uncovered lines ({len(uncovered_entries)}):",
                "",
                *[f"- `{entry.replace('`', '').replace(chr(10), ' ')}`"
                  for entry in shown],
            ]
            if len(uncovered_entries) > max_uncovered:
                uncovered_lines.append(
                    f"- … and {len(uncovered_entries) - max_uncovered} more")
            uncovered_lines.append("")
        else:
            uncovered_lines = ["No uncovered lines.", ""]
        gate = "❌ failed" if failed else "✅ passed"
        table = "\n".join([
            "## Coverage",
            "",
            f"**Gate: {gate}** (product line >= {args.min_line:g}%, "
            f"branch >= {args.min_branch:g}%)",
            "",
            "| Assembly | Line | Branch |",
            "| --- | ---: | ---: |",
            *rows,
            "",
            *uncovered_lines,
        ])
        try:
            with open(args.summary_markdown, "w", encoding="utf-8") as fh:
                fh.write(table)
        except OSError as error:
            print(f"error: cannot write summary {args.summary_markdown}: "
                  f"{error}", file=sys.stderr)
            failed = True
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
