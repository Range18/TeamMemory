"""Isolated issue #17 smoke: real images, DB/MQ outages, mock LLM and SignalR long polling."""
import argparse
import hashlib
import hmac
import json
import subprocess
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid
from pathlib import Path

HERE = Path(__file__).resolve().parent
TOKEN = "123456789:" + "a" * 35
MANAGER = 123456789
CHAT = -100123456789
APPS = ("analytics", "dashboard", "ingestion")
HTTP = urllib.request.build_opener(urllib.request.ProxyHandler({}))


def request(url, method="GET", value=None, headers=None, raw=None, timeout=15):
    body = json.dumps(value).encode() if value is not None else raw
    all_headers = dict(headers or {})
    if value is not None:
        all_headers["Content-Type"] = "application/json"
    try:
        with HTTP.open(urllib.request.Request(url, data=body, method=method, headers=all_headers), timeout=timeout) as result:
            return result.status, result.read().decode()
    except urllib.error.HTTPError as error:
        return error.code, error.read().decode()


def wait(label, action, timeout=90):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        try:
            result = action()
            if result:
                print("PASS: " + label, flush=True)
                return result
        except (OSError, ValueError, subprocess.CalledProcessError):
            pass
        time.sleep(1)
    raise RuntimeError("Timed out: " + label)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--skip-build", action="store_true", help="Use already built :health-17 images")
    args = parser.parse_args()
    project = "teammemory-health-" + uuid.uuid4().hex[:10]
    command = ["docker", "compose", "--env-file", str(HERE / "smoke.env"), "-p", project, "-f", str(HERE / "compose.yml")]

    def compose(*parts, timeout=180):
        return subprocess.run(command + list(parts), check=True, text=True, encoding="utf-8", capture_output=True, timeout=timeout).stdout.strip()

    def info(service):
        container = compose("ps", "--all", "-q", service)
        return json.loads(subprocess.check_output(["docker", "inspect", container], text=True, encoding="utf-8"))[0]

    def sql(database, statement):
        return compose("exec", "-T", "postgres", "psql", "-U", "teammemory", "-d", database, "-v", "ON_ERROR_STOP=1", "-tAc", statement)

    try:
        if not args.skip_build:
            compose("build", timeout=900)
        compose("up", "-d", "--wait", "postgres", "rabbitmq", "mock-llm")
        compose("stop", "--timeout", "10", "postgres")
        compose("up", "-d", "--no-build", *APPS, "frontend")
        urls = {name: "http://" + compose("port", name, "80") for name in (*APPS, "frontend")}
        for name in APPS:
            wait(name + " liveness before DB initialization", lambda name=name: request(urls[name] + "/health/live")[0] == 200)
            assert compose("exec", "-T", name, "id", "-u") == "1654", name + " unexpectedly runs as root"
            effective = compose("exec", "-T", name, "sh", "-c", "grep CapEff /proc/1/status").split()[-1]
            assert int(effective, 16) == 0, name + " has unexpected Linux capabilities"
        for name in ("analytics", "dashboard"):
            assert request(urls[name] + "/health/ready")[0] == 503
        assert request(urls["dashboard"] + "/api/groups")[0] == 503
        starts = {name: info(name)["State"]["StartedAt"] for name in APPS}
        wait("Ingestion readiness without DB dependency", lambda: request(urls["ingestion"] + "/health/ready")[0] == 200)

        def webhook(update_id, text=None):
            message = {"message_id": update_id, "date": int(time.time()),
                "from": {"id": MANAGER, "is_bot": False, "first_name": "Health"},
                "chat": {"id": CHAT, "type": "supergroup", "title": "Health smoke"}}
            if text is not None:
                message["text"] = text
            else:
                message["chat"] = {"id": MANAGER, "type": "private", "first_name": "Health"}
                message["chat_shared"] = {"request_id": 1, "chat_id": CHAT, "title": "Health smoke"}
            status, _ = request(urls["ingestion"] + "/api/telegram/webhook", "POST",
                {"update_id": update_id, "message": message}, {"X-Telegram-Bot-Api-Secret-Token": "health-check"})
            assert status == 200, "Synthetic webhook failed"

        webhook(1001)
        webhook(1002, "Startup queue health task")
        time.sleep(3)
        compose("start", "postgres")
        for name in APPS:
            wait(name + " ready after initialization/reconnect", lambda name=name: request(urls[name] + "/health/ready")[0] == 200)
            assert info(name)["State"]["StartedAt"] == starts[name], "Dependency outage restarted " + name

        for dependency, affected in (("postgres", ("analytics", "dashboard")), ("rabbitmq", APPS)):
            compose("stop", "--timeout", "10", dependency)
            for name in affected:
                wait(name + " not ready without " + dependency, lambda name=name: request(urls[name] + "/health/ready")[0] == 503, timeout=45)
                assert request(urls[name] + "/health/live")[0] == 200
            compose("start", dependency)
            for name in APPS:
                wait(name + " recovers after " + dependency, lambda name=name: request(urls[name] + "/health/ready")[0] == 200)
                assert info(name)["State"]["StartedAt"] == starts[name]

        fields = {"auth_date": str(int(time.time())), "user": json.dumps({"id": MANAGER, "first_name": "Health"}, separators=(",", ":"))}
        secret = hmac.new(b"WebAppData", TOKEN.encode(), hashlib.sha256).digest()
        fields["hash"] = hmac.new(secret, "\n".join(f"{key}={fields[key]}" for key in sorted(fields)).encode(), hashlib.sha256).hexdigest()
        init_data = urllib.parse.urlencode(fields)
        auth = {"X-Telegram-Init-Data": init_data}
        frontend = urls["frontend"]
        assert request(frontend + "/")[0] == 200
        assert request(frontend + "/api/auth/me")[0] == 401
        assert request(frontend + "/api/auth/me", headers=auth)[0] == 200
        task_id = str(uuid.uuid4())
        task_headers = {**auth, "Idempotency-Key": task_id}
        tasks_url = frontend + "/api/tasks"
        assert request(tasks_url)[0] == 401
        create = {"chatId": CHAT, "employeeId": MANAGER, "title": "REST smoke task", "estimateDays": 2}
        assert request(tasks_url, "POST", create, task_headers)[0] == 201
        assert request(tasks_url, "POST", create, task_headers)[0] == 200
        assert task_id in request(tasks_url, headers=auth)[1]
        assert request(tasks_url + "/" + task_id, headers=auth)[0] == 200
        assert request(tasks_url + "/" + task_id, "PATCH", {"version": 1, "title": "Updated REST task"}, auth)[0] == 200
        assert request(tasks_url + "/" + task_id, "PATCH", {"version": 1, "title": "Stale"}, auth)[0] == 409
        assert request(tasks_url + "/" + task_id + "?version=2", "DELETE", headers=auth)[0] == 204
        print("PASS: authenticated task CRUD through nginx, server-side membership and optimistic concurrency", flush=True)
        digest_url = frontend + f"/api/groups/{CHAT}/digest"
        wait("Queued startup event reached Dashboard digest", lambda: "Startup queue health task" in request(digest_url, headers=auth)[1])
        wait("REST archive event reached Dashboard via real RabbitMQ", lambda: "Task archived through REST." in request(digest_url, headers=auth)[1])

        negotiate = frontend + "/hubs/groups/negotiate?" + urllib.parse.urlencode({"negotiateVersion": 1, "initData": init_data})
        status, body = request(negotiate, "POST")
        assert status == 200, f"SignalR negotiate failed: HTTP {status}"
        connection = json.loads(body)["connectionToken"]
        hub = frontend + "/hubs/groups?" + urllib.parse.urlencode({"id": connection, "initData": init_data})
        assert request(hub)[0] == 200  # Start the long-polling transport.
        assert request(hub, "POST", raw=b'{"protocol":"json","version":1}\x1e', headers={"Content-Type": "text/plain"})[0] == 200
        assert "{}" in request(hub)[1]
        print("PASS: frontend REST, auth and SignalR handshake through nginx", flush=True)

        compose("stop", "--timeout", "5", "mock-llm")
        webhook(1003, "LLM retry health task")
        wait("LLM failure recorded for retry", lambda: int(sql("analytics", "SELECT COALESCE(max(attempts),0) FROM analysis_batches WHERE status='ready'")) > 0)
        assert request(urls["analytics"] + "/health/live")[0] == 200
        assert request(urls["analytics"] + "/health/ready")[0] == 200
        compose("start", "mock-llm")
        wait("SignalR delivers DigestUpdated after retry", lambda: "DigestUpdated" in request(hub, timeout=45)[1], timeout=60)
        wait("Retry delivered after LLM recovery", lambda: "LLM retry health task" in request(digest_url, headers=auth)[1])
        print("PASS: LLM outage does not remove queue worker readiness or trigger restarts", flush=True)

        for name in APPS:
            assert request(urls[name] + "/metrics")[0] == 200
        started = time.monotonic()
        cli = compose("run", "--rm", "--no-deps", "analytics", "--queues", timeout=25)
        assert time.monotonic() - started < 25 and '"Batches"' in cli
        assert "Now listening" not in cli and "initialization completed" not in cli
        print("PASS: CLI terminates without HTTP listener or hosted workers", flush=True)

        # Stop during an active, deliberately slow LLM request.
        compose("exec", "-T", "mock-llm", "python", "-c",
            "import urllib.request; urllib.request.urlopen(urllib.request.Request('http://localhost:8080/delay',data=b'{\"seconds\":30}',headers={'Content-Type':'application/json'}))")
        previous = int(sql("analytics", "SELECT count(*) FROM analysis_batches"))
        webhook(1004, "Graceful shutdown health task")
        wait("Active batch before shutdown", lambda: int(sql("analytics", "SELECT count(*) FROM analysis_batches WHERE attempts>0")) > previous)
        started = time.monotonic()
        compose("stop", "--timeout", "20", *APPS, timeout=45)
        assert time.monotonic() - started < 25
        for name in APPS:
            assert info(name)["State"]["ExitCode"] == 0, name + " did not stop gracefully"
        print("PASS: graceful shutdown cancels active processing; all services exit 0", flush=True)
        print("PASS: issue #17 smoke completed; non-root binding with all capabilities dropped and namespaced unprivileged_port_start=0", flush=True)
    except Exception:
        logs = compose("logs", "--no-color", "--tail", "40", *APPS)
        print(logs[-12000:], flush=True)  # Only synthetic test configuration/data are mounted.
        raise
    finally:
        compose("down", "--volumes", "--remove-orphans")


if __name__ == "__main__":
    main()
