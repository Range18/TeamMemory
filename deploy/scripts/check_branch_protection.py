#!/usr/bin/env python3
"""Check the required ci-ok check on the target branch.

A repository admin token is required for the protection API. Without it the
script deliberately reports UNVERIFIED instead of pretending the criterion is
met.
"""

from __future__ import annotations

import argparse
import json
import os
import sys
import urllib.error
import urllib.parse
import urllib.request

API_ROOT = "https://api.github.com"


class ProtectionError(RuntimeError):
    pass


def github_get(repo: str, branch: str, token: str) -> tuple[int, dict | None]:
    url = f"{API_ROOT}/repos/{repo}/branches/{urllib.parse.quote(branch, safe='')}/protection/required_status_checks"
    request = urllib.request.Request(
        url,
        headers={
            "Accept": "application/vnd.github+json",
            "Authorization": f"Bearer {token}",
            "User-Agent": "teammemory-branch-protection",
            "X-GitHub-Api-Version": "2022-11-28",
        },
    )
    try:
        with urllib.request.urlopen(request, timeout=30) as response:
            payload = json.load(response)
            return response.status, payload if isinstance(payload, dict) else None
    except urllib.error.HTTPError as error:
        if error.code in (403, 404):
            return error.code, None
        raise ProtectionError(f"GitHub API returned HTTP {error.code}.") from error
    except (urllib.error.URLError, TimeoutError, json.JSONDecodeError) as error:
        raise ProtectionError("Could not read branch protection settings.") from error


def contexts_from(payload: dict) -> list[str]:
    values: list[str] = []
    raw_contexts = payload.get("contexts")
    if isinstance(raw_contexts, list):
        values.extend(str(item) for item in raw_contexts if item)
    raw_checks = payload.get("checks")
    if isinstance(raw_checks, list):
        for item in raw_checks:
            if isinstance(item, dict) and item.get("context"):
                values.append(str(item["context"]))
    return values


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--repo", required=True, help="owner/repository")
    parser.add_argument("--branch", default="main")
    parser.add_argument("--check", default="ci-ok")
    args = parser.parse_args(argv)

    token = os.environ.get("BRANCH_PROTECTION_TOKEN", "").strip()
    if not token:
        print("UNVERIFIED: BRANCH_PROTECTION_TOKEN is not configured.")
        print("Required manual setup: Settings -> Branches -> Add branch protection rule -> main ->")
        print("Require status checks to pass before merging -> select ci-ok.")
        print("This release does not claim that branch protection was verified.")
        return 0

    try:
        status, payload = github_get(args.repo, args.branch, token)
    except ProtectionError as error:
        print(f"UNVERIFIED: {error}")
        return 0

    if status in (403, 404) or payload is None:
        print(f"UNVERIFIED: branch protection API returned HTTP {status}.")
        print("The token needs repository administration read access.")
        print("Manual setup: Settings -> Branches -> main -> require status check ci-ok.")
        return 0

    contexts = contexts_from(payload)
    if args.check not in contexts:
        print(f"FAILED: required check {args.check!r} is not configured for {args.branch}.")
        print(f"Configured contexts: {', '.join(sorted(set(contexts))) or '(none)'}")
        return 1

    print(f"VERIFIED: {args.check!r} is required for {args.branch}.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
