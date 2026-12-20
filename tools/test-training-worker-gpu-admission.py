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
REFUSAL = next((node for node in TREE.body if isinstance(node, ast.FunctionDef)
                and node.name == "refuse_gpu_batch"), None)
RECONCILE = next((node for node in TREE.body if isinstance(node, ast.FunctionDef)
                  and node.name == "reconcile_visible_cuda_batch"), None)
MODEL_KWARGS = next(node for node in TREE.body if isinstance(node, ast.FunctionDef) and
                    node.name == "apply_device_map_kwargs")
EXPLICIT_SINGLE = next(node for node in TREE.body if isinstance(node, ast.Assign) and
                       isinstance(node.targets[0], ast.Name) and node.targets[0].id == "explicit_single_gpu")
PARSE_RANKS = next(node for node in TREE.body if isinstance(node, ast.Try))


GIB = 1024**3
MIB = 1024**2


def worker_config(batch=4, accumulation=1, **values):
    # Exact C# thresholds at 1,024 tokens: 4 * (640 MiB + n * 128 MiB).
    return dict(batch_size=batch, gradient_accumulation_steps=accumulation,
                cuda_batch_budget=dict(version=1, one_bytes=3072 * MIB,
                                       two_bytes=3584 * MIB, four_bytes=4608 * MIB), **values)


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
        size = self.sizes[index]
        if isinstance(size, Exception):
            raise size
        return SimpleNamespace(total_memory=size)


