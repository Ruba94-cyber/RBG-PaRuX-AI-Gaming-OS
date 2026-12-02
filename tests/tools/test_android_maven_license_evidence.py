import importlib.util
from pathlib import Path
import tempfile
import unittest


SCRIPT = Path(__file__).resolve().parents[2] / "tools/validation-runs/android-maven-license-evidence.py"
SPEC = importlib.util.spec_from_file_location("android_maven_license_evidence", SCRIPT)
EVIDENCE = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(EVIDENCE)


class MavenLicenseEvidenceTests(unittest.TestCase):
    fixture = {"group": "example.fixture", "name": "sample", "version": "2.3",
               "bom-ref": "pkg:maven/example.fixture/sample@2.3"}

    def pom(self, folder, content):
        path = folder / "example.fixture" / "sample" / "2.3" / str(len(list(folder.rglob("*.pom")))) / "sample-2.3.pom"
        path.parent.mkdir(parents=True)
        path.write_text(content, encoding="utf-8")

    def test_known_declaration_is_recorded_verbatim_without_spdx_inference(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            self.pom(root, '<project xmlns="http://maven.apache.org/POM/4.0.0"><licenses><license>'
                           '<name>  Apache\n License </name><url>https://example.org/license</url>'
                           '</license></licenses></project>')
            result = EVIDENCE.inspect_module(root, self.fixture)
            self.assertEqual(result["status"], "declared-direct")
            self.assertEqual(result["licenses"], [{"name": "Apache License", "url": "https://example.org/license"}])
            self.assertEqual(len(result["pomSha256"][0]), 64)

    def test_absent_and_parent_only_metadata_remain_distinct(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            self.assertEqual(EVIDENCE.inspect_module(root, self.fixture)["status"], "not-in-cache")
            self.pom(root, "<project><parent><groupId>example</groupId></parent></project>")
            self.assertEqual(EVIDENCE.inspect_module(root, self.fixture)["status"], "no-direct-declaration")

    def test_conflicting_poms_never_choose_a_license(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            for name in ("License A", "License B"):
                self.pom(root, f"<project><licenses><license><name>{name}</name></license></licenses></project>")
            result = EVIDENCE.inspect_module(root, self.fixture)
            self.assertEqual(result["status"], "ambiguous")
            self.assertEqual(result["licenses"], [])

    def test_unsafe_coordinates_and_xml_are_not_followed(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            with self.assertRaises(ValueError):
                EVIDENCE.inspect_module(root, self.fixture | {"group": "../elsewhere"})
            self.pom(root, '<!DOCTYPE project [<!ENTITY test "A">]><project/>')
            self.assertEqual(EVIDENCE.inspect_module(root, self.fixture)["status"], "unreadable")


if __name__ == "__main__":
    unittest.main()
