#!/usr/bin/env python3
"""Block a release unless the exact tag commit passed mandatory CI.

The gate reads GitHub Actions metadata only. It never executes code from the
release tag and it never accepts a run of the release workflow as proof.
"""

from __future__ import annotations

import argparse
import json
import os
import re
import subprocess
import sys
import urllib.error
import urllib.parse
import urllib.request
from dataclasses import dataclass
from typing import Any, Iterable

TAG_PATTERN = re.compile(r"^v[0-9]+\.[0-9]+\.[0-9]+(?:[-.][0-9A-Za-z.-]+)?$")
SHA_PATTERN = re.compile(r"^[0-9a-f]{40}$")
CI_WORKFLOW_PATH = ".github/workflows/ci.yml"
API_ROOT = "https://api.github.com"


class GateError(RuntimeError):
    """A release gate rejection with a safe, non-sensitive message."""


@dataclass(frozen=True)
class WorkflowRun:
    id: int
    head_sha: str
    head_branch: str | None
    event: str
    status: str
    conclusion: str | None
    path: str
    created_at: str
    run_number: int


def validate_tag(tag: str) -> str:
    if not tag or not TAG_PATTERN.fullmatch(tag):
        raise GateError(f"Invalid release tag: {tag!r}")
    return tag


def resolve_tag_sha(tag: str, cwd: str | None = None) -> str:
    validate_tag(tag)
    try:
        output = subprocess.check_output(
            ["git", "rev-list", "-n1", f"refs/tags/{tag}"],
            text=True,
            encoding="utf-8",
            cwd=cwd,
            stderr=subprocess.PIPE,
        ).strip()
    except subprocess.CalledProcessError as error:
        detail = (error.stderr or "").strip()
        raise GateError(f"Cannot resolve release tag {tag!r}: {detail or 'git rev-list failed'}") from error
    if not SHA_PATTERN.fullmatch(output):
        raise GateError(f"Release tag {tag!r} did not resolve to a commit SHA.")
    return output


def parse_run(item: dict[str, Any]) -> WorkflowRun:
    try:
        return WorkflowRun(
            id=int(item["id"]),
            head_sha=str(item.get("head_sha") or ""),
            head_branch=item.get("head_branch"),
            event=str(item.get("event") or ""),
            status=str(item.get("status") or ""),
            conclusion=item.get("conclusion"),
            path=str(item.get("path") or ""),
            created_at=str(item.get("created_at") or ""),
            run_number=int(item.get("run_number") or 0),
        )
    except (KeyError, TypeError, ValueError) as error:
        raise GateError("GitHub returned an invalid workflow run object.") from error


def select_run(
    runs: Iterable[WorkflowRun],
    sha: str,
    branch: str,
    workflow_path: str = CI_WORKFLOW_PATH,
) -> WorkflowRun:
    """Return the latest push run for the SHA and reject anything but success.

    A newer queued/in-progress/failed/cancelled run must not be hidden by an
    older successful one, so the selection is made before checking the result.
    """

    candidates = [
        run
        for run in runs
        if run.head_sha == sha
        and run.event == "push"
        and run.head_branch == branch
        and run.path == workflow_path
    ]
    if not candidates:
        raise GateError(
            f"No push run of {CI_WORKFLOW_PATH} found for {sha} on {branch}; "
            "the tag is not covered by mandatory CI."
        )

    candidates.sort(key=lambda run: (run.created_at, run.run_number, run.id), reverse=True)
    latest = candidates[0]
    if latest.status != "completed":
        raise GateError(
            f"The latest CI run {latest.id} for {sha} is {latest.status}, not completed; "
            "pending CI must block a release."
        )
    if latest.conclusion != "success":
        raise GateError(
            f"The latest CI run {latest.id} for {sha} concluded {latest.conclusion!r}, not success."
        )
    return latest


def validate_jobs(jobs: Iterable[dict[str, Any]]) -> dict[str, Any]:
    ci_ok = [job for job in jobs if str(job.get("name")) == "ci-ok"]
    if not ci_ok:
        raise GateError("The successful CI run has no ci-ok job; the aggregate check is missing.")
    job = sorted(ci_ok, key=lambda item: int(item.get("id") or 0))[-1]
    if str(job.get("conclusion")) != "success":
        raise GateError("The ci-ok job is not successful; mandatory CI is not green.")
    return job


