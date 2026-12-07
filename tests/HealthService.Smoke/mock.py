import json
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

delay = 0
calls = 0


class Handler(BaseHTTPRequestHandler):
    def log_message(self, *_):
        pass

    def do_GET(self):
        self.send_json({"calls": calls})

    def do_POST(self):
        global delay, calls
        if self.headers.get("Transfer-Encoding", "").lower() == "chunked":
            parts = []
            while True:
                size = int(self.rfile.readline().strip(), 16)
                if size == 0:
                    self.rfile.read(2)
                    break
                parts.append(self.rfile.read(size))
                self.rfile.read(2)
            raw = b"".join(parts)
        else:
            raw = self.rfile.read(int(self.headers.get("Content-Length", 0)))
        request = json.loads(raw)
        if self.path == "/delay":
            delay = request["seconds"]
            self.send_json({"ok": True})
            return
        calls += 1
        time.sleep(delay)
        data = json.loads(next(m["content"] for m in request["messages"] if m["role"] == "user"))
        message = data["messages"][0]
        result = {"schema_version": 1, "ambiguities": [], "changes": [{
            "change_ref": "create", "action": "create_task", "new_task_ref": "new",
            "employee_id": message["employee_id"], "title": message["text"],
            "evidence_event_ids": [message["event_id"]], "confidence": 1,
        }]}
        try:
            self.send_json({"choices": [{"finish_reason": "stop", "message": {"content": json.dumps(result)}}]})
        except (BrokenPipeError, ConnectionResetError):
            pass

    def send_json(self, value):
        body = json.dumps(value).encode()
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)


ThreadingHTTPServer(("0.0.0.0", 8080), Handler).serve_forever()
