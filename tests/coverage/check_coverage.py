#!/usr/bin/env python3
from __future__ import annotations

import argparse
import sys
import xml.etree.ElementTree as ET
from dataclasses import dataclass
from decimal import Decimal
from pathlib import Path


@dataclass(frozen=True)
class ClassCoverage:
    name: str
    covered: int
    total: int

    @property
    def percent(self) -> Decimal:
        return Decimal(self.covered) * 100 / Decimal(self.total) if self.total else Decimal(0)


@dataclass(frozen=True)
class CoverageSummary:
    covered: int
    total: int
    classes: tuple[ClassCoverage, ...]

    @property
    def percent(self) -> Decimal:
        return Decimal(self.covered) * 100 / Decimal(self.total) if self.total else Decimal(0)


def analyze(report: Path) -> CoverageSummary:
    root = ET.parse(report).getroot()
    classes: list[ClassCoverage] = []
    for element in root.iter("class"):
        lines = element.findall("./lines/line")
        if not lines:
            continue
        covered = sum(1 for line in lines if int(line.get("hits", "0")) > 0)
        classes.append(ClassCoverage(element.get("name", "<unknown>"), covered, len(lines)))

    classes.sort(key=lambda item: item.name)
    return CoverageSummary(
        covered=sum(item.covered for item in classes),
        total=sum(item.total for item in classes),
        classes=tuple(classes),
    )


def is_passing(summary: CoverageSummary, minimum: Decimal) -> bool:
    return summary.total > 0 and summary.percent > minimum


def render(report: Path, summary: CoverageSummary, minimum: Decimal) -> str:
    passed = is_passing(summary, minimum)
    lines = [
        f"Line coverage: {summary.percent:.2f}% ({summary.covered}/{summary.total} lines)",
        f"Required: strictly > {minimum:.2f}%",
        f"Status: {'PASS' if passed else 'FAIL'}",
        f"Report: {report}",
        "Included classes:",
    ]
    lines.extend(
        f"  {item.percent:6.2f}%  {item.name} ({item.covered}/{item.total})"
        for item in summary.classes
    )
    return "\n".join(lines)


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Check Cobertura line coverage against a strict threshold.")
    parser.add_argument("report", type=Path, help="Path to a Cobertura XML report")
    parser.add_argument("--minimum", default="60.00", help="Minimum line coverage percentage (exclusive)")
    parser.add_argument("--output", type=Path, help="Write the summary to this file as well")
    args = parser.parse_args(argv)

    try:
        summary = analyze(args.report)
    except (OSError, ET.ParseError, ValueError) as error:
        print(f"Cannot read coverage report {args.report}: {error}", file=sys.stderr)
        return 2

    minimum = Decimal(args.minimum)
    text = render(args.report, summary, minimum)
    print(text)
    if args.output:
        args.output.parent.mkdir(parents=True, exist_ok=True)
        args.output.write_text(text + "\n", encoding="utf-8")

    if summary.total == 0:
        print("Coverage report contains no executable lines.", file=sys.stderr)
        return 2
    return 0 if is_passing(summary, minimum) else 1


if __name__ == "__main__":
    raise SystemExit(main())
