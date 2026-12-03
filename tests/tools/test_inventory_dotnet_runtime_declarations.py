import hashlib
import importlib.util
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

SCRIPT = Path(__file__).resolve().parents[2] / "tools/validation-runs/inventory-dotnet-runtime-declarations.py"
SPEC = importlib.util.spec_from_file_location("dotnet_runtime_inventory", SCRIPT)
TOOL = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(TOOL)
SOURCE = "a" * 40
GENERIC = ".NETCoreApp,Version=v10.0"
SELECTED = GENERIC + "/linux-x64"


class DotnetRuntimeDeclarationsTests(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory(prefix="parux-local-runtime-inventory-")
        self.addCleanup(folder.cleanup)
        self.directory = Path(folder.name)
        self.deps = self.directory / TOOL.DEPS
        self.dll = self.directory / TOOL.DLL
        self.dll.write_bytes(b"Inert test bytes, not a managed executable.")
        self.base = {
            "runtimeTarget": {"name": SELECTED, "signature": ""},
            "targets": {
                GENERIC: {"UnselectedPrivateLibrary/1.0": {}},
                SELECTED: {
                    "PaRuX.Server/4.10.0": {"runtime": {"PaRuX.Server.dll": {}}},
                    "Fixture.InternalProject/1.0": {"runtime": {"Fixture.Private.dll": {}}},
                    "Example.Tools/2.1.3": {"runtime": {"fixture/private/location.dll": {}}},
                    "example.tools/2.1.3": {
                        "runtime": {"lib/net10.0/ordinary.dll": {}},
                        "runtimeTargets": {"more/ordinary.dll": {"rid": "linux-x64", "assetType": "runtime"}},
                    },
                    "Dependency.Only/2.0.0": {"dependencies": {"Example.Tools": "2.1.3"}},
                },
            },
            "libraries": {
                "UnselectedPrivateLibrary/1.0": {"type": "package"},
                "PaRuX.Server/4.10.0": {"type": "project"},
                "Fixture.InternalProject/1.0": {"type": "project", "path": "private/build/location"},
                "Example.Tools/2.1.3": {"type": "package", "path": "local/feed/cache"},
                "example.tools/2.1.3": {"type": "package"},
                "Dependency.Only/2.0.0": {"type": "package"},
            },
        }

    @staticmethod
    def digest(path):
        return hashlib.sha256(path.read_bytes()).hexdigest()

    def write(self):
        self.deps.write_text(json.dumps(self.base), encoding="utf-8")

    def run_tool(self, *, target=SELECTED, deps_digest=None, host_digest=None):
        completed = subprocess.run(
            [sys.executable, "-B", str(SCRIPT), "--output-directory", str(self.directory),
             "--source-commit", SOURCE, "--runtime-target", target,
             "--deps-sha256", deps_digest if deps_digest is not None else self.digest(self.deps),
             "--host-sha256", host_digest if host_digest is not None else self.digest(self.dll)],
            capture_output=True, text=True, timeout=10,
        )
        self.assertEqual("", completed.stderr)
        return completed.returncode, json.loads(completed.stdout), completed.stdout

    def receipt(self):
        return TOOL.inventory(self.directory, SOURCE, SELECTED, self.digest(self.deps), self.digest(self.dll))

    def test_exact_rid_target_deduplication_only_declares_selected_normalized_nuget_ids(self):
        self.write()
        code, report, rendered = self.run_tool()
        self.assertEqual(0, code)
        self.assertEqual("INVENTORIED", report["status"])
        self.assertEqual(SELECTED, report["runtimeTarget"])
        self.assertEqual(SOURCE, report["declaredSourceCommit"])
        self.assertEqual(self.digest(self.dll), report["hostDll"]["sha256"])
        self.assertEqual(self.digest(self.deps), report["dependencyManifest"]["sha256"])
        self.assertEqual(2, report["nugetDeclarationCount"])
        self.assertEqual([
            {"packageId": "dependency.only", "version": "2.0.0", "declaredAssets": []},
            {"packageId": "example.tools", "version": "2.1.3", "declaredAssets": ["rid:runtime", "runtime"]},
        ], report["nugetDeclarations"])
        for private in ("InternalProject", "UnselectedPrivateLibrary", "private/location", "local/feed/cache", str(self.directory)):
            self.assertNotIn(private, rendered)
        self.assertEqual("NOT RUN", report["nativeAcceptance"])
        self.assertEqual("NOT VERIFIED", report["packagePayloadRetention"])
        self.assertEqual("NOT VERIFIED", report["producerAndSourceProvenance"])
        self.assertEqual(rendered, self.run_tool()[2])
        self.assertEqual({self.deps, self.dll}, set(self.directory.iterdir()))

    def test_ambiguous_package_versions_wrong_kind_and_invalid_coordinates_refuse_without_path_disclosure(self):
        for key, kind in (("example.tools/99.0.0", "package"), ("EXAMPLE.TOOLS/2.1.3", "project"),
                          ("other/private/1.0", "package")):
            with self.subTest(key=key, kind=kind):
                self.base["targets"][SELECTED][key] = {}
                self.base["libraries"][key] = {"type": kind}
                self.write()
                code, report, rendered = self.run_tool()
                self.assertEqual(2, code)
                self.assertEqual("BLOCKED", report["status"])
                self.assertNotIn("nugetDeclarations", report)
                self.assertNotIn(key, rendered)
                self.base["targets"][SELECTED].pop(key)
                self.base["libraries"].pop(key)

    def test_target_and_both_artifact_digests_are_required(self):
        self.write()
        for args in ({"target": GENERIC}, {"deps_digest": "0" * 64}, {"host_digest": "0" * 64}):
            with self.subTest(args=args):
                code, report, _ = self.run_tool(**args)
                self.assertEqual(2, code)
                self.assertEqual("BLOCKED", report["status"])

        del self.base["targets"][SELECTED]["PaRuX.Server/4.10.0"]["runtime"]["PaRuX.Server.dll"]
        self.write()
        self.assertEqual(2, self.run_tool()[0])

    def test_distinct_declarations_are_bounded_and_duplicate_json_properties_are_refused(self):
        self.write()
        for name, cap in (("DEPS_CAP", 64), ("DLL_CAP", 2), ("MAX_TARGETS", 1), ("MAX_LIBRARIES", 3),
                          ("MAX_ASSET_DECLARATIONS", 1)):
            with self.subTest(name=name), patch.object(TOOL, name, cap):
                with self.assertRaises(TOOL.InvalidEvidence):
                    self.receipt()

        self.deps.write_text('{"runtimeTarget":{},"runtimeTarget":{}}', encoding="utf-8")
        code, report, _ = self.run_tool()
        self.assertEqual(2, code)
        self.assertIn("duplicate JSON property", report["reason"])

    def test_ordinary_wrong_shapes_are_controlled_and_nothing_is_retained(self):
        self.base["targets"][SELECTED]["Example.Tools/2.1.3"]["runtime"] = ["ordinary.dll"]
        self.write()
        code, report, _ = self.run_tool()
        self.assertEqual(2, code)
        self.assertIn("asset declarations must be objects", report["reason"])
        self.assertEqual({self.deps, self.dll}, set(self.directory.iterdir()))


if __name__ == "__main__":
    unittest.main()
