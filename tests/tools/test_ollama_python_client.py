"""Contract checks use the real pinned SDK with a synthetic HTTP transport."""
import argparse
import importlib.util
import json
from pathlib import Path
import tempfile
import unittest

import httpx

_runner = Path(__file__).resolve().parents[2] / "tools/validation-runs/verify-ollama-python-client.py"
_spec = importlib.util.spec_from_file_location("parux_ollama_acceptance", _runner)
_probe = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(_probe)
wheel = None


class SdkProbeTests(unittest.TestCase):
    def test_numeric_loopback_only(self):
        for value in ("http://127.0.0.1:8001", "http://[::1]:8001"):
            self.assertEqual(value, _probe.literal_loopback(value))
        for value in ("http://localhost:8001", "https://127.0.0.1:8001", "http://127.0.0.1:8001/x",
                      "http://127.0.0.1:8001?x=y", "http://name@127.0.0.1:8001", "http://127.0.0.1",
                      "http://192.0.2.1:8001", " http://127.0.0.1:8001", "http://[::1:8001"):
            with self.subTest(value=value), self.assertRaises(argparse.ArgumentTypeError):
                _probe.literal_loopback(value)

    def test_wrong_bytes_refuse_import(self):
        with tempfile.TemporaryDirectory() as root:
            wrong = Path(root) / _probe.WHEEL
            wrong.write_bytes(b"not the package")
            with self.assertRaises(ValueError), _probe.load_pinned_client(wrong):
                self.fail("unverified package imported")

    def test_real_target_identity_required(self):
        def client(payload):
            return httpx.Client(base_url="http://127.0.0.1:8001", trust_env=False, follow_redirects=False,
                                transport=httpx.MockTransport(lambda request: httpx.Response(200, json=payload)))
        for value in ({"implementation":"ollama","protocol":"ollama-compatible","schema_version":1},
                      {"implementation":"PaRuX","protocol":"ollama-compatible","schema_version":True},
                      {"implementation":"PaRuX","protocol":"ollama-compatible","schema_version":0}, ["PaRuX"]):
            with client(value) as identity, self.assertRaises(ValueError):
                _probe.verify_parux_identity(identity)
        with client({"implementation":"PaRuX","protocol":"ollama-compatible","schema_version":1}) as identity:
            _probe.verify_parux_identity(identity)

    def test_upstream_sdk_consumes_buffered_and_streamed_wire_shapes(self):
        if wheel is None:
            self.skipTest("Pass the SHA-verified upstream wheel via --wheel.")
        expected = ["GET /api/tags", "GET /api/ps", "POST /api/show", "POST /api/chat", "POST /api/generate"]
        seen: list[str] = []
        stamp = "2000-01-01T00:00:00Z"

        def reply(request):
            self.assertEqual("127.0.0.1", request.url.host)
            seen.append(f"{request.method} {request.url.path}")
            match request.url.path:
                case "/api/tags" | "/api/ps":
                    return httpx.Response(200, json={"models": [{"name": "parux-main", "model": "parux-main"}]})
                case "/api/show":
                    self.assertEqual({"model":"parux-main"}, json.loads(request.content))
                    return httpx.Response(200, json={"model_info": {}, "capabilities": ["completion"]})
                case "/api/chat":
                    body = json.loads(request.content)
                    self.assertFalse(body["stream"])
                    self.assertEqual(_probe.PROMPT, body["messages"][0]["content"])
                    return httpx.Response(200, json={"model": "parux-main", "created_at": stamp,
                        "message": {"role": "assistant", "content": "OLLAMA"}, "done": True})
                case "/api/generate":
                    body = json.loads(request.content)
                    self.assertTrue(body["stream"])
                    self.assertEqual(_probe.PROMPT, body["prompt"])
                    lines = [{"model":"parux-main","created_at":stamp,"response":"OLLAMA","done":False},
                             {"model":"parux-main","created_at":stamp,"response":"","done":True}]
                    return httpx.Response(200, content="".join(json.dumps(line) + "\n" for line in lines),
                                          headers={"Content-Type": "application/x-ndjson"})
            raise AssertionError("Unexpected SDK request")

        with _probe.load_pinned_client(wheel) as client_type:
            client = client_type(host="http://127.0.0.1:1234", trust_env=False, follow_redirects=False,
                                 transport=httpx.MockTransport(reply))
            cases = _probe.exercise(client, "parux-main", live=True)
        self.assertEqual(expected, seen)
        self.assertEqual(["PASS"] * 5, [case["status"] for case in cases])


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--wheel", type=Path)
    wheel = parser.parse_args().wheel
    unittest.main(argv=[__file__], verbosity=2)
