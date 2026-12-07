#!/usr/bin/env python3
"""Deploy and verify TeamMemory on the Yandex Cloud k3s cluster.

Python standard library only. Secrets are written to kubectl through stdin and
are never printed. The test namespace uses a synthetic Telegram webhook and a
mock OpenAI-compatible LLM; production uses real K8s Secrets.
"""

from __future__ import annotations

import argparse
import base64
import json
import re
import secrets
import shutil
import subprocess
import sys
import time
import uuid
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
K8S = ROOT / "deploy" / "k8s"
OVERLAYS = K8S / "overlays"
SERVICES = ("analytics", "dashboard", "ingestion", "frontend")
APP_IMAGES = {name: f"ghcr.io/range18/teammemory-{name}" for name in SERVICES}
MODES = {
    "cd-test": {"namespace": "teammemory-cd", "overlay": "cd-test"},
    "production": {"namespace": "teammemory", "overlay": "production"},
}
DIGEST_PATTERN = re.compile(r"^sha256:[0-9a-f]{64}$")


class DeploymentError(RuntimeError):
    pass


def run(command, *, input_text=None, sensitive=False, timeout=600, cwd=ROOT):
    result = subprocess.run(
        command,
        input=input_text,
        text=True,
        encoding="utf-8",
        capture_output=True,
        timeout=timeout,
        cwd=cwd,
    )
    if result.returncode:
        detail = (
            "Sensitive operation failed; check cluster access and the input file."
            if sensitive
            else (result.stderr.strip() or result.stdout.strip())
        )
        raise DeploymentError(f"{command[0]} failed (exit {result.returncode}): {detail}")
    return result.stdout


def kube(args, *command, **kwargs):
    invocation = ["kubectl"]
    if args.context:
        invocation += ["--context", args.context]
    if args.namespace:
        invocation += ["--namespace", args.namespace]
    invocation += list(command)
    return run(invocation, **kwargs)


def kube_raw(args, *command, **kwargs):
    invocation = ["kubectl"]
    if args.context:
        invocation += ["--context", args.context]
    invocation += list(command)
    return run(invocation, **kwargs)


def mode_settings(mode: str) -> dict[str, str]:
    try:
        return MODES[mode]
    except KeyError as error:
        raise DeploymentError(f"Unknown deployment mode: {mode}") from error


def overlay_path(mode: str) -> Path:
    return OVERLAYS / mode_settings(mode)["overlay"]


def ensure_namespace(args, mode: str) -> None:
    namespace_file = overlay_path(mode) / "namespace.yaml"
    kube_raw(args, "apply", "-f", str(namespace_file))


def secret_exists(args, name: str) -> bool:
    output = kube(args, "get", "secret", name, "--ignore-not-found", "-o", "name")
    return bool(output.strip())


def quote_connection_value(value: str) -> str:
    return '"' + value.replace('"', '""') + '"'


def connection_string(database: str, user: str, password: str) -> str:
    return (
        f"Host=postgres;Port=5432;Database={database};"
        f"Username={quote_connection_value(user)};Password={quote_connection_value(password)}"
    )


def read_env(path: Path) -> dict[str, str]:
    values: dict[str, str] = {}
    for line in path.read_text(encoding="utf-8-sig").splitlines():
        if not line.strip() or line.lstrip().startswith("#"):
            continue
        key, separator, value = line.partition("=")
        key, value = key.strip(), value.strip()
        if not separator or not re.fullmatch(r"[A-Z_]+", key) or key in values:
            raise DeploymentError("Invalid or duplicate environment assignment in secret file.")
        if len(value) >= 2 and value[0] == value[-1] and value[0] in "\"'":
            value = value[1:-1]
        values[key] = value
    return values


