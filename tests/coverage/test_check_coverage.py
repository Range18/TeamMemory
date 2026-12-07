import io
import tempfile
import unittest
from contextlib import redirect_stdout
from pathlib import Path

from check_coverage import analyze, is_passing, main


def write_report(directory: Path, classes: list[tuple[str, int, int]]) -> Path:
    class_xml = []
    for name, covered, total in classes:
        lines = "".join(
            f'<line number="{index + 1}" hits="{1 if index < covered else 0}"/>'
            for index in range(total)
        )
        class_xml.append(
            f'<class name="{name}" filename="{name}.cs"><lines>{lines}</lines></class>'
        )
    report = directory / "coverage.xml"
    report.write_text(
        '<coverage line-rate="0"><packages><package name="Test"><classes>'
        + "".join(class_xml)
        + "</classes></package></packages></coverage>",
        encoding="utf-8",
    )
    return report


class CoverageGateTests(unittest.TestCase):
    def test_exactly_sixty_percent_fails(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            report = write_report(Path(temporary), [("Namespace.Class", 600, 1000)])
            with redirect_stdout(io.StringIO()):
                self.assertEqual(1, main([str(report), "--minimum", "60.00"]))
            self.assertFalse(is_passing(analyze(report), 60))

    def test_sixty_point_zero_one_percent_passes(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            report = write_report(Path(temporary), [("Namespace.Class", 6001, 10000)])
            with redirect_stdout(io.StringIO()):
                self.assertEqual(0, main([str(report), "--minimum", "60.00"]))
            self.assertTrue(is_passing(analyze(report), 60))

    def test_empty_report_is_not_a_pass(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            report = write_report(Path(temporary), [])
            summary = analyze(report)
            self.assertEqual(0, summary.total)
            self.assertFalse(is_passing(summary, 60))

    def test_class_rates_are_reported(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            report = write_report(
                Path(temporary),
                [("Namespace.A", 2, 4), ("Namespace.B", 3, 3)],
            )
            summary = analyze(report)
            self.assertEqual(5, summary.covered)
            self.assertEqual(7, summary.total)
            self.assertEqual(["Namespace.A", "Namespace.B"], [item.name for item in summary.classes])
            self.assertEqual(50, summary.classes[0].percent)


if __name__ == "__main__":
    unittest.main()
