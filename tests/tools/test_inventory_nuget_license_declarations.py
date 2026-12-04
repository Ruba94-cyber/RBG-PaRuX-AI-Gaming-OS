import hashlib
import importlib.util
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest


TOOL = Path(__file__).resolve().parents[2] / "tools/validation-runs/inventory-nuget-license-declarations.py"
SPEC = importlib.util.spec_from_file_location("nuget_license", TOOL)
MODULE = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(MODULE)


@unittest.skipUnless(os.open in os.supports_dir_fd and hasattr(os, "O_NOFOLLOW"), "Requires no-follow descriptor opens")
class ReceiptTests(unittest.TestCase):
    def setUp(self):
        self.root = Path(self.enterContext(tempfile.TemporaryDirectory()))
        self.cache = self.root / "cache"
        self.cache.mkdir()
        self.file = self.root / "declarations.json"
        self.data = {
            "schemaVersion": 1, "status": "INVENTORIED", "binding": "MATCHED SUPPLIED FILE DIGESTS",
            "runtimeTarget": ".NETCoreApp,Version=v10.0",
            "declaredSourceCommit": "1" * 40,
            "hostDll": {"fileName": "PaRuX.Server.dll", "sha256": "2" * 64},
            "dependencyManifest": {"fileName": "PaRuX.Server.deps.json", "sha256": "3" * 64},
        }

    def receipt(self, *names):
        self.data["nugetDeclarations"] = [{"packageId": name, "version": "1.2.3"} for name in names]
        self.data["nugetDeclarationCount"] = len(names)
        self.write_receipt()

    def write_receipt(self):
        self.file.write_text(json.dumps(self.data), encoding="utf-8")
        self.digest = hashlib.sha256(self.file.read_bytes()).hexdigest()

    def nuspec(self, ident, contents, declared_id=None):
        dest = self.cache / ident / "1.2.3" / (ident + ".nuspec")
        dest.parent.mkdir(parents=True)
        dest.write_text(
            '<package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd"><metadata>'
            f'<id>{declared_id or ident}</id><version>1.2.3</version>{contents}</metadata></package>',
            encoding="utf-8",
        )
        return dest

    def build(self):
        return MODULE.build(self.cache, self.file, self.digest)

    def cli(self):
        return subprocess.run([sys.executable, str(TOOL), "--runtime-declaration-receipt", str(self.file),
                               "--receipt-sha256", self.digest, "--nuget-cache", str(self.cache)],
                              capture_output=True, check=False)

    def test_states_sort_and_bind_exact_bytes_without_opening_legacy_urls_or_declared_files(self):
        self.receipt("unknown", "url-only", "file-pkg", "expr-pkg")
        expression = self.nuspec("expr-pkg", '<license type="expression">MIT OR Apache-2.0</license>',
                                 declared_id="Expr-Pkg")
        self.nuspec("file-pkg", '<license type="file">unavailable/PRIVATE-LICENSE.txt</license>')
        self.nuspec("url-only", "<licenseUrl>https://example.invalid/not-opened</licenseUrl>")
        unselected = self.cache / "not-selected" / "1.2.3" / "not-selected.nuspec"
        unselected.parent.mkdir(parents=True)
        unselected.write_bytes(b"unreadable XML")
        report = self.build()
        self.assertEqual(report["runtimeDeclarationReceiptSha256"], self.digest)
        self.assertEqual(report["counts"], {"declared-expression": 1, "declared-file": 1,
                                            "no-direct-declaration": 1, "not-in-cache": 1})
        first, file_row, missing, legacy = report["nugetLicenses"]
        self.assertEqual(first["expression"], "MIT OR Apache-2.0")
        self.assertEqual(first["nuspecSha256"], hashlib.sha256(expression.read_bytes()).hexdigest())
        self.assertNotIn("expression", file_row)
        self.assertNotIn("nuspecSha256", missing)
        self.assertNotIn("example.invalid", json.dumps(legacy))
        one, two = self.cli(), self.cli()
        self.assertEqual(one.returncode, 0)
        self.assertEqual(one.stdout, two.stdout)
        for private in (b"PRIVATE-LICENSE", str(self.root).encode(), b"example.invalid", b"not-selected"):
            self.assertNotIn(private, one.stdout)

    def test_receipt_digest_and_scope_are_mandatory(self):
        self.receipt("one")
        self.file.write_bytes(self.file.read_bytes() + b" ")
        self.assertEqual(self.cli().returncode, 2)
        self.data["hostDll"]["fileName"] = "Arbitrary.dll"
        self.write_receipt()
        self.assertEqual(self.cli().returncode, 2)

    def test_duplicate_and_non_coordinate_receipt_are_refused(self):
        for names in (("dup", "dup"), ("../ordinary",), ("bad/path",)):
            with self.subTest(names=names):
                self.receipt(*names)
                self.assertEqual(self.cli().returncode, 2)

    def test_wrong_xml_identity_is_refused_with_no_coordinates_in_cli_error(self):
        self.receipt("private-id")
        self.nuspec("private-id", '<license type="expression">MIT</license>', declared_id="different-id")
        result = self.cli()
        self.assertEqual(result.returncode, 2)
        self.assertNotIn(b"private-id", result.stdout)
        self.assertEqual(json.loads(result.stdout)["status"], "BLOCKED")

    def test_duplicate_license_and_over_limit_metadata_are_refused(self):
        self.receipt("one")
        path = self.nuspec("one", '<license type="expression">MIT</license><license type="file">license.txt</license>')
        self.assertEqual(self.cli().returncode, 2)
        path.write_bytes(b" " * (MODULE.MAX_NUSPEC + 1))
        self.assertEqual(self.cli().returncode, 2)

    def test_unneeded_document_type_and_wrong_version_are_refused(self):
        self.receipt("one")
        path = self.nuspec("one", '<license type="expression">MIT</license>')
        original = path.read_bytes()
        path.write_bytes(b"<!DOCTYPE package>" + original)
        self.assertEqual(self.cli().returncode, 2)
        path.write_bytes(original.replace(b"<version>1.2.3", b"<version>1.2.4"))
        self.assertEqual(self.cli().returncode, 2)

    def test_linked_cache_root_component_and_leaf_are_refused(self):
        self.receipt("one")
        path = self.nuspec("one", '<license type="expression">MIT</license>')
        original = self.cache
        outside = self.root / "outside"
        outside.mkdir()
        self.cache = self.root / "linked-cache"
        self.cache.symlink_to(original, target_is_directory=True)
        self.assertEqual(self.cli().returncode, 2)
        self.cache = original
        manifest = outside / "ordinary.nuspec"
        path.rename(manifest)
        path.symlink_to(manifest)
        self.assertEqual(self.cli().returncode, 2)
        path.unlink()
        version = path.parent
        version.rename(outside / "ordinary-version")
        version.symlink_to(outside / "ordinary-version", target_is_directory=True)
        self.assertEqual(self.cli().returncode, 2)


if __name__ == "__main__":
    unittest.main()
