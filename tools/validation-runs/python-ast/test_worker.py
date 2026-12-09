import io
import json
import subprocess
import sys
import unittest
from pathlib import Path

import worker


def query(source, index=1):
    return json.dumps({"protocol": 1, "id": index, "source": source}).encode("utf-8")


class PythonSyntaxEvidenceTests(unittest.TestCase):
    def test_reads_real_python_312_class_and_async_spans(self):
        source = ("from ..demo import Item as Source\n"
                  "@decorate\nclass Holder[T]:\n"
                  "    async def run(self):\n"
                  "        pass\n"
                  "def plain(): return 1\n")
        reply = worker.handle(query(source))
        self.assertEqual("ok", reply["status"])
        self.assertEqual(12, reply["pythonMinor"])
        imported, owner, member, function = reply["rows"]
        self.assertEqual(("demo", 2, "Item", "Source"),
                         (imported["module"], imported["level"], imported["name"], imported["alias"]))
        self.assertEqual(("class", "Holder", "", 3, 5),
                         tuple(owner[key] for key in ("kind", "name", "scope", "line", "endLine")))
        self.assertEqual(("async-function", "run", "Holder", 4, 5),
                         tuple(member[key] for key in ("kind", "name", "scope", "line", "endLine")))
        self.assertEqual(("function", "plain"), (function["kind"], function["name"]))

    def test_inert_text_is_not_executed_or_imported(self):
        reply = worker.handle(query("import package_that_does_not_exist\nraise AssertionError\nclass Visible: pass\n"))
        self.assertEqual("ok", reply["status"])
        self.assertEqual(["package_that_does_not_exist", "Visible"], [row["name"] for row in reply["rows"]])

    def test_syntax_error_is_typed_and_does_not_echo_input(self):
        reply = worker.handle(query("inert_bad = ("))
        self.assertEqual({"id": 1, "status": "syntax_error"}, reply)

    def test_unknown_and_duplicate_fields_or_non_utf8_are_rejected(self):
        for frame in (
            b'{"protocol":1,"id":2,"id":3,"source":"pass"}',
            b'{"protocol":1,"id":2,"source":"pass","path":"anything"}',
            b'{"protocol":1,"id":2,"source":"\xff"}',
            b'{"protocol":true,"id":2,"source":"pass"}',
        ):
            with self.subTest(frame=frame):
                self.assertEqual({"id": None, "status": "invalid_request"}, worker.handle(frame))

    def test_row_and_frame_limits_are_explicit(self):
        over_rows = "".join(f"def f{i}(): pass\n" for i in range(worker.MAX_ROWS + 1))
        self.assertEqual({"id": 1, "status": "limit"}, worker.handle(query(over_rows)))
        out = io.BytesIO()
        exit_code = worker.serve(io.BytesIO(b" " * (worker.MAX_FRAME + 1)), out)
        self.assertEqual(2, exit_code)
        self.assertEqual({"id": None, "status": "invalid_request"}, json.loads(out.getvalue()))

    def test_process_protocol_handles_syntax_error_without_dropping_the_next_item(self):
        script = Path(worker.__file__)
        result = subprocess.run([sys.executable, "-I", "-S", "-B", str(script)],
                                input=query("bad = (", 1) + b"\n" + query("def usable(): pass", 2) + b"\n",
                                check=True, stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=5)
        first, second = [json.loads(row) for row in result.stdout.splitlines()]
        self.assertEqual({"id": 1, "status": "syntax_error"}, first)
        self.assertEqual((2, "ok", "usable"), (second["id"], second["status"], second["rows"][0]["name"]))
        self.assertEqual(b"", result.stderr)


if __name__ == "__main__":
    unittest.main()
