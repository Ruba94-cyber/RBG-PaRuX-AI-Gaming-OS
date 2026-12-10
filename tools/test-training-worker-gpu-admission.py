"""Test the embedded training worker with inert CUDA doubles, without importing Torch."""

import ast
import contextlib
import io
import unittest
from pathlib import Path
from types import SimpleNamespace


REPO = Path(__file__).resolve().parents[1]
SERVICE = (REPO / "src/PaRuX.Server/TrainingLabService.cs").read_text(encoding="utf-8")
WORKER = SERVICE.split('private const string TrainScriptSource = """\n', 1)[1].split('\n""";', 1)[0]
TREE = ast.parse(WORKER)
RESOLVE = next(node for node in TREE.body if isinstance(node, ast.FunctionDef) and node.name == "resolve_multi_gpu")
MODEL_KWARGS = next(node for node in TREE.body if isinstance(node, ast.FunctionDef) and
                    node.name == "apply_device_map_kwargs")
EXPLICIT_SINGLE = next(node for node in TREE.body if isinstance(node, ast.Assign) and
                       isinstance(node.targets[0], ast.Name) and node.targets[0].id == "explicit_single_gpu")
PARSE_RANKS = next(node for node in TREE.body if isinstance(node, ast.Try))


class InertCuda:
    def __init__(self, sizes=(), available=True):
        self.sizes = sizes
        self.available = available
        self.calls = []

    def is_available(self):
        return self.available

    def device_count(self):
        self.calls.append("count")
        return len(self.sizes)

    def set_device(self, index):
        self.calls.append(("set", index))

    def get_device_properties(self, index):
        self.calls.append(("properties", index))
        return SimpleNamespace(total_memory=self.sizes[index])


