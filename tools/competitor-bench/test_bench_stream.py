"""Loopback HTTP framing tests for the standalone engine benchmark."""

import threading
import unittest
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

import bench

VISIBLE = b'data: {"choices":[{"delta":{"content":"sample"}}]}\n\n'
TIMING = b'data: {"choices":[],"usage":{"completion_tokens":2}}\n\n'
DONE = b"data: [DONE]\n"


class EngineStreamTests(unittest.TestCase):
    def probe(self, pieces, *, extra_declared=0, chunked=False, finish_transport=True):
        payload = b"".join(pieces)

        class Fixture(BaseHTTPRequestHandler):
            protocol_version = "HTTP/1.1"

            def log_message(self, *_):
                pass

            def do_POST(self):
                self.rfile.read(int(self.headers["Content-Length"]))
                self.send_response(200)
                self.send_header("Content-Type", "text/event-stream")
                self.send_header("Connection", "close")
                if chunked:
                    self.send_header("Transfer-Encoding", "chunked")
                else:
                    self.send_header("Content-Length", str(len(payload) + extra_declared))
                self.end_headers()
                try:
                    if chunked:
                        for piece in pieces:
                            self.wfile.write(f"{len(piece):x}\r\n".encode() + piece + b"\r\n")
                        if finish_transport:
                            self.wfile.write(b"0\r\n\r\n")
                    else:
                        self.wfile.write(payload)
                except (BrokenPipeError, ConnectionResetError):
                    pass
                self.close_connection = True

        with ThreadingHTTPServer(("127.0.0.1", 0), Fixture) as server:
            worker = threading.Thread(target=server.serve_forever, kwargs={"poll_interval": 0.01})
            worker.start()
            try:
                return bench.one(f"http://127.0.0.1:{server.server_port}/v1/chat/completions",
                                 "", "fixture", "A synthetic request.", 8, {})
            finally:
                server.shutdown()
                worker.join()

    def test_decodes_http_chunk_boundaries_independently_of_event_lines(self):
        payload = VISIBLE + TIMING + DONE
        split = [payload[index:index + 5] for index in range(0, len(payload), 5)]
        result = self.probe(split, chunked=True)
        self.assertNotIn("error", result)
        self.assertEqual("sample", result["head"])
        self.assertEqual(2, result["completion_tokens"])
        self.assertEqual(1, result["stream_chunks"])

    def test_valid_marker_does_not_hide_truncated_chunked_transport(self):
        result = self.probe([VISIBLE, TIMING, DONE], chunked=True, finish_transport=False)
        self.assertEqual({"error": "stream_transport_failed"}, result)

    def test_valid_marker_does_not_hide_truncated_content_length(self):
        self.assertEqual({"error": "stream_incomplete"}, self.probe([VISIBLE, TIMING, DONE], extra_declared=5))

    def test_full_fixed_length_without_sse_marker_is_not_a_success(self):
        self.assertEqual({"error": "stream_incomplete"}, self.probe([VISIBLE, TIMING]))

    def test_unterminated_marker_is_not_a_success(self):
        self.assertEqual({"error": "stream_incomplete"}, self.probe([VISIBLE, TIMING, DONE[:-1]]))

    def test_malformed_event_is_not_a_success(self):
        self.assertEqual({"error": "stream_malformed"}, self.probe([VISIBLE, b"data: {\n\n", DONE]))

    def test_no_generation_is_excluded_from_comparison(self):
        self.assertEqual({"error": "stream_no_output"}, self.probe([TIMING, DONE]))

    def test_provider_error_is_not_a_completed_sample(self):
        event = b'data: {"error":{"message":"synthetic private detail"}}\n\n'
        self.assertEqual({"error": "stream_provider_error"}, self.probe([VISIBLE, event, DONE]))

    def test_trailing_event_is_not_a_success(self):
        self.assertEqual({"error": "trailing_stream_data"}, self.probe([VISIBLE, DONE, TIMING]))

    def test_bounded_line_rejects_oversize_before_parsing(self):
        line = b"data: " + b"a" * (512 * 1024) + b"\n"
        self.assertEqual({"error": "stream_limit"}, self.probe([line, DONE]))


if __name__ == "__main__":
    unittest.main()