def production_secret(namespace: str, values: dict[str, str]) -> dict:
    required = (
        "POSTGRES_USER",
        "POSTGRES_PASSWORD",
        "RABBITMQ_DEFAULT_USER",
        "RABBITMQ_DEFAULT_PASS",
        "RABBITMQ_ERLANG_COOKIE",
        "TELEGRAM_BOT_TOKEN",
        "TELEGRAM_WEBHOOK_SECRET",
        "ACME_EMAIL",
    )
    if any(not values.get(key) for key in required):
        raise DeploymentError("Required secret fields are missing; see deploy/k8s/secret.env.example")
    if any("\x00" in value or "\n" in value or "\r" in value for value in values.values()):
        raise DeploymentError("Secret values must be single-line strings")
    if not re.fullmatch(r"[a-z][a-z0-9_]{0,62}", values["POSTGRES_USER"]):
        raise DeploymentError("POSTGRES_USER must be a simple lowercase identifier")
    if not re.fullmatch(r"[A-Za-z0-9_-]{1,256}", values["TELEGRAM_WEBHOOK_SECRET"]):
        raise DeploymentError("Invalid webhook secret format")
    if not re.fullmatch(r"\d+:[A-Za-z0-9_-]+", values["TELEGRAM_BOT_TOKEN"]):
        raise DeploymentError("Invalid Telegram bot token format")
    if values["RABBITMQ_DEFAULT_USER"] == "guest" or len(values["RABBITMQ_ERLANG_COOKIE"]) < 32:
        raise DeploymentError("Use a non-guest RabbitMQ user and a cookie of at least 32 characters")
    data = {
        "POSTGRES_USER": values["POSTGRES_USER"],
        "POSTGRES_PASSWORD": values["POSTGRES_PASSWORD"],
        "RABBITMQ_DEFAULT_USER": values["RABBITMQ_DEFAULT_USER"],
        "RABBITMQ_DEFAULT_PASS": values["RABBITMQ_DEFAULT_PASS"],
        "RABBITMQ_ERLANG_COOKIE": values["RABBITMQ_ERLANG_COOKIE"],
        "TELEGRAM_BOT_TOKEN": values["TELEGRAM_BOT_TOKEN"],
        "TelegramWebhook__SecretToken": values["TELEGRAM_WEBHOOK_SECRET"],
        "LlmApi__ApiKey": values.get("LLM_API_KEY", ""),
        "ACME_EMAIL": values["ACME_EMAIL"],
        "ConnectionStrings__Analytics": connection_string(
            "analytics", values["POSTGRES_USER"], values["POSTGRES_PASSWORD"]
        ),
        "ConnectionStrings__Postgres": connection_string(
            "group_dashboard", values["POSTGRES_USER"], values["POSTGRES_PASSWORD"]
        ),
    }
    return {
        "apiVersion": "v1",
        "kind": "Secret",
        "metadata": {
            "name": "teammemory-secrets",
            "namespace": namespace,
            "labels": {"app.kubernetes.io/part-of": "teammemory"},
        },
        "type": "Opaque",
        "stringData": data,
    }


def demo_secret(namespace: str) -> dict:
    user = "teammemory"
    password = secrets.token_urlsafe(32)
    values = {
        "POSTGRES_USER": user,
        "POSTGRES_PASSWORD": password,
        "RABBITMQ_DEFAULT_USER": "teammemory",
        "RABBITMQ_DEFAULT_PASS": secrets.token_urlsafe(32),
        "RABBITMQ_ERLANG_COOKIE": secrets.token_hex(32),
        "TELEGRAM_BOT_TOKEN": "999999999:" + secrets.token_urlsafe(27),
        "TelegramWebhook__SecretToken": secrets.token_hex(16),
        "LlmApi__ApiKey": "synthetic-only",
        "ACME_EMAIL": "ops@example.com",
        "ConnectionStrings__Analytics": connection_string("analytics", user, password),
        "ConnectionStrings__Postgres": connection_string("group_dashboard", user, password),
    }
    return {
        "apiVersion": "v1",
        "kind": "Secret",
        "metadata": {
            "name": "teammemory-secrets",
            "namespace": namespace,
            "labels": {"app.kubernetes.io/part-of": "teammemory"},
            "annotations": {"teammemory.io/demo": "true"},
        },
        "type": "Opaque",
        "stringData": values,
    }


def create_demo_secret(args) -> None:
    if secret_exists(args, "teammemory-secrets"):
        return
    resource = demo_secret(args.namespace)
    kube(args, "apply", "-f", "-", input_text=json.dumps(resource), sensitive=True)
    print("Created ephemeral demo Secret; values were not printed.")


def create_pull_secret(args, token: str, username: str) -> None:
    if not token:
        return
    auth = base64.b64encode(f"{username}:{token}".encode("utf-8")).decode("ascii")
    docker_config = {
        "auths": {
            "ghcr.io": {
                "username": username,
                "password": token,
                "auth": auth,
            }
        }
    }
    encoded = base64.b64encode(json.dumps(docker_config).encode("utf-8")).decode("ascii")
    resource = {
        "apiVersion": "v1",
        "kind": "Secret",
        "metadata": {"name": "ghcr-pull", "namespace": args.namespace},
        "type": "kubernetes.io/dockerconfigjson",
        "data": {".dockerconfigjson": encoded},
    }
    kube(args, "apply", "-f", "-", input_text=json.dumps(resource), sensitive=True)
    print("Applied ghcr-pull Secret; the token was not printed.")


