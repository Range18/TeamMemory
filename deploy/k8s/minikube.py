#!/usr/bin/env python3
"""Explicit-context minikube workflow. Python standard library only; never reads root .env."""

import argparse
import json
from pathlib import Path
import re
import secrets
import subprocess
import sys
import time
import uuid

ROOT = Path(__file__).resolve().parents[2]
K8S = ROOT / "deploy" / "k8s"
NAMESPACE = "teammemory"
IMAGES = {"analytics": "AnalyticsService", "dashboard": "DashboardService", "ingestion": "IngestionService"}


def run(command, *, input_text=None, sensitive=False, timeout=600, cwd=ROOT):
    result = subprocess.run(command, input=input_text, text=True, encoding="utf-8",
                            capture_output=True, timeout=timeout, cwd=cwd)
    if result.returncode:
        # kubectl may echo the submitted resource on errors: do not leak a Secret.
        detail = "Sensitive operation failed; check cluster access and the input file." if sensitive else result.stderr.strip()
        raise RuntimeError(f"{command[0]} failed (exit {result.returncode}): {detail}")
    return result.stdout


def kube(args, *command, **kwargs):
    return run(["kubectl", "--context", args.profile, "--namespace", NAMESPACE, *command], **kwargs)


def require_cluster(args):
    state = json.loads(run(["minikube", "-p", args.profile, "status", "-o", "json"], timeout=30))
    if any(state.get(key) != "Running" for key in ("Host", "Kubelet", "APIServer")):
        raise RuntimeError("Selected minikube profile is not running")


def read_env(path):
    values = {}
    for line in Path(path).read_text(encoding="utf-8-sig").splitlines():
        if not line.strip() or line.lstrip().startswith("#"):
            continue
        key, separator, value = line.partition("=")
        key, value = key.strip(), value.strip()
        if not separator or not re.fullmatch(r"[A-Z_]+", key) or key in values:
            raise ValueError("Invalid or duplicate environment assignment")
        if len(value) >= 2 and value[0] == value[-1] and value[0] in "\"'":
            value = value[1:-1]
        values[key] = value
    return values


def connection_string(database, user, password):
    def quote(value):
        return '"' + value.replace('"', '""') + '"'
    return f"Host=postgres;Port=5432;Database={database};Username={quote(user)};Password={quote(password)}"


def secret_resource(values, demo):
    required = ("POSTGRES_USER", "POSTGRES_PASSWORD", "RABBITMQ_DEFAULT_USER", "RABBITMQ_DEFAULT_PASS",
                "RABBITMQ_ERLANG_COOKIE", "TELEGRAM_BOT_TOKEN", "TELEGRAM_WEBHOOK_SECRET")
    if any(not values.get(key) for key in required):
        raise ValueError("Required secret fields are missing; see secret.env.example")
    if any("\x00" in value or "\n" in value or "\r" in value for value in values.values()):
        raise ValueError("Secret values must be single-line strings")
    if not re.fullmatch(r"[a-z][a-z0-9_]{0,62}", values["POSTGRES_USER"]):
        raise ValueError("POSTGRES_USER must be a simple lowercase identifier")
    if not re.fullmatch(r"[A-Za-z0-9_-]{1,256}", values["TELEGRAM_WEBHOOK_SECRET"]):
        raise ValueError("Invalid webhook secret format")
    if not re.fullmatch(r"\d+:[A-Za-z0-9_-]+", values["TELEGRAM_BOT_TOKEN"]):
        raise ValueError("Invalid Telegram bot token format")
    if values["RABBITMQ_DEFAULT_USER"] == "guest" or len(values["RABBITMQ_ERLANG_COOKIE"]) < 32:
        raise ValueError("Use a non-guest RabbitMQ user and a cookie of at least 32 characters")
    data = {key: values[key] for key in required if key != "TELEGRAM_WEBHOOK_SECRET"}
    data.update({
        "TelegramWebhook__SecretToken": values["TELEGRAM_WEBHOOK_SECRET"],
        "LlmApi__ApiKey": values.get("LLM_API_KEY", ""),
        "ConnectionStrings__Analytics": connection_string("analytics", values["POSTGRES_USER"], values["POSTGRES_PASSWORD"]),
        "ConnectionStrings__Postgres": connection_string("group_dashboard", values["POSTGRES_USER"], values["POSTGRES_PASSWORD"]),
    })
    return {"apiVersion": "v1", "kind": "Secret", "metadata": {
        "name": "teammemory-secrets", "namespace": NAMESPACE,
        "labels": {"app.kubernetes.io/part-of": "teammemory"},
        "annotations": {"teammemory.io/demo": str(demo).lower()},
    }, "type": "Opaque", "stringData": data}


