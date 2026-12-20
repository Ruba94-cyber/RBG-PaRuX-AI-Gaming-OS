#!/usr/bin/env python3
"""Replay the exact embedded worker helper; no CUDA, training, model, or dataset access."""
import ast
import contextlib
import io
import math
from pathlib import Path
import re
from types import SimpleNamespace
import unittest

SOURCE = Path(__file__).resolve().parents[1] / "src/PaRuX.Server/TrainingLabService.cs"
WORKER = SOURCE.read_text(encoding="utf-8-sig").split('private const string TrainScriptSource = """\n', 1)[1].rsplit('\n""";', 1)[0]
TREE = ast.parse(WORKER)
OBSERVATION = "1234567890abcdef1234567890abcdef"


class TrainingAllocator(unittest.TestCase):
    def setUp(self):
        names = {"publish_worker_cuda_allocation", "observe_training_allocator"}
        helpers = ast.Module(body=[node for node in TREE.body if isinstance(node, ast.FunctionDef) and
                                   node.name in names], type_ignores=[])
        self.env = dict(re=re, math=math, cfg={"allocator_observation": OBSERVATION},
                        world_size=1, global_rank=0, multi_gpu_strategy="single")
        exec(compile(helpers, str(SOURCE), "exec"), self.env)
        self.calls = []
        self.initialized_checks = 0
        self.ready = True
        self.amount = 1572864
        self.torch = SimpleNamespace(version=SimpleNamespace(cuda="dummy"),
                                     cuda=SimpleNamespace(is_initialized=self.is_initialized,
                                                          memory_allocated=self.allocate))

    def is_initialized(self):
        self.initialized_checks += 1
        return self.ready

    def allocate(self, device):
        self.calls.append(device.index)
        return self.amount

    @staticmethod
    def model(params=(("cuda", 1),), buffers=()):
        def tensors(items):
            return [SimpleNamespace(device=SimpleNamespace(type=kind, index=index)) for kind, index in items]
        return SimpleNamespace(parameters=lambda: tensors(params), buffers=lambda: tensors(buffers))

    def observe(self, model=None):
        output = io.StringIO()
        with contextlib.redirect_stdout(output):
            self.env["publish_worker_cuda_allocation"](self.torch, model or self.model(), 19, 0.125)
        return output.getvalue()

    def test_exact_allocations_for_actual_placement_not_default_ordinal(self):
        self.assertEqual(self.observe(), f"[PaRuX CUDA allocation] {OBSERVATION} 19 1572864 0.125\n")
        self.assertEqual(self.calls, [1])

    def test_cpu_mixed_multiple_or_empty_placement_never_measured(self):
        for model in (self.model((("cpu", None),)), self.model(buffers=(("cpu", None),)),
                      self.model((("cuda", 1), ("cuda", 0))), self.model(()),
                      self.model((("cuda", None),))):
            self.assertEqual(self.observe(model), "")
        self.assertEqual(self.calls, [])
        self.assertEqual(self.initialized_checks, 0)

    def test_cold_non_cuda_ddp_map_or_invalid_worker_never_measured(self):
        for flags in (dict(world_size=2), dict(global_rank=1), dict(multi_gpu_strategy="device-map-auto"),
                      dict(multi_gpu_strategy="data-parallel"), dict(cfg={"allocator_observation": "invalid"})):
            old = self.env.copy()
            self.env.update(flags)
            self.assertEqual(self.observe(), "")
            self.env = old
        self.ready = False
        self.assertEqual(self.observe(), "")
        self.ready = True
        self.torch.version.cuda = None
        self.assertEqual(self.observe(), "")
        self.assertEqual(self.calls, [])

    def test_unavailable_or_invalid_observations_do_not_raise(self):
        for amount in (True, -1, 2**63, 1.5):
            self.amount = amount
            self.assertEqual(self.observe(), "")
        self.torch.cuda.memory_allocated = lambda _: (_ for _ in ()).throw(RuntimeError("fixture"))
        self.assertEqual(self.observe(), "")

    def test_trainer_only_loss_preserves_original_log_backward_signature_and_return(self):
        logs = {"loss": 0.125}
        observed = []
        trainer = SimpleNamespace(model=self.model(), state=SimpleNamespace(global_step=19))
        def underlying(entry, *a, **kw):
            observed.append((entry, a, kw))
            print(entry)
            return "original"
        trainer.log = underlying
        self.env["observe_training_allocator"](self.torch, trainer)
        out = io.StringIO()
        with contextlib.redirect_stdout(out):
            self.assertEqual(trainer.log(logs, 7, timing=None), "original")
            trainer.log({"learning_rate": 0.01})
        self.assertEqual(out.getvalue().splitlines(), [
            f"[PaRuX CUDA allocation] {OBSERVATION} 19 1572864 0.125",
            "{'loss': 0.125}", "{'learning_rate': 0.01}"])
        self.assertEqual(self.calls, [1])
        self.assertIs(observed[0][0], logs)
        self.assertEqual(observed[0][1:], ((7,), {"timing": None}))

    def test_every_trainer_path_is_hooked_and_embedding_print_is_adjacent(self):
        lines = WORKER.splitlines()
        targets = [i for i, line in enumerate(lines) if line.lstrip().startswith("trainer.train(")]
        self.assertGreaterEqual(len(targets), 7)
        self.assertTrue(all(lines[i - 1].lstrip() == "observe_training_allocator(torch, trainer)" for i in targets))
        self.assertIn("publish_worker_cuda_allocation(torch, model, step, step_loss)\n        print(metrics, flush=True)", WORKER)


if __name__ == "__main__":
    unittest.main()
