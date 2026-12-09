"""Exercise the actual bounded 3D worker grid without loading a model or starting a runtime."""
import argparse
import json
from pathlib import Path
from statistics import median
from time import perf_counter_ns
import unittest

import numpy as np


SOURCE = Path(__file__).resolve().parents[1] / "src/PaRuX.Server/ThreedService.cs"
BODY = SOURCE.read_text(encoding="utf-8").split("# PARUX_RELIEF_GRID_BEGIN\n", 1)[1]
GRID = compile(BODY.split("# PARUX_RELIEF_GRID_END", 1)[0], str(SOURCE), "exec")


def worker_grid(depth, width=None, height=None):
    rows, columns = depth.shape
    scope = {"depth": depth, "w": width or columns, "h": height or rows, "np": np}
    exec(GRID, scope)
    return tuple(scope[name] for name in ("vertices", "uvs", "faces"))


def reference_grid(depth):
    """Previous scalar algorithm, used only as a geometry and timing reference."""
    h, w = depth.shape
    depth_range = depth.max() - depth.min()
    depth = (depth - depth.min()) / depth_range if depth_range > 1e-6 else np.zeros_like(depth)
    step = max(1, w // 400)
    xs = np.arange(0, w, step)
    ys = np.arange(0, h, step)
    gw, gh = len(xs), len(ys)
    scale_dim = max(w, h)
    relief_strength = 0.35
    vertices = np.zeros((gh * gw, 3), dtype=np.float32)
    uvs = np.zeros((gh * gw, 2), dtype=np.float32)
    for j, y in enumerate(ys):
        for i, x in enumerate(xs):
            idx = j * gw + i
            z = float(depth[min(int(y), h - 1), min(int(x), w - 1)]) * relief_strength
            vertices[idx] = [(x - w / 2) / scale_dim, -(y - h / 2) / scale_dim, z]
            uvs[idx] = [x / w, 1 - y / h]
    faces = []
    for j in range(gh - 1):
        for i in range(gw - 1):
            a = j * gw + i
            b = a + 1
            c = (j + 1) * gw + i
            d = c + 1
            faces.append([a, b, c])
            faces.append([b, d, c])
    return vertices, uvs, np.array(faces, dtype=np.int64)


def synthetic_depth(shape):
    return np.random.default_rng(42).random(shape, dtype=np.float32)


def compare_bytes(before, after):
    for old_array, new_array in zip(before, after, strict=True):
        if (old_array.dtype != new_array.dtype or old_array.shape != new_array.shape
                or old_array.tobytes() != new_array.tobytes()):
            raise AssertionError("Relief grid must preserve scalar output byte-for-byte.")


class GridTest(unittest.TestCase):
    def test_exact_parity_across_square_landscape_and_portrait(self):
        for shape in ((2, 2), (384, 512), (512, 373), (4, 17), (17, 4), (13, 13)):
            with self.subTest(shape=shape):
                depth = synthetic_depth(shape)
                compare_bytes(reference_grid(depth), worker_grid(depth))

    def test_flat_depth_and_reversed_strides_preserve_bounds_winding_and_uvs(self):
        depth = synthetic_depth((47, 93))[::-1, ::-1]
        compare_bytes(reference_grid(depth), worker_grid(depth))
        flat = np.zeros((11, 12), dtype=np.float32)
        vertices, uv, faces = worker_grid(flat)
        compare_bytes(reference_grid(flat), (vertices, uv, faces))
        self.assertTrue(np.all(vertices[:, 2] == 0))
        self.assertEqual(faces[:2].tolist(), [[0, 1, 12], [1, 13, 12]])

    def test_depth_relief_is_an_open_surface_not_a_closed_printable_solid(self):
        height, width = 8, 6
        _, _, faces = worker_grid(synthetic_depth((height, width)))
        edges = np.sort(np.concatenate((faces[:, [0, 1]], faces[:, [1, 2]], faces[:, [0, 2]])), axis=1)
        _, adjacency = np.unique(edges, axis=0, return_counts=True)
        self.assertEqual(int(np.count_nonzero(adjacency == 1)), 2 * (width + height) - 4)
        self.assertTrue(np.all(adjacency <= 2))

    def test_wrong_depth_shape_and_invalid_values_are_refused(self):
        with self.assertRaisesRegex(ValueError, "does not match"):
            worker_grid(synthetic_depth((3, 5)), width=6)
        for invalid in (np.nan, np.inf, -np.inf):
            with self.subTest(invalid=invalid):
                depth = synthetic_depth((3, 5))
                depth[0, 0] = invalid
                with self.assertRaisesRegex(ValueError, "does not match"):
                    worker_grid(depth)


def benchmark():
    result = []
    for shape in ((384, 512), (512, 373)):
        depth = synthetic_depth(shape)
        compare_bytes(reference_grid(depth), worker_grid(depth))
        samples = {reference_grid: [], worker_grid: []}
        for index in range(9):
            order = (reference_grid, worker_grid) if index % 2 == 0 else (worker_grid, reference_grid)
            for func in order:
                start = perf_counter_ns()
                data = func(depth)
                samples[func].append((perf_counter_ns() - start) / 1e6)
                del data
        def summary(values):
            return dict(minimum=round(min(values), 3), median=round(median(values), 3),
                        maximum=round(max(values), 3))
        result.append(dict(raster_height_width=shape, paired_rounds=9,
                           scalar_ms=summary(samples[reference_grid]),
                           vectorized_ms=summary(samples[worker_grid])))
    print(json.dumps(dict(scope="CPU grid only; synthetic depth; no inference, export or Windows",
                          numpy=np.__version__, parity="exact-bytes", measurements=result)))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--benchmark", action="store_true")
    args = parser.parse_args()
    tests = unittest.main(argv=[__file__], exit=False)
    if not tests.result.wasSuccessful():
        raise SystemExit(1)
    if args.benchmark:
        benchmark()