def create_secrets(args):
    # Avoid rotating initialized DB/broker credentials by re-running a setup command.
    if kube(args, "get", "namespace", NAMESPACE, "--ignore-not-found", "-o", "name").strip():
        if kube(args, "get", "secret", "teammemory-secrets", "--ignore-not-found", "-o", "name").strip():
            raise RuntimeError("Secret already exists. Reuse it; credential rotation requires a separate data-aware procedure.")
    if args.demo:
        values = {key: secrets.token_urlsafe(32) for key in (
            "POSTGRES_PASSWORD", "RABBITMQ_DEFAULT_PASS", "RABBITMQ_ERLANG_COOKIE", "TELEGRAM_WEBHOOK_SECRET")}
        values.update({"POSTGRES_USER": "teammemory", "RABBITMQ_DEFAULT_USER": "teammemory",
                       "TELEGRAM_BOT_TOKEN": "999999999:" + secrets.token_urlsafe(27), "LLM_API_KEY": "synthetic-only"})
    else:
        values = read_env(args.file)
    resource = secret_resource(values, args.demo)
    kube(args, "apply", "-f", str(K8S / "base" / "namespace.yaml"))
    kube(args, "create", "-f", "-", input_text=json.dumps(resource), sensitive=True)
    print("Created teammemory-secrets; values were not printed or written to disk.")


def overlay(args):
    return K8S / ("demo" if args.demo else "base")


def assert_mode(args):
    # Fetch only a non-sensitive annotation, never the contents of the Secret.
    mode = kube(args, "get", "secret", "teammemory-secrets", "-o",
                'jsonpath={.metadata.annotations.teammemory\\.io/demo}').strip()
    if mode != str(args.demo).lower():
        raise RuntimeError("Secret mode does not match deployment mode; use a separate profile for live/demo data.")


def apply_stage(args, stage):
    print(kube(args, "apply", "-k", str(overlay(args)), "-l", f"teammemory.io/stage={stage}").strip())


def rollout(args, resource):
    print(kube(args, "rollout", "status", resource, "--timeout=300s", timeout=330).strip())


def wait_consumers(args):
    # Matches DefaultEndpointNameFormatter for TelegramMessageCreatedConsumer and GroupRegistrationConsumer.
    deadline = time.monotonic() + 180
    while time.monotonic() < deadline:
        text = kube(args, "exec", "rabbitmq-0", "--", "rabbitmqctl", "-q", "list_queues", "name", "consumers", timeout=30)
        queues = {parts[0]: int(parts[1]) for line in text.splitlines()
                  if len(parts := line.split()) == 2 and parts[1].isdigit()}
        if all(queues.get(name, 0) > 0 for name in ("TelegramMessageCreated", "GroupRegistration")):
            return
        time.sleep(2)
    raise RuntimeError("Application consumers did not attach; ingestion has not been deployed")


def deploy(args):
    assert_mode(args)
    apply_stage(args, "infrastructure")
    for resource in ("statefulset/postgres", "statefulset/rabbitmq", "deployment/jaeger", "deployment/prometheus"):
        rollout(args, resource)
    if args.demo:
        rollout(args, "deployment/mock-llm")
    kube(args, "delete", "job", "database-init", "--ignore-not-found", "--wait=true")
    apply_stage(args, "database-init")
    print(kube(args, "wait", "--for=condition=complete", "job/database-init", "--timeout=180s", timeout=210).strip())
    apply_stage(args, "consumers")
    for name in ("analytics", "dashboard"):
        # Fixed local tags and env ConfigMaps/Secrets may change without a pod-template diff.
        kube(args, "rollout", "restart", "deployment/" + name)
        rollout(args, "deployment/" + name)
    wait_consumers(args)
    apply_stage(args, "edge")
    for name in ("ingestion", "frontend"):
        kube(args, "rollout", "restart", "deployment/" + name)
        rollout(args, "deployment/" + name)
    print("Deployed. Analytics HTTP health/probes remain a separate task (#17); run the demo smoke check.")


