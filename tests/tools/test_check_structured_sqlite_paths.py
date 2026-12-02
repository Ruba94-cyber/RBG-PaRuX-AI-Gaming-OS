import importlib.util
from pathlib import Path
import tempfile
import unittest


SCRIPT = Path(__file__).resolve().parents[2] / "tools/validation-runs/check-structured-sqlite-paths.py"
SPEC = importlib.util.spec_from_file_location("check_structured_sqlite_paths", SCRIPT)
GUARD = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(GUARD)


class StructuredSqlitePathGuardTests(unittest.TestCase):
    def test_detects_known_old_constructions_without_executing_them(self):
        fixture = '\n'.join([
            'using var db = new SqliteConnection("Data Source=" + fileName);',
            'var b = new Microsoft.Data.Sqlite.SqliteConnection($@"DataSource={fileName};Mode=ReadOnly");',
            'var ok = new SqliteConnection(SqlitePoolIsolation.BuildConnectionString(fileName));',
            '// Examples sometimes mention new SqliteConnection("Data Source=" + fileName);',
        ])
        self.assertEqual(GUARD.violations(fixture), [1, 2])

    def test_detects_known_forms_with_line_wrapping(self):
        fixture = 'var db = new SqliteConnection(\n    "Data Source="\n    + fileName);'
        self.assertEqual(GUARD.violations(fixture), [1])

    def test_reports_only_source_paths_and_ignores_generated_files(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            state = root / "src/PaRuX.Server"
            (state / "obj").mkdir(parents=True)
            (state / "PaRuX.Server.csproj").touch()
            app = root / "src/PaRuX.App"
            app.mkdir()
            (app / "PaRuX.App.csproj").touch()
            (app / "History.cs").write_text('var db = new SqliteConnection($"Data Source={path}");', encoding="utf-8")
            legacy = 'var db = new SqliteConnection("Data Source=" + fileName);'
            (state / "Store.cs").write_text(legacy, encoding="utf-8")
            (state / "obj/Generated.cs").write_text(legacy, encoding="utf-8")
            report = GUARD.evaluate(root)
            self.assertEqual(report["status"], "FAIL")
            self.assertEqual(report["filesByProject"], {"PaRuX.Server": 1, "PaRuX.App": 1})
            self.assertEqual(report["findings"], [
                {"path": "src/PaRuX.Server/Store.cs", "line": 1},
                {"path": "src/PaRuX.App/History.cs", "line": 1},
            ])

    def test_cannot_pass_from_the_wrong_directory(self):
        with tempfile.TemporaryDirectory() as temp:
            with self.assertRaises(ValueError):
                GUARD.evaluate(Path(temp))


if __name__ == "__main__":
    unittest.main()
