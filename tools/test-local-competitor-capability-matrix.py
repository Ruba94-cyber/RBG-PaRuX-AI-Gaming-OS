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
    model_list_requests = []
    embedding_requests = []
    chat_requests = []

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
        type(self).model_list_requests.append(provider)
        if provider == "missing":
            self.send(503, {})
            return
        ids = [] if provider == "empty" else ["fixture-embed"]
        if provider in ("chat", "partial"):
            ids = ["fixture-chat"]
        if provider in ("selected", "wrong", "case", "unicode"):
            ids = ["fixture-chat", "fixture-embed", "vector-v1"]
        self.send(200, {"data": [{"id": name} for name in ids]})

    def do_POST(self):
        provider = self.path.split("/")[1]
        method = self.path.rsplit("/", 1)[-1]
        request = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        if method == "completions":
            type(self).chat_requests.append((provider, request["model"]))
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
        type(self).embedding_requests.append((provider, request["model"]))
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
    def run_model_override_fixture(self, providers, overrides, output, switch="-EmbeddingModels"):
        target = Path(output) / "reports"
        server = ThreadingHTTPServer(("127.0.0.1", 0), Fixture)
        thread = threading.Thread(target=server.serve_forever, daemon=True)
        thread.start()
        Fixture.model_list_requests.clear()
        Fixture.embedding_requests.clear()
        Fixture.chat_requests.clear()
        try:
            def ps_string(value):
                return "'" + str(value).replace("'", "''") + "'"

            providers_arg = ",".join(
                ps_string(f"{name}=http://127.0.0.1:{server.server_port}/{name}") for name in providers
            )
            overrides_arg = ",".join(map(ps_string, overrides))
            script = ps_string(ROOT / "scripts" / "benchmark-local-ai-competitors.ps1")
            result = subprocess.run(
                [POWERSHELL, "-NoProfile", "-Command",
                 f"& {script} -Providers @({providers_arg}) {switch} @({overrides_arg}) "
                 f"-OutputDirectory {ps_string(target)} -Repetitions 2"],
                capture_output=True, text=True, timeout=30, check=False,
                env={**os.environ, "LOCALAPPDATA": output, "NO_PROXY": "127.0.0.1"},
            )
            return result, target
        finally:
            server.shutdown()
            server.server_close()
            thread.join()

    def test_exact_embedding_override_never_falls_back_to_another_model(self):
        with tempfile.TemporaryDirectory() as output:
            result, target = self.run_model_override_fixture(
                ("selected", "wrong", "case", "unicode", "empty", "default"),
                ("SELECTED=vector-v1", "wrong=not-advertised", "case=VECTOR-V1",
                 "unicode=vector\u00ad-v1", "empty=vector-v1"), output,
            )
            self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
            report = json.loads((target / "competitor-benchmark.json").read_text(encoding="utf-8-sig"))
            results = report["providers"]
            self.assertEqual(results["selected"]["embedding"]["model"], "vector-v1")
            self.assertEqual(results["default"]["embedding"]["model"], "fixture-embed")
            self.assertEqual(Fixture.embedding_requests,
                             [("selected", "vector-v1")] * 26 + [("default", "fixture-embed")] * 26)
            for name in ("wrong", "case", "unicode", "empty"):
                with self.subTest(name=name):
                    self.assertEqual(results[name]["embedding"]["state"], "NOT RUN")
                    self.assertIn("not advertised", results[name]["embedding"]["reason"])
                    self.assertNotIn("recallAt5", results[name]["embedding"])
            self.assertEqual(results["selected"]["chat"]["model"], "fixture-chat")

    def test_exact_chat_override_rejects_case_and_culture_equivalents(self):
        with tempfile.TemporaryDirectory() as output:
            result, target = self.run_model_override_fixture(
                ("selected", "wrong", "case", "unicode"),
                ("SELECTED=vector-v1", "wrong=not-advertised", "case=VECTOR-V1",
                 "unicode=vector\u00ad-v1"), output, switch="-ChatModels",
            )
            self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
            report = json.loads((target / "competitor-benchmark.json").read_text(encoding="utf-8-sig"))
            results = report["providers"]
            self.assertEqual(results["selected"]["chat"]["model"], "vector-v1")
            self.assertEqual(results["selected"]["chat"]["state"], "DIAGNOSTIC")
            self.assertEqual(Fixture.chat_requests, [("selected", "vector-v1")] * 3)
            for name in ("wrong", "case", "unicode"):
                with self.subTest(name=name):
                    self.assertEqual(results[name]["chat"]["state"], "NOT RUN")
                    self.assertIn("not advertised", results[name]["chat"]["reason"])
                    self.assertFalse(results[name]["chat"]["comparable"])
            comparison = report["chatBenchmark"]["comparison"]
            self.assertFalse(comparison["comparable"])
            self.assertEqual(comparison["unqualifiedRequestedProviders"], ["wrong", "case", "unicode"])

    def test_invalid_chat_model_id_is_not_trimmed_or_sent(self):
        for model in (" vector-v1", "vector-v1 ", "vector\t-v1"):
            with self.subTest(model=repr(model)), tempfile.TemporaryDirectory() as output:
                result, target = self.run_model_override_fixture(
                    ("selected",), (f" selected ={model}",), output, switch="-ChatModels",
                )
                self.assertNotEqual(result.returncode, 0)
                self.assertIn("cannot have outer whitespace or control characters", result.stderr)
                self.assertFalse(target.exists())
                self.assertEqual(Fixture.model_list_requests, [])
                self.assertEqual(Fixture.embedding_requests, [])
                self.assertEqual(Fixture.chat_requests, [])

    def test_invalid_embedding_overrides_reject_before_network_or_output(self):
        for overrides, reason in (
            (("selected",), "Expected provider=modelId"),
            (("selected=   ",), "Invalid EmbeddingModels model ID"),
            (("selected=vector-v1", "SELECTED=another"), "duplicate provider"),
            (("unknown=vector-v1",), "unknown provider"),
        ):
            with self.subTest(overrides=overrides), tempfile.TemporaryDirectory() as output:
                result, target = self.run_model_override_fixture(("selected",), overrides, output)
                self.assertNotEqual(result.returncode, 0)
                self.assertIn(reason, result.stderr)
                self.assertFalse(target.exists())
                self.assertEqual(Fixture.model_list_requests, [])
                self.assertEqual(Fixture.embedding_requests, [])


    def test_non_loopback_parux_is_refused_before_any_output(self):
        configurations = (
            ("benchmark-local-ai-competitors.ps1", "-Providers", "PaRuX=https://example.invalid"),
            ("benchmark-reference-stream.ps1", "-Cases", "PaRuX=https://example.invalid|fixture"),
        )
        with tempfile.TemporaryDirectory() as output:
            for filename, switch, value in configurations:
                with self.subTest(script=filename):
                    target = Path(output) / filename
                    script = ROOT / "scripts" / filename
                    args = [POWERSHELL, "-NoProfile", "-File", str(script), switch, value,
                            "-OutputDirectory", str(target), "-Repetitions", "2"]
                    if switch == "-Cases":
                        args += ["-ModelIdentity", "fixture"]
                    run = subprocess.run(args, capture_output=True, text=True, timeout=12, check=False,
                                         env={**os.environ, "LOCALAPPDATA": output})
                    self.assertNotEqual(run.returncode, 0)
                    self.assertIn("numeric loopback", run.stderr)
                    self.assertFalse(target.exists())

    def test_auto_credential_stays_bound_to_the_announced_core_port(self):
        class CoreFixture(BaseHTTPRequestHandler):
            observed = []

            def log_message(self, *_):
                pass

            def do_GET(self):
                self.observed.append(bool(self.headers.get("X-PaRuX-Token")))
                encoded = b'{"data":[]}'
                self.send_response(200)
                self.send_header("Content-Type", "application/json")
                self.send_header("Content-Length", str(len(encoded)))
                self.end_headers()
                self.wfile.write(encoded)

        with tempfile.TemporaryDirectory() as output:
            server = ThreadingHTTPServer(("127.0.0.1", 0), CoreFixture)
            thread = threading.Thread(target=server.serve_forever, daemon=True)
            thread.start()
            base = f"http://127.0.0.1:{server.server_port}"
            bootstrap = Path(output) / "PaRuX" / "server" / "bootstrap.json"
            bootstrap.parent.mkdir(parents=True)
            script = ROOT / "scripts" / "benchmark-local-ai-competitors.ps1"
            try:
                for index, announced in enumerate((
                        base, f"http://127.0.0.1:{server.server_port ^ 1}")):
                    bootstrap.write_text(json.dumps({
                        "endpoint": announced, "token": "synthetic-benchmark-fixture",
                    }), encoding="utf-8")
                    run = subprocess.run(
                        [POWERSHELL, "-NoProfile", "-File", str(script), "-Providers", f"parux={base}",
                         "-OutputDirectory", str(Path(output) / f"case-{index}")],
                        capture_output=True, text=True, timeout=15, check=False,
                        env={**os.environ, "LOCALAPPDATA": output},
                    )
                    self.assertEqual(run.returncode, 0, run.stderr)
            finally:
                server.shutdown()
                server.server_close()
                thread.join()
            self.assertEqual(CoreFixture.observed, [True, False])

    def test_benchmark_clients_do_not_follow_provider_redirects(self):
        class RedirectFixture(BaseHTTPRequestHandler):
            requests = []

            def log_message(self, *_):
                pass

            def respond(self):
                self.requests.append(self.path)
                if self.path.startswith("/v1/"):
                    self.send_response(307)
                    self.send_header("Location", "/unexpected")
                else:
                    self.send_response(503)
                self.send_header("Content-Length", "0")
                self.end_headers()

            do_GET = respond
            do_POST = respond

        with tempfile.TemporaryDirectory() as output:
            server = ThreadingHTTPServer(("127.0.0.1", 0), RedirectFixture)
            thread = threading.Thread(target=server.serve_forever, daemon=True)
            thread.start()
            base = f"http://127.0.0.1:{server.server_port}"
            try:
                configurations = (
                    ("benchmark-local-ai-competitors.ps1", "-Providers", f"parux={base}"),
                    ("benchmark-reference-stream.ps1", "-Cases", f"parux={base}|fixture"),
                )
                for filename, switch, value in configurations:
                    script = ROOT / "scripts" / filename
                    args = [POWERSHELL, "-NoProfile", "-File", str(script), switch, value,
                            "-OutputDirectory", str(Path(output) / filename), "-Repetitions", "2"]
                    if switch == "-Cases":
                        args += ["-ModelIdentity", "fixture", "-TimeoutSeconds", "5"]
                    subprocess.run(args, capture_output=True, text=True, timeout=20, check=False,
                                   env={**os.environ, "LOCALAPPDATA": output})
            finally:
                server.shutdown()
                server.server_close()
                thread.join()
            self.assertIn("/v1/models", RedirectFixture.requests)
            self.assertIn("/v1/chat/completions", RedirectFixture.requests)
            self.assertNotIn("/unexpected", RedirectFixture.requests)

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