def ensure_secrets(args, mode: str, ghcr_token: str, ghcr_username: str) -> None:
    if mode == "cd-test":
        create_demo_secret(args)
        if ghcr_token:
            create_pull_secret(args, ghcr_token, ghcr_username)
        return

    if not secret_exists(args, "teammemory-secrets"):
        raise DeploymentError(
            "Production Secret teammemory-secrets is missing. Create it from "
            "deploy/k8s/secret.env.example before deploying; the workflow will not rotate it."
        )
    if ghcr_token:
        create_pull_secret(args, ghcr_token, ghcr_username)
    elif not secret_exists(args, "ghcr-pull"):
        raise DeploymentError(
            "Production image pull Secret ghcr-pull is missing. Create it once or provide GHCR_TOKEN."
        )


def read_images(images_dir: Path, services=SERVICES) -> dict[str, str]:
    images: dict[str, str] = {}
    for service in services:
        path = images_dir / f"{service}.txt"
        if not path.exists():
            raise DeploymentError(f"Missing image digest artifact: {path}")
        text = path.read_text(encoding="utf-8").strip()
        if "=" in text:
            key, value = text.split("=", 1)
            if key.strip() != service:
                raise DeploymentError(f"Unexpected image artifact key in {path}")
            text = value.strip()
        if not text:
            raise DeploymentError(f"Empty image digest artifact: {path}")
        images[service] = text
    return images


def build_temp_overlay(mode: str, images: dict[str, str], pin: str) -> Path:
    if pin not in ("digest", "tag"):
        raise DeploymentError(f"Unknown image pin mode: {pin}")
    if pin == "digest":
        for service, value in images.items():
            if not DIGEST_PATTERN.fullmatch(value):
                raise DeploymentError(f"Invalid digest for {service}: {value!r}")
    source = overlay_path(mode).name
    temp = OVERLAYS / f".tmp-{uuid.uuid4().hex}"
    temp.mkdir(parents=True)
    lines = [
        "apiVersion: kustomize.config.k8s.io/v1beta1",
        "kind: Kustomization",
        "resources:",
        f"  - ../{source}",
    ]
    if images:
        lines.append("images:")
        for service in SERVICES:
            if service not in images:
                continue
            value = images[service]
            if pin == "digest":
                lines += [
                    f"  - name: {APP_IMAGES[service]}",
                    f"    newName: {APP_IMAGES[service]}",
                    f"    digest: {value}",
                ]
            else:
                lines += [
                    f"  - name: {APP_IMAGES[service]}",
                    f"    newName: {APP_IMAGES[service]}",
                    f"    newTag: {value}",
                ]
    (temp / "kustomization.yaml").write_text("\n".join(lines) + "\n", encoding="utf-8")
    return temp


def cleanup_temp(path: Path) -> None:
    shutil.rmtree(path, ignore_errors=True)


def apply_stage(args, temp: Path, stage: str) -> None:
    print(kube(args, "apply", "-k", str(temp), "-l", f"teammemory.io/stage={stage}").strip())


def wait_rollout(args, resource: str, timeout: str = "300s") -> None:
    print(kube(args, "rollout", "status", resource, f"--timeout={timeout}", timeout=330).strip())


def wait_job(args, name: str, timeout: str = "300s") -> None:
    print(
        kube(
            args,
            "wait",
            "--for=condition=complete",
            f"job/{name}",
            f"--timeout={timeout}",
            timeout=330,
        ).strip()
    )


def wait_consumers(args, timeout_seconds: int = 240) -> None:
    deadline = time.monotonic() + timeout_seconds
    last = ""
    while time.monotonic() < deadline:
        try:
            text = kube(
                args,
                "exec",
                "rabbitmq-0",
                "--",
                "rabbitmqctl",
                "-q",
                "list_queues",
                "name",
                "consumers",
                timeout=30,
            )
            queues = {
                parts[0]: int(parts[1])
                for line in text.splitlines()
                if len(parts := line.split()) == 2 and parts[1].isdigit()
            }
            last = ", ".join(f"{name}={queues.get(name, 0)}" for name in ("TelegramMessageCreated", "GroupRegistration"))
            if all(queues.get(name, 0) > 0 for name in ("TelegramMessageCreated", "GroupRegistration")):
                print(f"RabbitMQ consumers attached: {last}")
                return
        except DeploymentError as error:
            last = str(error)
        time.sleep(3)
    raise DeploymentError(f"Application consumers did not attach within {timeout_seconds}s: {last}")


