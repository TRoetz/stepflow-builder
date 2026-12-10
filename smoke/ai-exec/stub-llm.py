"""Scripted OpenAI-compatible stub for the Analyzer end-to-end verification.

Turn 1 -> a list_directory tool call against E2E_SCOPE (exercises tool dispatch).
Turn 2+ -> a final answer. GET /v1/models -> one model id.
"""
import json
import os
from http.server import BaseHTTPRequestHandler, HTTPServer

SCOPE = os.environ.get("E2E_SCOPE", ".")
calls = {"n": 0}


def tool_call_turn():
    return {
        "choices": [{
            "finish_reason": "tool_calls",
            "message": {
                "role": "assistant",
                "content": "",
                "tool_calls": [{
                    "id": "call_1",
                    "type": "function",
                    "function": {
                        "name": "list_directory",
                        "arguments": json.dumps({"path": SCOPE}),
                    },
                }],
            },
        }]
    }


def final_turn():
    return {
        "choices": [{
            "finish_reason": "stop",
            "message": {"role": "assistant", "content": "# E2E analysis\n\nStub model verified list_directory dispatch."},
        }]
    }


class Handler(BaseHTTPRequestHandler):
    def _send(self, obj):
        data = json.dumps(obj).encode()
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def do_POST(self):
        length = int(self.headers.get("Content-Length", 0))
        self.rfile.read(length)
        calls["n"] += 1
        self._send(tool_call_turn() if calls["n"] == 1 else final_turn())

    def do_GET(self):
        self._send({"data": [{"id": "stub-model"}]})

    def log_message(self, *args):
        pass


if __name__ == "__main__":
    HTTPServer(("127.0.0.1", 5399), Handler).serve_forever()