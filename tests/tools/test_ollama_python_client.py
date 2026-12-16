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


class RejectedSelector(Exception):
    def __init__(self, status_code):
        self.status_code = status_code


def scope_client(status=403, stream=None):
    def handler(request):
        if request.method != "GET" or request.url.path != "/api/v1/conversations":
            raise AssertionError("Unexpected owner boundary request")
        return httpx.Response(status, stream=stream) if stream is not None else httpx.Response(status)
    return httpx.Client(base_url="http://127.0.0.1:8001", trust_env=False, follow_redirects=False,
                        transport=httpx.MockTransport(handler))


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

    def test_completion_receipts_distinguish_success_and_unsuccessful_terminal_reasons(self):
        from types import SimpleNamespace as Record

        def run(reason, *, done=True):
            def reply():
                yield Record(model="parux-main", done=False, done_reason=None, response="OLLAMA")
                yield Record(model="parux-main", done=done, done_reason=reason, response="")

            class Client:
                def list(self):
                    return Record(models=[])

                ps = list

                def show(self, model):
                    if model == " ":
                        raise RejectedSelector(400)
                    if model == "parux-test-absent-model":
                        raise RejectedSelector(404)
                    return Record(capabilities=["completion"])

                def chat(self, **args):
                    return Record(model="parux-main", done=done, done_reason=reason, message=Record(content="OLLAMA"))

                def generate(self, **args):
                    return reply()

            with scope_client() as identity:
                results = _probe.exercise(Client(), identity, "parux-main", live=True)
            return [case["status"] for case in results if case["check"] in ("buffered_chat", "streamed_generate")]

        for reason in (None, "stop", "length"):
            with self.subTest(reason=reason):
                self.assertEqual(["PASS", "PASS"], run(reason))
        for reason in ("error", "cancelled", "content_filter", "tool_calls", "unrecognized"):
            with self.subTest(reason=reason):
                self.assertEqual(["FAIL", "FAIL"], run(reason))
        self.assertEqual(["FAIL", "FAIL"], run(None, done=False))

    def test_python_probe_enforces_scope_and_invalid_selectors_before_any_live_generation(self):
        from types import SimpleNamespace as Record

        class PrivateBody(httpx.SyncByteStream):
            read = False
            closed = False
            def __iter__(self):
                self.read = True
                raise AssertionError("Owner body must never be read")
            def close(self):
                self.closed = True

        class Client:
            def list(self):
                return Record(models=[])
            ps = list
            def show(self, model):
                if model == " ":
                    raise RejectedSelector(400)
                if model == "parux-test-absent-model":
                    raise RejectedSelector(404)
                return Record(capabilities=["completion"])
            def chat(self, **args):
                raise AssertionError("Failed authority preflight must not send a prompt")

        body = PrivateBody()
        with scope_client(200, body) as identity:
            cases = _probe.exercise(Client(), identity, "parux-main", live=True)
        self.assertEqual({"whitespace_model": "PASS", "unknown_model": "PASS", "owner_scope_rejected": "FAIL",
                          "buffered_chat": "BLOCKED", "streamed_generate": "BLOCKED",
                          "client_closes_active_stream": "BLOCKED"},
                         {row["check"]: row["status"] for row in cases[3:]})
        self.assertTrue(body.closed)
        self.assertFalse(body.read)

        with scope_client(401) as identity:
            cases = _probe.exercise(Client(), identity, "parux-main", live=False)
        self.assertEqual(["PASS"] * 6 + ["NOT RUN"] * 3, [case["status"] for case in cases])

    def test_live_evidence_requires_the_exact_alias_and_lifecycle_on_each_used_frame(self):
        from types import SimpleNamespace as Record

        selected = "parux-main"
        other = "fixture-other-model"
        fields = {
            "buffered_chat": (selected, True),
            "streamed_payload": (selected, False),
            "streamed_terminal": (selected, True),
            "client_closes_active_stream": (selected, False),
        }

        def run(altered, pair):
            frames = fields | {altered: pair}
            closed = []

            def row(name, **data):
                alias, done = frames[name]
                return Record(model=alias, done=done, done_reason=None, **data)

            class Client:
                def list(self):
                    return Record(models=[])

                ps = list

                def show(self, model):
                    if model == " ":
                        raise RejectedSelector(400)
                    if model == "parux-test-absent-model":
                        raise RejectedSelector(404)
                    return Record(capabilities=["completion"])

                def chat(self, **args):
                    return row("buffered_chat", message=Record(content="OLLAMA"))

                def generate(self, **args):
                    lane = "streamed_generate" if args["prompt"] == _probe.PROMPT else "client_closes_active_stream"
                    try:
                        if lane == "streamed_generate":
                            yield row("streamed_payload", response="OLLAMA")
                            yield row("streamed_terminal", response="")
                        else:
                            yield row(lane, response="1 ")
                    finally:
                        closed.append(lane)

            with scope_client() as identity:
                rows = _probe.exercise(Client(), identity, selected, live=True)
            self.assertEqual(["streamed_generate", "client_closes_active_stream"], closed)
            self.assertNotIn(other, json.dumps(rows))
            return {row["check"]: row["status"] for row in rows[6:]}

        expected = {"buffered_chat": "PASS", "streamed_generate": "PASS", "client_closes_active_stream": "PASS"}
        self.assertEqual(expected, run("buffered_chat", (selected, True)))
        for frame, (_, done) in fields.items():
            lane = "streamed_generate" if frame.startswith("streamed_") else frame
            for pair in ((other, done), (selected, None)):
                with self.subTest(frame=frame, pair=pair):
                    self.assertEqual(expected | {lane: "FAIL"}, run(frame, pair))

    def test_upstream_sdk_consumes_buffered_and_streamed_wire_shapes(self):
        if wheel is None:
            self.skipTest("Pass the SHA-verified upstream wheel via --wheel.")
        expected = ["GET /api/tags", "GET /api/ps", "POST /api/show", "POST /api/show", "POST /api/show",
                    "GET /api/v1/conversations", "POST /api/chat",
                    "POST /api/generate", "POST /api/generate"]
        stamp = "2000-01-01T00:00:00Z"

        class TrackedResponse(httpx.SyncByteStream):
            def __init__(self, early_end):
                self.early_end = early_end
                self.closed = False
                self.read_past_first_chunk = False

            def __iter__(self):
                yield (json.dumps({"model": "parux-main", "created_at": stamp,
                                   "response": "1 ", "done": self.early_end}) + "\n").encode()
                self.read_past_first_chunk = True

            def close(self):
                self.closed = True

        seen: list[str] = []
        tracked = TrackedResponse(early_end=False)
        done_reason = None

        def reply(request):
            self.assertEqual("127.0.0.1", request.url.host)
            seen.append(f"{request.method} {request.url.path}")
            match request.url.path:
                case "/api/tags" | "/api/ps":
                    return httpx.Response(200, json={"models": [{"name": "parux-main", "model": "parux-main"}]})
                case "/api/show":
                    selector = json.loads(request.content)["model"]
                    if selector == " ":
                        return httpx.Response(400, json={"error": "invalid"})
                    if selector == "parux-test-absent-model":
                        return httpx.Response(404, json={"error": "unknown"})
                    self.assertEqual("parux-main", selector)
                    return httpx.Response(200, json={"model_info": {}, "capabilities": ["completion"]})
                case "/api/v1/conversations":
                    return httpx.Response(403, json={"error": "scope denied"})
                case "/api/chat":
                    body = json.loads(request.content)
                    self.assertFalse(body["stream"])
                    self.assertEqual(_probe.PROMPT, body["messages"][0]["content"])
                    return httpx.Response(200, json={"model": "parux-main", "created_at": stamp,
                        "message": {"role": "assistant", "content": "OLLAMA"},
                        "done": True, "done_reason": done_reason})
                case "/api/generate":
                    body = json.loads(request.content)
                    self.assertTrue(body["stream"])
                    if body["prompt"] != _probe.PROMPT:
                        self.assertEqual(128, body["options"]["num_predict"])
                        return httpx.Response(200, stream=tracked,
                                              headers={"Content-Type": "application/x-ndjson"})
                    lines = [{"model":"parux-main","created_at":stamp,"response":"OLLAMA","done":False},
                             {"model":"parux-main","created_at":stamp,"response":"","done":True,
                              "done_reason":done_reason}]
                    return httpx.Response(200, content="".join(json.dumps(line) + "\n" for line in lines),
                                          headers={"Content-Type": "application/x-ndjson"})
            raise AssertionError("Unexpected SDK request")

        with (_probe.load_pinned_client(wheel) as client_type,
              httpx.Client(base_url="http://127.0.0.1:1234", trust_env=False, follow_redirects=False,
                           transport=httpx.MockTransport(reply)) as identity):
            client = client_type(host="http://127.0.0.1:1234", trust_env=False, follow_redirects=False,
                                 transport=httpx.MockTransport(reply))
            cases = _probe.exercise(client, identity, "parux-main", live=True)
            self.assertEqual(expected, seen)
            self.assertEqual(["PASS"] * 9, [case["status"] for case in cases])
            self.assertTrue(tracked.closed)
            self.assertFalse(tracked.read_past_first_chunk)

            done_reason = "error"
            cases = _probe.exercise(client, identity, "parux-main", live=True)
            self.assertEqual(["PASS"] * 6 + ["FAIL", "FAIL", "PASS"],
                             [case["status"] for case in cases])

            done_reason = "length"
            cases = _probe.exercise(client, identity, "parux-main", live=True)
            self.assertEqual(["PASS"] * 9, [case["status"] for case in cases])

            tracked = TrackedResponse(early_end=True)
            cases = _probe.exercise(client, identity, "parux-main", live=True)
            self.assertEqual("client_closes_active_stream", cases[-1]["check"])
            self.assertEqual("FAIL", cases[-1]["status"])
            self.assertTrue(tracked.closed)
            self.assertFalse(tracked.read_past_first_chunk)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--wheel", type=Path)
    wheel = parser.parse_args().wheel
    unittest.main(argv=[__file__], verbosity=2)