def diagnose(args) -> None:
    for command in (
        ("get", "pods", "-o", "wide"),
        ("get", "jobs"),
        ("get", "events", "--sort-by=.lastTimestamp"),
    ):
        try:
            print(kube(args, *command, timeout=30).strip())
        except Exception:
            pass


def deploy(args) -> None:
    settings = mode_settings(args.mode)
    args.namespace = args.namespace or settings["namespace"]
    ensure_namespace(args, args.mode)
    ensure_secrets(args, args.mode, args.ghcr_token, args.ghcr_username)

    if args.pin == "tag":
        if not args.tag:
            raise DeploymentError("--tag is required when pinning by tag.")
        images = {service: args.tag for service in SERVICES}
    else:
        if not args.images_dir:
            raise DeploymentError("--images-dir is required when pinning by digest.")
        images = read_images(Path(args.images_dir))
    temp = build_temp_overlay(args.mode, images, args.pin)
    try:
        apply_stage(args, temp, "infrastructure")
        for resource in ("statefulset/postgres", "statefulset/rabbitmq", "deployment/jaeger", "deployment/prometheus"):
            wait_rollout(args, resource)
        if args.mode == "cd-test":
            wait_rollout(args, "deployment/mock-llm")

        kube(args, "delete", "job", "database-init", "--ignore-not-found", "--wait=true")
        apply_stage(args, temp, "database-init")
        wait_job(args, "database-init", "180s")

        apply_stage(args, temp, "consumers")
        for name in ("analytics", "dashboard"):
            kube(args, "rollout", "restart", f"deployment/{name}")
            wait_rollout(args, f"deployment/{name}")
        wait_consumers(args)

        apply_stage(args, temp, "edge")
        for name in ("ingestion", "frontend"):
            kube(args, "rollout", "restart", f"deployment/{name}")
            wait_rollout(args, f"deployment/{name}")
        if args.mode == "production":
            kube(args, "rollout", "restart", "deployment/caddy")
            wait_rollout(args, "deployment/caddy")
        print(f"Deployment {args.mode} completed.")
    except Exception:
        diagnose(args)
        if args.rollback_on_failure:
            print("Deployment failed; attempting application rollback.", file=sys.stderr)
            try:
                rollback(args)
            except Exception as error:
                print(f"Rollback also failed: {error}", file=sys.stderr)
        raise
    finally:
        cleanup_temp(temp)


def smoke(args) -> None:
    if args.mode != "cd-test":
        raise DeploymentError("Synthetic smoke is allowed only in the cd-test namespace.")
    args.namespace = args.namespace or mode_settings(args.mode)["namespace"]
    run_id = uuid.uuid4().hex
    smoke_config = {
        "apiVersion": "v1",
        "kind": "ConfigMap",
        "metadata": {"name": "smoke-run", "namespace": args.namespace},
        "data": {"SMOKE_RUN_ID": run_id, "SMOKE_PHASE": "run"},
    }
    kube(args, "apply", "-f", "-", input_text=json.dumps(smoke_config))
    kube(args, "delete", "job", "k8s-smoke", "--ignore-not-found", "--wait=true")
    apply_stage(args, OVERLAYS / "cd-test", "smoke")
    try:
        wait_job(args, "k8s-smoke", "600s")
    finally:
        try:
            print(kube(args, "logs", "job/k8s-smoke", "--all-containers=true", "--tail=500", timeout=30).strip())
        except Exception:
            pass

    chat_id = -(1_000_000_000_000 + int(run_id[:12], 16) % 1_000_000_000_000)
    query = (
        f"SELECT (SELECT count(*) FROM tasks WHERE team_id='{chat_id}'), "
        f"(SELECT count(*) FROM inbox_events WHERE chat_id={chat_id}), "
        f"(SELECT count(*) FROM analysis_batches WHERE chat_id={chat_id} AND status='applied');"
    )
    counts = kube(
        args,
        "exec",
        "-i",
        "postgres-0",
        "--",
        "sh",
        "-ec",
        'psql -v ON_ERROR_STOP=1 -U "$POSTGRES_USER" -d analytics -At',
        input_text=query,
    ).strip()
    if counts != "1|1|1":
        raise DeploymentError(f"Expected exactly one task/inbox/applied batch, got {counts!r}")
    print("Analytics DB: exactly one task, inbox event and applied batch.")


