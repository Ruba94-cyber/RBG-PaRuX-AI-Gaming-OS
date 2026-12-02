import importlib.util
from pathlib import Path
import unittest


SCRIPT = Path(__file__).resolve().parents[2] / "tools/validation-runs/build-android-runtime-sbom.py"
SPEC = importlib.util.spec_from_file_location("build_android_runtime_sbom", SCRIPT)
SBOM = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(SBOM)


class AndroidRuntimeSbomTests(unittest.TestCase):
    def setUp(self):
        a = {"group": "fixture.example", "name": "common", "version": "2.1"}
        b = {"group": "fixture.example", "name": "leaf", "version": "1.0"}
        self.apk = {"sourceCommit": "a" * 40, "sha256": "b" * 64,
                    "package": "com.parux.android", "versionName": "4.10.0", "signature": "unsigned"}
        self.graph = {"scope": "releaseRuntimeClasspath", "sourceCommit": "a" * 40, "roots": [a],
                      "components": [{"id": a, "dependencies": [b]}, {"id": b, "dependencies": []}]}

    def test_bom_binds_artifact_digest_and_transitive_runtime_graph(self):
        report = SBOM.build(self.graph, self.apk)
        self.assertEqual(report["metadata"]["component"]["hashes"][0]["content"], self.apk["sha256"])
        self.assertEqual(len(report["components"]), 2)
        self.assertEqual(report["dependencies"][1]["dependsOn"], ["pkg:maven/fixture.example/leaf@1.0"])
        self.assertTrue(all("licenses" not in component for component in report["components"]))

    def test_cross_revision_reports_are_rejected(self):
        self.graph["sourceCommit"] = "d" * 40
        with self.assertRaisesRegex(ValueError, "same declared source"):
            SBOM.build(self.graph, self.apk)

    def test_unresolved_component_is_not_omitted(self):
        self.graph["components"].pop()
        with self.assertRaisesRegex(ValueError, "unresolved relations"):
            SBOM.build(self.graph, self.apk)

    def test_duplicate_modules_are_rejected(self):
        self.graph["components"].append(self.graph["components"][0])
        with self.assertRaisesRegex(ValueError, "duplicate module"):
            SBOM.build(self.graph, self.apk)

    def test_wrong_signature_is_not_the_unsigned_scope(self):
        self.apk["signature"] = "unknown"
        with self.assertRaisesRegex(ValueError, "exact unsigned"):
            SBOM.build(self.graph, self.apk)


if __name__ == "__main__":
    unittest.main()
