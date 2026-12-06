import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[2]))

from deploy.scripts import release_gate


def workflow_run(
    *,
    run_id=1,
    sha="a" * 40,
    branch="main",
    event="push",
    status="completed",
    conclusion="success",
    path=".github/workflows/ci.yml",
    created_at="2026-12-07T00:00:00Z",
    run_number=1,
):
    return release_gate.WorkflowRun(
        id=run_id,
        head_sha=sha,
        head_branch=branch,
        event=event,
        status=status,
        conclusion=conclusion,
        path=path,
        created_at=created_at,
        run_number=run_number,
    )


class ReleaseGateTests(unittest.TestCase):
    def test_latest_success_passes(self):
        runs = [
            workflow_run(run_id=1, created_at="2026-12-07T00:00:00Z"),
            workflow_run(run_id=2, created_at="2026-12-07T01:00:00Z"),
        ]
        selected = release_gate.select_run(runs, "a" * 40, "main")
        self.assertEqual(selected.id, 2)

    def test_latest_failure_blocks_even_if_older_success(self):
        runs = [
            workflow_run(run_id=1, created_at="2026-12-07T00:00:00Z"),
            workflow_run(
                run_id=2,
                conclusion="failure",
                created_at="2026-12-07T01:00:00Z",
            ),
        ]
        with self.assertRaises(release_gate.GateError):
            release_gate.select_run(runs, "a" * 40, "main")

    def test_pending_blocks(self):
        runs = [
            workflow_run(
                run_id=1,
                status="in_progress",
                conclusion=None,
                created_at="2026-12-07T01:00:00Z",
            )
        ]
        with self.assertRaises(release_gate.GateError):
            release_gate.select_run(runs, "a" * 40, "main")

    def test_cancelled_blocks(self):
        runs = [workflow_run(run_id=1, conclusion="cancelled")]
        with self.assertRaises(release_gate.GateError):
            release_gate.select_run(runs, "a" * 40, "main")

    def test_wrong_event_is_not_accepted(self):
        runs = [workflow_run(run_id=1, event="pull_request")]
        with self.assertRaises(release_gate.GateError):
            release_gate.select_run(runs, "a" * 40, "main")

    def test_wrong_branch_is_not_accepted(self):
        runs = [workflow_run(run_id=1, branch="feature")]
        with self.assertRaises(release_gate.GateError):
            release_gate.select_run(runs, "a" * 40, "main")

    def test_release_workflow_is_not_accepted(self):
        runs = [workflow_run(run_id=1, path=".github/workflows/release.yml")]
        with self.assertRaises(release_gate.GateError):
            release_gate.select_run(runs, "a" * 40, "main")

    def test_other_sha_is_not_accepted(self):
        runs = [workflow_run(run_id=1, sha="b" * 40)]
        with self.assertRaises(release_gate.GateError):
            release_gate.select_run(runs, "a" * 40, "main")

    def test_ci_ok_success_is_required(self):
        jobs = [{"id": 1, "name": "backend", "conclusion": "success"}]
        with self.assertRaises(release_gate.GateError):
            release_gate.validate_jobs(jobs)

    def test_ci_ok_failure_blocks(self):
        jobs = [{"id": 1, "name": "ci-ok", "conclusion": "failure"}]
        with self.assertRaises(release_gate.GateError):
            release_gate.validate_jobs(jobs)

    def test_ci_ok_success_passes(self):
        jobs = [{"id": 1, "name": "ci-ok", "conclusion": "success"}]
        self.assertEqual(release_gate.validate_jobs(jobs)["name"], "ci-ok")

    def test_invalid_tag_is_rejected(self):
        for tag in ("1.2.3", "v1.2", "v1.2.3/../../main", ""):
            with self.assertRaises(release_gate.GateError):
                release_gate.validate_tag(tag)

    def test_valid_tag_is_accepted(self):
        self.assertEqual(release_gate.validate_tag("v1.2.3"), "v1.2.3")


if __name__ == "__main__":
    unittest.main()