def health(args) -> None:
    args.namespace = args.namespace or mode_settings(args.mode)["namespace"]
    for resource in (
        "statefulset/postgres",
        "statefulset/rabbitmq",
        "deployment/analytics",
        "deployment/dashboard",
        "deployment/ingestion",
        "deployment/frontend",
        "deployment/caddy",
    ):
        wait_rollout(args, resource)
    kube(args, "exec", "deployment/analytics", "--", "curl", "-fsS", "http://127.0.0.1:80/health/ready")
    kube(args, "exec", "deployment/dashboard", "--", "curl", "-fsS", "http://127.0.0.1:80/health/ready")
    kube(args, "exec", "deployment/ingestion", "--", "curl", "-fsS", "http://127.0.0.1:80/health/ready")
    kube(args, "exec", "deployment/frontend", "--", "wget", "-q", "-O", "/dev/null", "http://127.0.0.1/")
    wait_consumers(args)
    print("Production readiness PASS: rollouts, Analytics/Dashboard/Ingestion readiness, frontend and consumers.")


def rollback(args) -> None:
    args.namespace = args.namespace or mode_settings(args.mode)["namespace"]
    restored = []
    for name in SERVICES:
        try:
            kube(args, "rollout", "undo", f"deployment/{name}")
            wait_rollout(args, f"deployment/{name}")
            restored.append(name)
        except DeploymentError as error:
            print(f"Rollback skipped for {name}: {error}", file=sys.stderr)
    if args.mode == "production":
        try:
            kube(args, "rollout", "undo", "deployment/caddy")
            wait_rollout(args, "deployment/caddy")
            restored.append("caddy")
        except DeploymentError as error:
            print(f"Rollback skipped for caddy: {error}", file=sys.stderr)
    if not restored:
        raise DeploymentError("No deployment had a previous revision to restore.")
    print(f"Rollback restored: {', '.join(restored)}")


def rollback_check(args) -> None:
    if args.mode != "cd-test":
        raise DeploymentError("Rollback check is allowed only in the cd-test namespace.")
    args.namespace = args.namespace or mode_settings(args.mode)["namespace"]
    bad_tag = f"{args.tag}-missing-{uuid.uuid4().hex[:8]}"
    print(f"Deploying a deliberately missing Analytics image tag: {bad_tag}")
    kube(
        args,
        "set",
        "image",
        "deployment/analytics",
        f"analytics={APP_IMAGES['analytics']}:{bad_tag}",
    )
    failed = False
    try:
        wait_rollout(args, "deployment/analytics", "60s")
    except DeploymentError:
        failed = True
        print("Expected rollout failure observed.")
    if not failed:
        raise DeploymentError("Broken Analytics image unexpectedly rolled out.")
    kube(args, "rollout", "undo", "deployment/analytics")
    wait_rollout(args, "deployment/analytics")
    smoke(args)
    print("Rollback check PASS: broken rollout failed, undo restored the release, smoke passed.")


def delete_test(args) -> None:
    args.namespace = "teammemory-cd"
    print(
        kube(
            args,
            "delete",
            "namespace",
            "teammemory-cd",
            "--ignore-not-found",
            "--wait=true",
            "--timeout=300s",
            timeout=330,
        ).strip()
    )


def render(args) -> None:
    if args.pin == "tag":
        if not args.tag:
            raise DeploymentError("--tag is required when pinning by tag.")
        images = {service: args.tag for service in SERVICES}
    elif args.images_dir:
        images = read_images(Path(args.images_dir))
    else:
        images = {}
    if images:
        temp = build_temp_overlay(args.mode, images, args.pin)
        try:
            print(run(["kubectl", "kustomize", str(temp)]), end="")
        finally:
            cleanup_temp(temp)
    else:
        print(run(["kubectl", "kustomize", str(overlay_path(args.mode))]), end="")


