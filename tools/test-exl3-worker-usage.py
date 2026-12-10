"""Test EXL3 usage at the worker boundary without importing a runtime or opening a model."""
import ast
from pathlib import Path
from types import SimpleNamespace
import unittest

WORKER = (Path(__file__).resolve().parents[1]
          / "src/PaRuX.Server/exllamav3-host/parux_exllamav3_worker.py")


class StubGenerator:
    def __init__(self, serial, events):
        self.serial = serial
        self.events = list(events)

    def enqueue(self, job):
        return self.serial

    def num_remaining_jobs(self):
        return len(self.events)

    def iterate(self):
        return [self.events.pop(0)]


class Exl3WorkerUsageTests(unittest.TestCase):
    def generate(self, events, serial=7, prompt=41):
        nodes = ast.parse(WORKER.read_text(encoding="utf-8"))
        isolated = ast.Module(body=[node for node in nodes.body if getattr(node, "name", None)
                                    in {"_ThinkingSplitter", "_generate", "_legacy_count"}], type_ignores=[])
        frames = []
        context = {
            "API_VERSION": 2, "MAX_OUTPUT_TOKENS": 32768, "THINK_OPEN": "<think>", "THINK_CLOSE": "</think>",
            "_emit": frames.append, "_sampler": lambda _: None,
            "_render_prompt": lambda *_: ("request-one", SimpleNamespace(shape=(1, prompt)), int(prompt), False),
            "Job": lambda **_: SimpleNamespace(new_tokens=2),
        }
        exec(compile(isolated, str(WORKER), "exec"), context)
        context["_generate"](StubGenerator(serial, events), None, SimpleNamespace(eos_token_id_list=[]),
                             {"max_new_tokens": 3})
        self.assertEqual(frames[-1]["type"], "done")
        self.assertEqual(frames[-1]["id"], "request-one")
        return frames

    def test_exact_terminal_counts_include_explicit_zero(self):
        for count in (0, 3):
            with self.subTest(count=count):
                frames = self.generate([{"serial": 7, "eos": False, "text": "first"},
                                        {"serial": 7, "eos": True, "text": "last", "new_tokens": count}])
                self.assertEqual([frame["content"] for frame in frames[:-1]], ["first", "last"])
                self.assertEqual(frames[-1]["completionUsage"], {"promptTokens": 41, "completionTokens": count})
                self.assertEqual(frames[-1]["generatedTokens"], count or 2)

    def test_absence_or_malformed_numeric_value_never_certifies_usage(self):
        for fields in ({}, {"new_tokens": True}, {"new_tokens": "3"}, {"new_tokens": {}},
                       {"new_tokens": float("inf")}, {"new_tokens": 3.0}, {"new_tokens": 4}, {"new_tokens": -1}):
            with self.subTest(fields=fields):
                frames = self.generate([{"serial": 7, "eos": True, "text": "kept", **fields}])
                self.assertEqual(frames[0]["content"], "kept")
                self.assertNotIn("completionUsage", frames[-1])

    def test_overflowing_legacy_generated_count_cannot_break_the_terminal_frame(self):
        for count in (2_147_483_648, "2147483648", -2_147_483_649):
            with self.subTest(count=count):
                frames = self.generate([{"serial": 7, "eos": True, "text": "kept", "new_tokens": count}])
                self.assertEqual(frames[0]["content"], "kept")
                self.assertEqual(frames[-1]["generatedTokens"], 2)
                self.assertNotIn("completionUsage", frames[-1])

    def test_terminal_requires_unambiguous_identity_and_real_eos(self):
        valid = {"serial": 7, "eos": True, "new_tokens": 3, "text": "done"}
        for events, serial in (([valid, valid], 7), ([{**valid, "eos": 1}], 7),
                               ([{**valid, "serial": 8}], 7), ([{**valid, "serial": True}], 1),
                               ([valid], None), ([valid, {**valid, "eos": False}], 7),
                               ([{**valid, "serial": 8, "eos": False}, valid], 7)):
            with self.subTest(events=events, serial=serial):
                self.assertNotIn("completionUsage", self.generate(events, serial)[-1])

    def test_prompt_shape_is_not_coerced_for_usage(self):
        end = {"serial": 7, "eos": True, "new_tokens": 3}
        for prompt in (True, "41", 0, 2_147_483_648):
            with self.subTest(prompt=prompt):
                self.assertNotIn("completionUsage", self.generate([end], prompt=prompt)[-1])


if __name__ == "__main__":
    unittest.main()
