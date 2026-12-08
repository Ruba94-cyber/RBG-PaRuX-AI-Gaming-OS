"""Run the PowerShell competitor wrapper against local, synthetic HTTP/SSE responses only."""

import json
import os
from pathlib import Path
import subprocess
import tempfile
import threading
import time
import unittest
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

ROOT = Path(__file__).resolve().parents[1]
POWERSHELL = os.environ.get("PARUX_BENCHMARK_TEST_SHELL", "pwsh")


class Fixture(BaseHTTPRequestHandler):
    partial_requests = 0

    def log_message(self, *_):
        pass

    def send(self, code, payload):
        encoded = json.dumps(payload).encode()
        self.send_response(code)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(encoded)))
        self.end_headers()
        self.wfile.write(encoded)

    def do_GET(self):
        provider = self.path.split("/")[1]
        if provider == "missing":
            self.send(503, {})
            return
        ids = [] if provider == "empty" else ["fixture-embed"]
        if provider in ("chat", "partial"):
            ids = ["fixture-chat"]
        self.send(200, {"data": [{"id": name} for name in ids]})

    def do_POST(self):
        provider = self.path.split("/")[1]
        method = self.path.rsplit("/", 1)[-1]
        request = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        if method == "completions":
            if provider == "partial":
                type(self).partial_requests += 1
                if type(self).partial_requests == 3:
                    self.send(500, {"error": "fixture stream failure"})
                    return
            self.send_response(200)
            self.send_header("Content-Type", "text/event-stream")
            self.end_headers()
            for chunk in (
                {"choices": [{"delta": {"content": "Fixture "}, "finish_reason": None}]},
                {"choices": [{"delta": {"content": "complete."}, "finish_reason": None}]},
                {"choices": [{"delta": {}, "finish_reason": "stop"}],
                 "usage": {"completion_tokens": 10, "completion_tokens_details": {"reasoning_tokens": 0}}},
            ):
                self.wfile.write(("data: " + json.dumps(chunk) + "\n\n").encode())
                self.wfile.flush()
                time.sleep(0.03)
            self.wfile.write(b"data: [DONE]\n\n")
            return
        status = {"refused": 405, "unauthorized": 401, "unknown": 404}.get(provider)
        if status:
            self.send(status, {"error": "fixture"})
            return
        vectors = {
            "changed": [[1]] if request["input"] != "probe" else [[1, 2]],
            "zero": [[0, 0]],
            "string": [["1", "2"]],
            "multiple": [[1, 2], [1, 2]],
            "huge": [[1e300, -1e300]],
        }
        self.send(200, {"data": [{"embedding": vec} for vec in vectors.get(provider, [[1, 2]])]})


class MatrixTest(unittest.TestCase):
    def test_accounting_preserves_failures_and_scores_only_full_vectors(self):
        with tempfile.TemporaryDirectory() as output:
            server = ThreadingHTTPServer(("127.0.0.1", 0), Fixture)
            thread = threading.Thread(target=server.serve_forever, daemon=True)
            thread.start()
            try:
                labels = (
                    "good", "changed", "zero", "string", "multiple", "huge", "refused",
                    "unauthorized", "unknown", "missing", "empty", "chat", "partial",
                )
                pairs = ",".join(
                    f"'{name}=http://127.0.0.1:{server.server_port}/{name}'" for name in labels
                )
                script = ROOT / "scripts" / "benchmark-local-ai-competitors.ps1"
                escaped_script = str(script).replace("'", "''")
                escaped_output = str(output).replace("'", "''")
                completed = subprocess.run(
                    [POWERSHELL, "-NoProfile", "-Command",
                     f"& '{escaped_script}' -Providers @({pairs}) -OutputDirectory '{escaped_output}' -Repetitions 2"],
                    capture_output=True, text=True, timeout=60, check=False,
                    env={**os.environ, "LOCALAPPDATA": output, "NO_PROXY": "127.0.0.1"},
                )
                self.assertEqual(completed.returncode, 0, completed.stdout + completed.stderr)
                report = json.loads((Path(output) / "competitor-benchmark.json").read_text(encoding="utf-8-sig"))
            finally:
                server.shutdown()
                server.server_close()
                thread.join()

            cells = {(row["provider"], row["capability"]): row["state"] for row in report["coverageMatrix"]}
            self.assertEqual(len(cells), len(labels) * 2)
            self.assertEqual(cells[("chat", "streaming_chat")], "DIAGNOSTIC")
            self.assertEqual(cells[("partial", "streaming_chat")], "INCONCLUSIVE")
            self.assertEqual(cells[("chat", "embedding_retrieval")], "NOT RUN")
            self.assertEqual(cells[("refused", "embedding_retrieval")], "UNSUPPORTED")
            for name in ("unauthorized", "unknown", "changed", "zero", "string", "multiple"):
                with self.subTest(name=name):
                    self.assertEqual(cells[(name, "embedding_retrieval")], "FAILED")
                    self.assertNotIn("recallAt5", report["providers"][name]["embedding"])
            for name in ("good", "huge"):
                self.assertEqual(cells[(name, "embedding_retrieval")], "DIAGNOSTIC")
                self.assertEqual(report["providers"][name]["embedding"]["dimensions"], 2)
            for name in ("missing", "empty"):
                self.assertEqual(cells[(name, "embedding_retrieval")], "NOT RUN")
                self.assertEqual(cells[(name, "streaming_chat")], "NOT RUN")
            self.assertEqual(report["providers"]["missing"]["discoveryState"], "FAILED")
            self.assertNotIn("PASS", cells.values())


if __name__ == "__main__":
    unittest.main()