class TrainingWorkerGpuAdmissionTests(unittest.TestCase):
    def resolve(self, cuda, strategy, expected=None, env=None, cfg=None):
        namespace = dict(
            os=SimpleNamespace(environ={} if env is None else env),
            sys=SimpleNamespace(stderr=io.StringIO()),
            cfg=worker_config() if cfg is None else cfg,
            gpu_expected_count=expected,
            multi_gpu_strategy=strategy,
        )
        with contextlib.redirect_stdout(io.StringIO()):
            definitions = [EXPLICIT_SINGLE, PARSE_RANKS]
            if REFUSAL is not None:
                definitions.append(REFUSAL)
            if RECONCILE is not None:
                definitions.append(RECONCILE)
            definitions.append(RESOLVE)
            exec(compile(ast.Module(body=definitions, type_ignores=[]), "<worker>", "exec"), namespace)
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
                cuda = InertCuda((8 * GIB, 16 * GIB))
                self.assertEqual(
                    self.resolve(cuda, "data-parallel", 2, {
                        "RANK": str(rank), "LOCAL_RANK": str(rank), "WORLD_SIZE": "2",
                    }),
                    ("data-parallel", {"": rank}, None, {"ddp_find_unused_parameters": False}),
                )
                self.assertEqual(cuda.calls, ["count", ("properties", 0), ("properties", 1), ("set", rank)])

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
        cuda = InertCuda((8 * GIB,))
        self.assertEqual(self.resolve(cuda, "single", cfg=worker_config(gpu_device_ids=[3])), ("single", None, None, {}))
        self.assertEqual(cuda.calls, ["count", ("properties", 0)])

    def test_single_with_legacy_missing_or_empty_selectors_may_use_cpu(self):
        for config in ({}, {"gpu_device_ids": None}, {"gpu_device_ids": []}):
            with self.subTest(config=config):
                cuda = InertCuda(available=False)
                self.assertEqual(self.resolve(cuda, "single", cfg=config), ("single", None, None, {}))
                self.assertEqual(cuda.calls, [])

    def test_explicit_worker_bounds_batch_and_preserves_samples_per_step(self):
        for size, planned, expected in ((4 * GIB, 4, 2), (3 * GIB, 4, 1), (4608 * MIB, 4, 4),
                                        (24 * GIB, 1, 1)):
            with self.subTest(size=size, planned=planned):
                cuda = InertCuda((size,))
                cfg = worker_config(planned, 4 // planned, gpu_device_ids=[7])
                self.assertEqual(self.resolve(cuda, "single", cfg=cfg), ("single", None, None, {}))
                self.assertEqual(cuda.calls, ["count", ("properties", 0)])  # Only visible ordinal 0, not physical id 7.
                self.assertEqual(cfg["batch_size"], expected)
                self.assertEqual(cfg["batch_size"] * cfg["gradient_accumulation_steps"], 4)

    def test_ddp_rejects_batch_above_minimum_on_each_rank_without_mutation(self):
        for sizes in ((4 * GIB, 24 * GIB), (24 * GIB, 4 * GIB)):
            for rank in (0, 1):
                with self.subTest(sizes=sizes, rank=rank):
                    cuda = InertCuda(sizes)
                    cfg = worker_config()
                    with self.assertRaisesRegex(RuntimeError, "cannot retain the admitted common data-parallel batch"):
                        self.resolve(cuda, "data-parallel", 2, {
                            "RANK": str(rank), "LOCAL_RANK": str(rank), "WORLD_SIZE": "2",
                        }, cfg=cfg)
                    self.assertEqual((cfg["batch_size"], cfg["gradient_accumulation_steps"]), (4, 1))
                    self.assertEqual(cuda.calls, ["count", ("properties", 0), ("properties", 1)])

    def test_disagreeing_ddp_rank_does_not_rewrite_the_shared_optimizer_shape(self):
        shape = (4, 1)
        for rank, sizes in ((0, (16 * GIB, 16 * GIB)), (1, (4 * GIB, 16 * GIB))):
            with self.subTest(rank=rank):
                cfg = worker_config(*shape)
                cuda = InertCuda(sizes)
                env = {"RANK": str(rank), "LOCAL_RANK": str(rank), "WORLD_SIZE": "2"}
                if rank == 0:
                    self.resolve(cuda, "data-parallel", 2, env, cfg=cfg)
                    self.assertEqual(cuda.calls[-1], ("set", rank))
                else:
                    with self.assertRaisesRegex(RuntimeError, "admitted common data-parallel batch"):
                        self.resolve(cuda, "data-parallel", 2, env, cfg=cfg)
                    self.assertNotIn(("set", rank), cuda.calls)
                self.assertEqual((cfg["batch_size"], cfg["gradient_accumulation_steps"]), shape)

    def test_exact_split_reuses_one_snapshot_for_batch_and_placement(self):
        cuda = InertCuda((24 * GIB, 4 * GIB))
        cfg = worker_config()
        result = self.resolve(cuda, "device-map-auto", 2, cfg=cfg)
        self.assertEqual(result[2], {0: "22118MiB", 1: "3686MiB"})
        self.assertEqual(cfg["batch_size"], 2)
        self.assertEqual(cuda.calls, ["count", ("properties", 0), ("properties", 1)])

    def test_invalid_or_inadequate_capacity_never_mints_a_new_shape(self):
        for size, reason in ((None, "Invalid memory budget"), (True, "Invalid memory budget"),
                             (2**80, "Invalid memory budget"), (3 * GIB - 1, "below the one-sample batch"),
                             (OSError("private driver exception fixture"), "Memory properties unavailable")):
            with self.subTest(size=size):
                cfg = worker_config()
                cuda = InertCuda((24 * GIB, size))
                with self.assertRaisesRegex(RuntimeError, reason):
                    self.resolve(cuda, "data-parallel", 2, {"RANK": "0", "LOCAL_RANK": "0", "WORLD_SIZE": "2"}, cfg=cfg)
                self.assertEqual(cuda.calls, ["count", ("properties", 0), ("properties", 1)])
                self.assertEqual((cfg["batch_size"], cfg["gradient_accumulation_steps"]), (4, 1))

    def test_legacy_or_malformed_cuda_policy_does_not_get_a_guessed_cap(self):
        for policy in (None, {}, {"version": 2, "one_bytes": 1, "two_bytes": 2, "four_bytes": 4},
                       {"version": 1, "one_bytes": True, "two_bytes": 2, "four_bytes": 4},
                       {"version": 1, "one_bytes": 300, "two_bytes": 200, "four_bytes": 400}):
            with self.subTest(policy=policy):
                cfg = worker_config(gpu_device_ids=[0])
                cfg["cuda_batch_budget"] = policy
                with self.assertRaisesRegex(RuntimeError, "Worker batch policy"):
                    self.resolve(InertCuda((16 * GIB,)), "single", cfg=cfg)
                self.assertEqual(cfg["batch_size"], 4)

    def test_kto_does_not_replace_the_required_physical_batch_with_accumulation(self):
        cfg = worker_config(4, 4, gpu_device_ids=[0], method="kto")
        with self.assertRaisesRegex(RuntimeError, "KTO requires four physical samples"):
            self.resolve(InertCuda((4 * GIB,)), "single", cfg=cfg)
        self.assertEqual((cfg["batch_size"], cfg["gradient_accumulation_steps"]), (4, 4))
        self.resolve(InertCuda((8 * GIB,)), "single", cfg=cfg)
        self.assertEqual((cfg["batch_size"], cfg["gradient_accumulation_steps"]), (4, 4))

    def test_recovery_refuses_a_new_shape_but_does_not_change_compatible_resume(self):
        cfg = worker_config(gpu_device_ids=[0], resume_checkpoint="synthetic-checkpoint")
        with self.assertRaisesRegex(RuntimeError, "checkpoint needs its previous batch shape"):
            self.resolve(InertCuda((4 * GIB,)), "single", cfg=cfg)
        self.assertEqual(cfg["batch_size"], 4)
        self.resolve(InertCuda((8 * GIB,)), "single", cfg=cfg)
        self.assertEqual(cfg["batch_size"], 4)

    def test_real_worker_branches_refuse_before_model_or_data_dependencies(self):
        branch = next(node for node in TREE.body if isinstance(node, ast.If)
                      and ast.unparse(node.test) == "method == 'tts-sft'")
        definitions = [EXPLICIT_SINGLE, PARSE_RANKS]
        if REFUSAL is not None:
            definitions.append(REFUSAL)
        if RECONCILE is not None:
            definitions.append(RECONCILE)
        definitions.extend((RESOLVE, branch))
        cases = (("tts-sft", "single"), ("embedding-ft", "single"), ("sft", "single"), ("sft", "data-parallel"))
        for method, strategy in cases:
            with self.subTest(method=method, strategy=strategy):
                ddp = strategy == "data-parallel"
                cuda = InertCuda((16 * GIB, 4 * GIB) if ddp else (3 * GIB - 1,))
                imports = []

                def fake_import(name, globals=None, locals=None, fromlist=(), level=0):
                    imports.append(name)
                    if name != "torch":
                        raise AssertionError(f"Data or model dependency was imported before the GPU batch gate: {name}")
                    return SimpleNamespace(cuda=cuda)

                errors = io.StringIO()
                namespace = dict(__builtins__=dict(vars(__import__("builtins")), __import__=fake_import),
                                 sys=SimpleNamespace(stderr=errors),
                                 method=method, cfg=worker_config(gpu_device_ids=[0, 1] if ddp else [0]),
                                 multi_gpu_strategy=strategy, gpu_expected_count=2 if ddp else 1,
                                 os=SimpleNamespace(environ={"RANK": "1", "LOCAL_RANK": "1", "WORLD_SIZE": "2"} if ddp else {}),
                                 is_main_process=not ddp)
                with contextlib.redirect_stdout(io.StringIO()):
                    with self.assertRaisesRegex(RuntimeError, "common data-parallel batch" if ddp else "below the one-sample batch"):
                        exec(compile(ast.Module(body=definitions, type_ignores=[]), "<worker>", "exec"), namespace)
                self.assertEqual(imports, ["torch"])
                self.assertNotIn(("set", 1), cuda.calls)
                code = "ddp_common_shape_unavailable" if ddp else "below_minimum"
                self.assertEqual(errors.getvalue(), f"[PaRuX GPU batch refusal] {code}\n")

    def test_single_auto_does_not_adapt_using_gpu_inventory(self):
        cfg = worker_config(4)
        cuda = InertCuda((4 * GIB,))
        self.assertEqual(self.resolve(cuda, "single", cfg=cfg), ("single", None, None, {}))
        self.assertEqual(cuda.calls, ["count"])
        self.assertEqual(cfg["batch_size"], 4)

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
        self.assertIn("cuda_batch_budget = workerBatchBudget,", SERVICE)
        self.assertIn("TrainingBatchShapePolicy.VisibleVramBatchThresholds(request.MaxSequenceLength)", SERVICE)


if __name__ == "__main__":
    unittest.main()