class GitHubClient:
    def __init__(self, repo: str, token: str, api_root: str = API_ROOT) -> None:
        if not token:
            raise GateError("GITHUB_TOKEN is required to read workflow runs.")
        self.repo = repo
        self.token = token
        self.api_root = api_root.rstrip("/")

    def _get(self, path: str, params: dict[str, str] | None = None) -> dict[str, Any]:
        url = f"{self.api_root}{path}"
        if params:
            url += "?" + urllib.parse.urlencode(params)
        request = urllib.request.Request(
            url,
            headers={
                "Accept": "application/vnd.github+json",
                "Authorization": f"Bearer {self.token}",
                "User-Agent": "teammemory-release-gate",
                "X-GitHub-Api-Version": "2022-11-28",
            },
        )
        try:
            with urllib.request.urlopen(request, timeout=30) as response:
                payload = json.load(response)
        except urllib.error.HTTPError as error:
            # Never include response bodies or headers: they may contain tokens.
            raise GateError(f"GitHub API returned HTTP {error.code} for {path}.") from error
        except (urllib.error.URLError, TimeoutError, json.JSONDecodeError) as error:
            raise GateError(f"Could not read GitHub API path {path}.") from error
        if not isinstance(payload, dict):
            raise GateError("GitHub API returned an unexpected response shape.")
        return payload

    def workflow_runs(self, workflow: str, sha: str, branch: str) -> list[WorkflowRun]:
        runs: list[dict[str, Any]] = []
        for page in range(1, 11):
            payload = self._get(
                f"/repos/{self.repo}/actions/workflows/{urllib.parse.quote(workflow, safe='')}/runs",
                {
                    "head_sha": sha,
                    "event": "push",
                    "branch": branch,
                    "per_page": "100",
                    "page": str(page),
                },
            )
            batch = payload.get("workflow_runs")
            if not isinstance(batch, list):
                raise GateError("GitHub API did not return workflow_runs.")
            runs.extend(item for item in batch if isinstance(item, dict))
            if len(batch) < 100:
                break
        return [parse_run(item) for item in runs]

    def run_jobs(self, run_id: int) -> list[dict[str, Any]]:
        jobs: list[dict[str, Any]] = []
        for page in range(1, 11):
            payload = self._get(
                f"/repos/{self.repo}/actions/runs/{run_id}/jobs",
                {"per_page": "100", "page": str(page)},
            )
            batch = payload.get("jobs")
            if not isinstance(batch, list):
                raise GateError("GitHub API did not return jobs.")
            jobs.extend(item for item in batch if isinstance(item, dict))
            if len(batch) < 100:
                break
        return jobs


def evaluate(
    *,
    tag: str,
    repo: str,
    token: str,
    branch: str = "main",
    workflow: str = "ci.yml",
    cwd: str | None = None,
    client: GitHubClient | None = None,
) -> tuple[str, WorkflowRun]:
    validate_tag(tag)
    sha = resolve_tag_sha(tag, cwd=cwd)
    github = client or GitHubClient(repo, token)
    runs = github.workflow_runs(workflow, sha, branch)
    latest = select_run(runs, sha, branch, f".github/workflows/{workflow}")
    validate_jobs(github.run_jobs(latest.id))
    return sha, latest


def _write_output(sha: str) -> None:
    output_path = os.environ.get("GITHUB_OUTPUT")
    if not output_path:
        return
    with open(output_path, "a", encoding="utf-8") as output:
        output.write(f"sha={sha}\n")


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--tag", required=True, help="Release tag, for example v1.2.3")
    parser.add_argument("--repo", required=True, help="owner/repository")
    parser.add_argument("--branch", default="main", help="Target branch")
    parser.add_argument("--workflow", default="ci.yml", help="Mandatory CI workflow file")
    parser.add_argument("--cwd", default=None, help="Repository checkout used for tag resolution")
    args = parser.parse_args(argv)

    try:
        sha, run = evaluate(
            tag=args.tag,
            repo=args.repo,
            token=os.environ.get("GITHUB_TOKEN", ""),
            branch=args.branch,
            workflow=args.workflow,
            cwd=args.cwd,
        )
    except GateError as error:
        print(f"RELEASE GATE FAILED: {error}", file=sys.stderr)
        return 1

    print(f"RELEASE GATE PASSED: {args.tag} -> {sha}")
    print(f"CI run: {run.id} ({run.path}) on {run.head_branch}, conclusion={run.conclusion}")
    print("Aggregate job ci-ok: success")
    _write_output(sha)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