class TrainingWorkerGpuAdmissionTests(unittest.TestCase):
    def resolve(self, cuda, strategy, expected=None, env=None, cfg=None):
        namespace = dict(
            os=SimpleNamespace(environ={} if env is None else env),
            cfg={} if cfg is None else cfg,
            gpu_expected_count=expected,
            multi_gpu_strategy=strategy,
        )
        with contextlib.redirect_stdout(io.StringIO()):
            exec(compile(ast.Module(body=[EXPLICIT_SINGLE, PARSE_RANKS, RESOLVE], type_ignores=[]), "<worker>", "exec"), namespace)
            namespace["is_main_process"] = namespace["global_rank"] == 0
            return namespace["resolve_multi_gpu"](SimpleNamespace(cuda=cuda))

    def test_exact_fresh_split_budget_uses_visible_cuda_ordinals(self):
        cuda = InertCuda((24 * 1024**3, 8 * 1024**3))
        self.assertEqual(
            self.resolve(cuda, "device-map-auto", 2),
            ("device-map-auto", "auto", {0: "22118MiB", 1: "7372MiB"}, {}),
        )
        self.assertEqual(cuda.calls, ["count", ("properties", 0), ("properties", 1)])

    def test_split_budget_rejects_missing_or_invalid_memory(self):
        for size in (0, 1024**2, None, -1):
            with self.subTest(size=size):
                cuda = InertCuda((16 * 1024**3, size))
                with self.assertRaisesRegex(RuntimeError, r"memory budget for visible CUDA device 1"):
                    self.resolve(cuda, "device-map-auto", 2)

    def test_multi_requires_exact_count_without_setting_device_or_reading_caps(self):
        for strategy in ("device-map-auto", "data-parallel"):
            for count, available in ((0, True), (2, False), (1, True), (3, True)):
                with self.subTest(strategy=strategy, count=count, available=available):
                    cuda = InertCuda((1,) * count, available=available)
                    with self.assertRaisesRegex(RuntimeError, r"admitted 2 CUDA devices, but torch.cuda.device_count\(\)="):
                        self.resolve(cuda, strategy, 2, {"RANK": "0", "LOCAL_RANK": "0", "WORLD_SIZE": "2"})
                    self.assertEqual(cuda.calls, ["count"] if available else [])

    def test_multi_rejects_invalid_or_absent_plan_counts(self):
        for expected in (None, 0, 1, False, "2", 2.0):
            with self.subTest(expected=expected):
                cuda = InertCuda((1, 1))
                with self.assertRaisesRegex(RuntimeError, "invalid admitted CUDA device count"):
                    self.resolve(cuda, "device-map-auto", expected)
                self.assertEqual(cuda.calls, ["count"])

    def test_ddp_rejects_missing_or_malformed_rank_environment(self):
        for field in ("RANK", "LOCAL_RANK", "WORLD_SIZE"):
            for bad in (None, "invalid"):
                with self.subTest(field=field, bad=bad):
                    cuda = InertCuda((1, 1))
                    environment = {"RANK": "0", "LOCAL_RANK": "0", "WORLD_SIZE": "2"}
                    if bad is None:
                        del environment[field]
                    else:
                        environment[field] = bad
                    with self.assertRaisesRegex(RuntimeError, "Invalid or missing torchrun"):
                        self.resolve(cuda, "data-parallel", 2, environment)
                    self.assertEqual(cuda.calls, [])

    def test_ddp_rejects_mismatched_world_or_invalid_rank_before_binding(self):
        for world, rank, local in ((1, 0, 0), (3, 0, 0), (2, -1, -1), (2, 2, 2), (2, 0, 1), (2, 1, 0)):
            with self.subTest(world=world, rank=rank, local=local):
                cuda = InertCuda((1, 1))
                with self.assertRaisesRegex(RuntimeError, "expected a single-node world of 2"):
                    self.resolve(cuda, "data-parallel", 2, {
                        "RANK": str(rank), "LOCAL_RANK": str(local), "WORLD_SIZE": str(world),
                    })
                self.assertEqual(cuda.calls, ["count"])

    def test_ddp_binds_each_valid_rank(self):
        for rank in (0, 1):
            with self.subTest(rank=rank):
                cuda = InertCuda((1, 1))
                self.assertEqual(
                    self.resolve(cuda, "data-parallel", 2, {
                        "RANK": str(rank), "LOCAL_RANK": str(rank), "WORLD_SIZE": "2",
                    }),
                    ("data-parallel", {"": rank}, None, {"ddp_find_unused_parameters": False}),
                )
                self.assertEqual(cuda.calls, ["count", ("set", rank)])

    def test_single_does_not_require_gpu_or_plan_count(self):
        cuda = InertCuda(available=False)
        self.assertEqual(self.resolve(cuda, "single"), ("single", None, None, {}))
        self.assertEqual(cuda.calls, [])

    def test_explicit_single_requires_exactly_one_visible_device(self):
        for count, available in ((0, True), (1, False), (2, True)):
            with self.subTest(count=count, available=available):
                cuda = InertCuda((1,) * count, available=available)
                with self.assertRaisesRegex(RuntimeError, r"explicit GPU selection needs exactly one visible CUDA device"):
                    self.resolve(cuda, "single", cfg={"gpu_device_ids": [0]})
                self.assertEqual(cuda.calls, ["count"] if available else [])
        cuda = InertCuda((1,))
        self.assertEqual(self.resolve(cuda, "single", cfg={"gpu_device_ids": [3]}), ("single", None, None, {}))
        self.assertEqual(cuda.calls, ["count"])

    def test_single_with_legacy_missing_or_empty_selectors_may_use_cpu(self):
        for config in ({}, {"gpu_device_ids": None}, {"gpu_device_ids": []}):
            with self.subTest(config=config):
                cuda = InertCuda(available=False)
                self.assertEqual(self.resolve(cuda, "single", cfg=config), ("single", None, None, {}))
                self.assertEqual(cuda.calls, [])

    def model_placement(self, loader, kwargs, device_map, max_memory):
        namespace = {}
        exec(compile(ast.Module(body=[MODEL_KWARGS], type_ignores=[]), "<worker>", "exec"), namespace)
        return namespace["apply_device_map_kwargs"](loader, kwargs, device_map, max_memory)

    def test_model_placement_passes_required_keywords(self):
        def exact(device_map=None, *, max_memory=None):
            raise AssertionError("Preflight must not load a model")

        def forward(**kwargs):
            raise AssertionError("Preflight must not load a model")

        caps = {0: "7372MiB", 1: "22118MiB"}
        for loader in (exact, forward):
            with self.subTest(loader=loader.__name__):
                self.assertEqual(self.model_placement(loader, {}, "auto", caps),
                                 {"device_map": "auto", "max_memory": caps})

    def test_model_placement_fails_before_mutating_kwargs_if_keyword_unsupported(self):
        def only_device_map(device_map=None):
            raise AssertionError("Preflight must not load a model")

        def positional_only(device_map=None, /, **kwargs):
            raise AssertionError("Preflight must not load a model")

        def no_placement():
            raise AssertionError("Preflight must not load a model")

        for loader, missing in ((only_device_map, "max_memory"), (positional_only, "device_map"),
                                (no_placement, "device_map")):
            with self.subTest(loader=loader.__name__):
                kwargs = {"existing": True}
                with self.assertRaisesRegex(RuntimeError, f"required '{missing}'"):
                    self.model_placement(loader, kwargs, "auto", {0: "7372MiB"})
                self.assertEqual(kwargs, {"existing": True})
        self.assertEqual(self.model_placement(only_device_map, {}, {"": 0}, None),
                         {"device_map": {"": 0}})

    def test_model_placement_refuses_uninspectable_loader_only_for_multi(self):
        loader = object()
        kwargs = {"existing": True}
        self.assertIs(self.model_placement(loader, kwargs, None, None), kwargs)
        with self.assertRaisesRegex(RuntimeError, "Cannot verify the model loader"):
            self.model_placement(loader, kwargs, "auto", {0: "7372MiB"})

    def test_intended_branches_probe_before_importing_training_dependencies(self):
        tts_branch = next(node for node in TREE.body if isinstance(node, ast.If) and
                          ast.unparse(node.test) == "method == 'tts-sft'")
        for branch in (tts_branch.body, tts_branch.orelse[0].orelse):
            self.assertEqual(ast.unparse(branch[0]), "import torch")
            self.assertEqual(ast.unparse(branch[1].value), "resolve_multi_gpu(torch)")
        embedding = tts_branch.orelse[0].body
        self.assertEqual(ast.unparse(embedding[0]), "import torch")
        gate = embedding[1]
        self.assertEqual(ast.unparse(gate.test), "explicit_single_gpu")
        calls = []
        compiled = compile(ast.Module(body=[EXPLICIT_SINGLE, gate], type_ignores=[]), "<worker>", "exec")
        for config in ({}, {"gpu_device_ids": []}, {"gpu_device_ids": [0]}):
            exec(compiled, {"cfg": config, "multi_gpu_strategy": "single", "torch": "stub",
                            "resolve_multi_gpu": calls.append})
        self.assertEqual(calls, ["stub"])
        self.assertIn("gpu_expected_count = gpuPlan.DeviceCount,", SERVICE)
        self.assertIn("gpu_device_ids = gpuPlan.ExplicitDeviceIds,", SERVICE)


if __name__ == "__main__":
    unittest.main()