def smoke(args):
    args.demo = True
    assert_mode(args)
    config = json.loads(kube(args, "get", "configmap", "teammemory-config", "-o", "json"))["data"]
    if config.get("TEAMMEMORY_DEMO") != "true" or config.get("LlmApi__Endpoint") != "http://mock-llm:8080/chat/completions":
        raise RuntimeError("Smoke check is allowed only with the deployed synthetic demo overlay")
    run_id = uuid.uuid4().hex
    for phase in ("run", "verify"):
        if phase == "verify" and args.restart_stateful:
            for name in ("postgres", "rabbitmq"):
                kube(args, "rollout", "restart", "statefulset/" + name)
                rollout(args, "statefulset/" + name)
            for name in ("analytics", "dashboard"):
                kube(args, "rollout", "restart", "deployment/" + name)
                rollout(args, "deployment/" + name)
            wait_consumers(args)
        settings = {"apiVersion": "v1", "kind": "ConfigMap", "metadata": {
            "name": "smoke-run", "namespace": NAMESPACE,
        }, "data": {"SMOKE_RUN_ID": run_id, "SMOKE_PHASE": phase}}
        kube(args, "apply", "-f", "-", input_text=json.dumps(settings))
        kube(args, "delete", "job", "k8s-smoke", "--ignore-not-found", "--wait=true")
        apply_stage(args, "smoke")
        try:
            kube(args, "wait", "--for=condition=complete", "job/k8s-smoke", "--timeout=240s", timeout=270)
        finally:
            print(kube(args, "logs", "job/k8s-smoke", "--all-containers=true", timeout=30).strip())
        chat_id = -(1_000_000_000_000 + uuid.UUID(run_id).int % 1_000_000_000_000)
        query = (f"SELECT (SELECT count(*) FROM tasks WHERE team_id='{chat_id}'), "
                 f"(SELECT count(*) FROM inbox_events WHERE chat_id={chat_id}), "
                 f"(SELECT count(*) FROM analysis_batches WHERE chat_id={chat_id} AND status='applied');")
        counts = kube(args, "exec", "-i", "postgres-0", "--", "sh", "-ec",
                      'psql -v ON_ERROR_STOP=1 -U "$POSTGRES_USER" -d analytics -At', input_text=query).strip()
        if counts != "1|1|1":
            raise RuntimeError("Expected exactly one Analytics task/inbox/applied batch for the smoke run")
        print("Analytics DB: exactly one task, inbox event and applied batch.")
    print("Smoke PASS; PostgreSQL-backed API and durable RabbitMQ marker verified."
          + (" Stateful pods were restarted between phases." if args.restart_stateful else " No stateful restart requested."))


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--profile", default="teammemory", help="Dedicated minikube profile/context (never current-context)")
    sub = parser.add_subparsers(dest="command", required=True)
    sub.add_parser("start")
    sub.add_parser("build")
    secrets_parser = sub.add_parser("secrets")
    secret_source = secrets_parser.add_mutually_exclusive_group(required=True)
    secret_source.add_argument("--demo", action="store_true")
    secret_source.add_argument("--file", type=Path)
    for command in ("render", "deploy"):
        sub.add_parser(command).add_argument("--demo", action="store_true")
    smoke_parser = sub.add_parser("smoke")
    smoke_parser.add_argument("--restart-stateful", action="store_true")
    sub.add_parser("status")
    sub.add_parser("stop")
    sub.add_parser("destroy").add_argument("--destroy-data", action="store_true", required=True)
    args = parser.parse_args(argv)
    if not re.fullmatch(r"[a-z][a-z0-9-]{0,40}", args.profile):
        raise ValueError("Use a simple dedicated minikube profile name")
    if args.command == "render":
        print(run(["kubectl", "kustomize", str(overlay(args))]), end="")
        return
    if args.command == "start":
        print(run(["minikube", "-p", args.profile, "start", "--driver=docker", "--cpus=4", "--memory=6144"], timeout=900))
        return
    require_cluster(args)
    if args.command == "secrets":
        create_secrets(args)
    elif args.command == "build":
        for name, service in IMAGES.items():
            print(run(["minikube", "-p", args.profile, "image", "build", "-t", f"teammemory/{name}:k8s-local",
                       "-f", f"src/{service}/Dockerfile", "."], timeout=1800))
        print(run(["minikube", "-p", args.profile, "image", "build", "-t", "teammemory/frontend:k8s-local",
                   "-f", "Dockerfile", "."], timeout=1800, cwd=ROOT / "frontend"))
    elif args.command == "deploy":
        deploy(args)
    elif args.command == "smoke":
        smoke(args)
    elif args.command == "status":
        print(kube(args, "get", "pods,deployments,statefulsets,jobs,services,pvc"))
    elif args.command == "stop":
        kube(args, "delete", "job", "k8s-smoke", "database-init", "--ignore-not-found", "--wait=true")
        print(kube(args, "scale", "deployment,statefulset", "--all", "--replicas=0"))
        print("Stopped workloads; namespace, Secrets and PVCs retained. Use deploy with the SAME mode to resume.")
    elif args.command == "destroy":
        print(kube(args, "delete", "namespace", NAMESPACE, "--wait=true", timeout=600))
        print("Deleted namespace and PVCs. The minikube profile still exists.")


if __name__ == "__main__":
    try:
        main()
    except (RuntimeError, ValueError, OSError, subprocess.SubprocessError) as error:
        # Parsed secrets never appear in these errors; do not dump input or a traceback.
        print(str(error), file=sys.stderr)
        raise SystemExit(1)
