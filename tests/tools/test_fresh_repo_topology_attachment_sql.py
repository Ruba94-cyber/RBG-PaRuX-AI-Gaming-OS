"""Exercise the exact graph receipt query against disposable SQLite data."""
from pathlib import Path
import re
import sqlite3
import unittest

ROOT = Path(__file__).resolve().parents[2] / "src/PaRuX.Server/ContextGraph"
SOURCE = (ROOT / "ContextGraphStore.FreshRepoPublication.cs").read_text()
SCHEMA = (ROOT / "ContextGraphStore.cs").read_text()
SCOPE = re.search(r'ScopeRangeSql = "([^"]+)"', SCHEMA).group(1)
PAIR = re.findall(r'HasForeignTopologyAttachment\("(repo_topology_\w+)", "(ix_repo_topology_\w+)"\)', SOURCE)
QUERIES = re.findall(r'\$@"(SELECT 1 FROM (?:\{table\} t|repo_fresh_publication_members m)[^"]+LIMIT 1;)"', SOURCE)


class FreshTopologyAttachmentSqlTests(unittest.TestCase):
    def setUp(self):
        self.db = sqlite3.connect(":memory:")
        self.addCleanup(self.db.close)
        self.parameters = {"lo": "repo:test/", "hi": "repo:test/\U0010ffff\U0010ffff", "publication": "current"}
        self.assertEqual(3, len(PAIR))
        self.assertEqual(2, len(QUERIES))
        self.db.executescript("""
        CREATE TABLE repo_fresh_publication_members (
            publication_id TEXT NOT NULL, kind TEXT NOT NULL, stage_id TEXT NOT NULL, live_id TEXT NOT NULL,
            PRIMARY KEY(publication_id,kind,stage_id), UNIQUE(publication_id,kind,live_id)
        );
        INSERT INTO repo_fresh_publication_members VALUES
            ('current','entity','doc','published-file'), ('current','topology','doc','published-file'),
            ('elsewhere','entity','doc','other-file'), ('current','relation','edge','not-an-entity');
        """)

    def reports_attachment(self, query):
        return self.db.execute(query, self.parameters).fetchone() is not None

    def queries_for(self, table, index):
        return [raw.replace("{ScopeRangeSql}", SCOPE).format(table=table, index=index) for raw in QUERIES]

    def test_scoped_members_and_other_repositories_do_not_invalidate_the_receipt(self):
        for table, index in PAIR:
            with self.subTest(table=table):
                self.make_table(table, index)
                self.db.executemany(f"INSERT INTO {table} VALUES (?,?)", [
                    ("repo:test/\U0001f4d8.cs", "published-file"), ("repo:unrelated/notes.cs", "other-file"),
                    ("owner:unrelated", "not-an-entity"),
                ])
                for query in self.queries_for(table, index):
                    self.assertFalse(self.reports_attachment(query))

    def test_foreign_source_attached_to_published_entity_invalidates_the_receipt(self):
        for table, index in PAIR:
            with self.subTest(table=table):
                self.make_table(table, index)
                self.db.execute(f"INSERT INTO {table} VALUES (?,?)", ("repo:test-other/a.cs", "published-file"))
                # Old proof considered source prefix only; this ordinary
                # alternate-source row is invisible to that projection.
                self.assertFalse(self.reports_attachment(f"SELECT 1 FROM {table} WHERE {SCOPE} LIMIT 1"))
                unindexed, indexed = self.queries_for(table, index)
                self.assertTrue(self.reports_attachment(unindexed))
                self.assertTrue(self.reports_attachment(indexed))
                plan = self.db.execute("EXPLAIN QUERY PLAN " + indexed, self.parameters).fetchall()
                self.assertTrue(any("SEARCH" in row[3] and index in row[3] for row in plan), plan)
                self.assertEqual([("repo:test-other/a.cs", "published-file")],
                                 self.db.execute(f"SELECT source,entity_id FROM {table}").fetchall())

    def make_table(self, table, index):
        self.db.execute(f"CREATE TABLE {table} (source TEXT NOT NULL, entity_id TEXT NOT NULL)")
        migration = re.search(rf"CREATE INDEX IF NOT EXISTS {index} ON {table}\(entity_id\);", SCHEMA)
        self.assertIsNotNone(migration)
        self.db.execute(migration.group())


if __name__ == "__main__":
    unittest.main()