def secrets_command(args) -> None:
    args.namespace = args.namespace or mode_settings(args.mode)["namespace"]
    ensure_namespace(args, args.mode)
    if args.pull_only:
        if not args.ghcr_token:
            raise DeploymentError("--ghcr-token is required with --pull-only.")
        create_pull_secret(args, args.ghcr_token, args.ghcr_username)
        return
    if args.mode == "cd-test":
        create_demo_secret(args)
        return
    if args.file:
        if secret_exists(args, "teammemory-secrets") and not args.replace:
            raise DeploymentError(
                "Production Secret teammemory-secrets already exists; use --replace only for a deliberate rotation."
            )
        resource = production_secret(args.namespace, read_env(Path(args.file)))
        kube(args, "apply", "-f", "-", input_text=json.dumps(resource), sensitive=True)
        print("Production Secret teammemory-secrets applied; values were not printed.")
        return
    if not secret_exists(args, "teammemory-secrets"):
        raise DeploymentError("Production Secret teammemory-secrets is missing; pass --file.")
    print("Production Secret teammemory-secrets exists; it was not modified.")


def add_common(parser: argparse.ArgumentParser) -> None:
    parser.add_argument("--context", help="kubectl context; defaults to the current context")
    parser.add_argument("--namespace", help="namespace; defaults to the mode namespace")


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description=__doc__)
    sub = parser.add_subparsers(dest="command", required=True)

    render_parser = sub.add_parser("render", help="render Kustomize output")
    add_common(render_parser)
    render_parser.add_argument("--mode", choices=MODES, default="production")
    render_parser.add_argument("--images-dir")
    render_parser.add_argument("--pin", choices=("digest", "tag"), default="digest")
    render_parser.add_argument("--tag")

    deploy_parser = sub.add_parser("deploy", help="staged deploy")
    add_common(deploy_parser)
    deploy_parser.add_argument("--mode", choices=MODES, required=True)
    deploy_parser.add_argument("--images-dir")
    deploy_parser.add_argument("--pin", choices=("digest", "tag"), default="digest")
    deploy_parser.add_argument("--tag")
    deploy_parser.add_argument("--ghcr-token", default="")
    deploy_parser.add_argument("--ghcr-username", default="github-actions")
    deploy_parser.add_argument("--rollback-on-failure", action="store_true")

    smoke_parser = sub.add_parser("smoke", help="synthetic end-to-end smoke")
    add_common(smoke_parser)
    smoke_parser.add_argument("--mode", choices=("cd-test",), default="cd-test")

    health_parser = sub.add_parser("health", help="non-invasive production readiness")
    add_common(health_parser)
    health_parser.add_argument("--mode", choices=("production",), default="production")

    rollback_parser = sub.add_parser("rollback", help="undo application deployments")
    add_common(rollback_parser)
    rollback_parser.add_argument("--mode", choices=MODES, default="production")

    check_parser = sub.add_parser("rollback-check", help="prove rollback on a broken image")
    add_common(check_parser)
    check_parser.add_argument("--mode", choices=("cd-test",), default="cd-test")
    check_parser.add_argument("--tag", required=True)

    delete_parser = sub.add_parser("delete-test", help="delete the ephemeral test namespace")
    add_common(delete_parser)

    secrets_parser = sub.add_parser("secrets", help="create demo or image-pull Secrets")
    add_common(secrets_parser)
    secrets_parser.add_argument("--mode", choices=MODES, required=True)
    secrets_parser.add_argument("--pull-only", action="store_true")
    secrets_parser.add_argument("--file", help="Env file used to create the production Secret")
    secrets_parser.add_argument("--replace", action="store_true", help="Replace an existing production Secret")
    secrets_parser.add_argument("--ghcr-token", default="")
    secrets_parser.add_argument("--ghcr-username", default="github-actions")

    return parser


def main(argv: list[str] | None = None) -> int:
    args = build_parser().parse_args(argv)
    try:
        if args.command == "render":
            render(args)
        elif args.command == "deploy":
            deploy(args)
        elif args.command == "smoke":
            smoke(args)
        elif args.command == "health":
            health(args)
        elif args.command == "rollback":
            rollback(args)
        elif args.command == "rollback-check":
            rollback_check(args)
        elif args.command == "delete-test":
            delete_test(args)
        elif args.command == "secrets":
            secrets_command(args)
        else:
            raise DeploymentError(f"Unknown command: {args.command}")
    except (DeploymentError, OSError, subprocess.SubprocessError) as error:
        print(str(error), file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
