#!/usr/bin/env python3
from __future__ import annotations

import os
import shutil
import subprocess
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
TEST_PROJECT = ROOT / "tests" / "TeamMemory.UnitTests" / "TeamMemory.UnitTests.csproj"
SETTINGS = ROOT / "tests" / "coverage" / "coverlet.runsettings"
CHECK = ROOT / "tests" / "coverage" / "check_coverage.py"
TEST_RESULTS = ROOT / "artifacts" / "unit-tests"
COVERAGE = ROOT / "artifacts" / "coverage"
MINIMUM = "60.00"
DOTNET = os.environ.get("DOTNET_HOST_PATH") or shutil.which("dotnet") or "dotnet"


def run(args: list[str], allow_failure: bool = False) -> int:
    print("> " + " ".join(args), flush=True)
    result = subprocess.run(args, cwd=ROOT)
    if result.returncode != 0 and not allow_failure:
        raise SystemExit(result.returncode)
    return result.returncode


def main() -> int:
    shutil.rmtree(TEST_RESULTS, ignore_errors=True)
    shutil.rmtree(COVERAGE, ignore_errors=True)
    TEST_RESULTS.mkdir(parents=True, exist_ok=True)

    run([DOTNET, "tool", "restore"])
    test_result = run(
        [
            DOTNET,
            "test",
            str(TEST_PROJECT),
            "-c",
            "Release",
            "--results-directory",
            str(TEST_RESULTS),
            "--logger",
            "trx;LogFileName=unit-tests.trx",
            "--collect:XPlat Code Coverage",
            "--settings",
            str(SETTINGS),
        ],
        allow_failure=True,
    )

    # Coverlet may also place a copy under an "In" path; merge only real collector reports.
    reports = sorted(
        report for report in TEST_RESULTS.rglob("coverage.cobertura.xml")
        if "In" not in report.parts
    )
    if not reports:
        print("No Cobertura report was produced by dotnet test.", file=sys.stderr)
        return test_result or 1

    run(
        [
            DOTNET,
            "tool",
            "run",
            "reportgenerator",
            "-reports:" + ";".join(str(report) for report in reports),
            f"-targetdir:{COVERAGE}",
            "-reporttypes:Cobertura;Html;TextSummary",
            "-title:TeamMemory business-logic coverage",
        ]
    )

    merged = COVERAGE / "Cobertura.xml"
    if not merged.exists():
        candidates = sorted(COVERAGE.glob("*.xml"))
        if not candidates:
            print("ReportGenerator did not produce a merged Cobertura report.", file=sys.stderr)
            return test_result or 1
        merged = candidates[0]

    gate_result = subprocess.run(
        [sys.executable, str(CHECK), str(merged), "--minimum", MINIMUM, "--output", str(COVERAGE / "summary.txt")],
        cwd=ROOT,
    )
    if test_result != 0:
        print("Unit tests failed; coverage is reported for diagnostics only.", file=sys.stderr)
        return test_result
    return gate_result.returncode


if __name__ == "__main__":
    raise SystemExit(main())
