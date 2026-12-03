import importlib.util
import json
from pathlib import Path
import unittest


PATH = Path(__file__).resolve().parents[2] / "tools" / "validation-runs" / "check-android-maven-osv.py"
spec = importlib.util.spec_from_file_location("android_maven_osv", PATH)
tool = importlib.util.module_from_spec(spec)
spec.loader.exec_module(tool)


def android():
    return {"bomFormat": "CycloneDX", "specVersion": "1.5",
            "metadata": {"component": {"name": "com.parux.android"}, "private": "/local/artifact"},
            "components": [
                {"group": "com.example", "name": "second", "version": "2",
                 "purl": "pkg:maven/com.example/second@2"},
                {"group": "com.example", "name": "first", "version": "1",
                 "purl": "pkg:maven/com.example/first@1"}]}


def raw(obj):
    return json.dumps(obj).encode()


class AndroidMavenOsvTests(unittest.TestCase):
    def test_query_contains_only_sorted_maven_coordinates(self):
        request = tool.query(android())
        self.assertEqual(request, {"queries": [
            {"package": {"ecosystem": "Maven", "name": "com.example:first"}, "version": "1"},
            {"package": {"ecosystem": "Maven", "name": "com.example:second"}, "version": "2"}]})
        self.assertNotIn(b"/local/", raw(request))

    def test_rejects_non_maven_or_duplicate_coordinates(self):
        for update in ({"purl": "pkg:npm/second@2"}, {"group": "../private:example"}, android()["components"][1]):
            with self.subTest(update=update), self.assertRaises(ValueError):
                bom = android()
                bom["components"][0].update(update)
                tool.query(bom)

    def test_unrelated_application_is_refused(self):
        bom = android()
        bom["metadata"]["component"]["name"] = "another.app"
        with self.assertRaisesRegex(ValueError, "Android scope"):
            tool.query(bom)

    def test_response_retains_exact_matched_version_and_evidence_hashes(self):
        bom = raw(android())
        req = raw(tool.query(android()))
        resp = raw({"results": [{}, {"vulns": [{"id": "GHSA-example", "modified": "ignored"}]}]})
        result = tool.report(bom, req, resp)
        self.assertEqual(result["status"], "MATCHES_FOUND")
        self.assertEqual(result["matches"], [{"coordinate": "com.example:second", "version": "2",
                                              "advisories": ["GHSA-example"]}])
        for key in ("bomSha256", "requestSha256", "responseSha256"):
            self.assertRegex(result[key], r"^[a-f0-9]{64}$")

    def test_empty_per_query_results_are_not_a_release_security_verdict(self):
        result = tool.report(raw(android()), raw(tool.query(android())), raw({"results": [{}, {"vulns": []}]}))
        self.assertEqual(result["status"], "NO_MATCHES_IN_SCOPED_RESPONSE")
        self.assertEqual(result["components"], 2)
        self.assertIn("not reachability", result["scope"])

    def test_missing_results_bad_rows_and_pagination_fail_closed(self):
        bom, req = raw(android()), raw(tool.query(android()))
        for rows in ([{}], [{}, {"next_page_token": "more"}], [{}, {"next_page_token": 0}], [{}, None],
                     [{}, {"vulns": "oops"}], [{}, {"vulns": [{"id": ""}]}], [{}, {"error": "unavailable"}]):
            with self.subTest(rows=rows), self.assertRaises(ValueError):
                tool.report(bom, req, raw({"results": rows}))

    def test_prevents_same_count_different_submitted_queries(self):
        queries = tool.query(android())
        queries["queries"].reverse()
        with self.assertRaisesRegex(ValueError, "ordered coordinates"):
            tool.report(raw(android()), raw(queries), raw({"results": [{}, {}]}))


if __name__ == "__main__":
    unittest.main()
