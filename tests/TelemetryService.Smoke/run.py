"""Issue #10: synthetic webhook -> Rabbit -> LLM mock -> durable SignalR -> Jaeger and ELK."""
import argparse
import hashlib
import hmac
import importlib.util
import json
import os
import socket
import subprocess
import time
import urllib.parse
import uuid
from pathlib import Path

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[1]
spec = importlib.util.spec_from_file_location("health_smoke", ROOT / "tests/HealthService.Smoke/run.py")
health = importlib.util.module_from_spec(spec)
spec.loader.exec_module(health)
request, wait = health.request, health.wait
APPS = ("analytics", "dashboard", "ingestion")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--skip-build", action="store_true")
    parser.add_argument("--report", type=Path, help="Write synthetic trace and log evidence JSON")
    args = parser.parse_args()
    project = "teammemory-telemetry-" + uuid.uuid4().hex[:10]
    environment = dict(os.environ)
    with socket.socket() as reservation:
        reservation.bind(("127.0.0.1", 0))
        environment["LOG_COLLECTOR_PORT"] = str(reservation.getsockname()[1])
    command = ["docker", "compose", "--project-directory", str(ROOT), "--env-file", str(HERE / "smoke.env"),
        "-p", project, "-f", str(ROOT / "docker-compose.yml"), "-f", str(ROOT / "docker-compose.logging.yml"), "-f", str(HERE / "compose.yml")]

    def compose(*parts, timeout=180):
        return subprocess.run(command + list(parts), env=environment, check=True, text=True, encoding="utf-8", capture_output=True, timeout=timeout).stdout.strip()

    def url(service, port):
        return "http://" + compose("port", service, str(port))

    correlation = "telemetry-" + uuid.uuid4().hex
    trace = uuid.uuid4().hex
    secrets = [health.TOKEN, "synthetic-llm-secret-control", "synthetic-webhook-secret-control", "synthetic-message-secret-control"]
    try:
        if not args.skip_build:
            compose("build", *APPS, timeout=900)
        compose("up", "-d", "--wait", "postgres", "rabbitmq", "mock-llm", "jaeger", "elasticsearch", timeout=240)
        compose("up", "-d", "logstash", "log-collector", "kibana")
        compose("up", "-d", "--no-build", *APPS)
        urls = {name: url(name, 80) for name in APPS}
        es, jaeger, kibana = url("elasticsearch", 9200), url("jaeger", 16686), url("kibana", 5601)
        for name in APPS:
            wait(name + " ready", lambda name=name: request(urls[name] + "/health/ready")[0] == 200)
        wait("Kibana available", lambda: request(kibana + "/api/status")[0] == 200, timeout=240)
        status, _ = request(kibana + "/api/data_views/data_view", "POST",
            {"data_view": {"title": "teammemory-logs-*", "timeFieldName": "@timestamp"}}, {"kbn-xsrf": "telemetry-smoke"})
        assert status == 200, "Kibana data view creation failed"
        for update_id in (101, 102):
            message = {"message_id": update_id, "date": int(time.time()),
                "from": {"id": health.MANAGER, "is_bot": False, "first_name": "Synthetic"},
                "chat": {"id": health.CHAT, "type": "supergroup", "title": "Synthetic"}, "text": secrets[3]}
            if update_id == 101:
                message.pop("text")
                message["chat"] = {"id": health.MANAGER, "type": "private", "first_name": "Synthetic"}
                message["chat_shared"] = {"request_id": 1, "chat_id": health.CHAT, "title": "Synthetic"}
            status, _ = request(urls["ingestion"] + "/api/telegram/webhook", "POST", {"update_id": update_id, "message": message},
                {"X-Telegram-Bot-Api-Secret-Token": secrets[2], "X-Correlation-ID": correlation,
                 "traceparent": "00-" + trace + "-0123456789abcdef-01"})
            assert status == 200, "Synthetic webhook failed"
        fields = {"auth_date": str(int(time.time())), "user": json.dumps({"id": health.MANAGER, "first_name": "Synthetic"}, separators=(",", ":"))}
        key = hmac.new(b"WebAppData", health.TOKEN.encode(), hashlib.sha256).digest()
        fields["hash"] = hmac.new(key, "\n".join(f"{key}={fields[key]}" for key in sorted(fields)).encode(), hashlib.sha256).hexdigest()
        init_data = urllib.parse.urlencode(fields)
        secrets.append(init_data)
        status, _ = request(urls["dashboard"] + "/hubs/groups/negotiate?" + urllib.parse.urlencode({"negotiateVersion": 1, "initData": init_data}), "POST",
            headers={"traceparent": "00-" + trace + "-0123456789abcdef-01", "X-Correlation-ID": correlation})
        assert status == 200, "Existing SignalR authentication failed"

        def find_trace():
            status, body = request(jaeger + "/api/traces/" + trace)
            if status != 200:
                return None
            data = json.loads(body).get("data", [])
            names = {s["operationName"] for t in data for s in t["spans"]}
            required = {"POST /api/telegram/webhook", "POST /hubs/groups/negotiate", "analytics.batch.process",
                "llm.analyze", "postgresql", "analytics.outbox.publish", "dashboard.signalr.send"}
            return data if required <= names else None

        traces = wait("Jaeger chain reaches durable SignalR server send", find_trace)

        def find_logs():
            status, body = request(es + "/teammemory-logs-*/_search", "POST", {"size": 100,
                "query": {"term": {"properties.correlationId.keyword": correlation}}})
            if status != 200:
                return None
            hits = json.loads(body)["hits"]["hits"]
            services = {hit["_source"]["properties"]["service"] for hit in hits if hit["_source"]["properties"].get("traceId") == trace}
            return hits if services == {"teammemory-" + name for name in APPS} else None

        logs = wait("ELK finds all three services by correlationId", find_logs, timeout=180)
        assert any(hit["_source"]["properties"].get("traceId") == trace for hit in logs), "Trace ID missing from indexed logs"
        all_stdout = compose("logs", "--no-color", "--no-log-prefix", *APPS)
        assert not any(secret in all_stdout for secret in secrets), "Synthetic secret found in stdout"
        for line in all_stdout.splitlines():
            json.loads(line)
        status, indexed = request(es + "/teammemory-logs-*/_search", "POST", {"size": 10000, "query": {"match_all": {}}})
        assert status == 200 and not any(secret in indexed for secret in secrets), "Secret found in ELK"
        status, all_traces = request(jaeger + "/api/traces/" + trace)
        assert status == 200, f"Jaeger search failed: HTTP {status}, {all_traces[:300]}"
        if any(secret in all_traces for secret in secrets):
            leaked_tags = [(s["operationName"], tag["key"]) for t in json.loads(all_traces)["data"] for s in t["spans"]
                for tag in s.get("tags", []) if any(secret in str(tag.get("value")) for secret in secrets)]
            raise AssertionError("Secret found in trace fields: " + str(leaked_tags))
        evidence = {"correlationId": correlation, "traceId": trace,
            "operations": sorted({s["operationName"] for t in traces for s in t["spans"]}),
            "services": sorted({hit["_source"]["properties"]["service"] for hit in logs}),
            "indexedLogs": len(logs), "secretCheck": "PASS", "boundary": "server send; browser receipt is not asserted"}
        if args.report:
            args.report.parent.mkdir(parents=True, exist_ok=True)
            args.report.write_text(json.dumps(evidence, indent=2) + "\n", encoding="utf-8")
        print(json.dumps(evidence, indent=2), flush=True)
        print("PASS: issue #10 end-to-end telemetry", flush=True)
    except Exception:
        print(compose("logs", "--no-color", "--tail", "20", "log-collector", "logstash")[-6000:], flush=True)
        raise
    finally:
        compose("down", "--volumes", "--remove-orphans", timeout=180)


if __name__ == "__main__":
    main()
