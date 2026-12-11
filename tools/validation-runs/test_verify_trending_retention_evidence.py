"""Offline regression for the owner-supplied Trending metadata check."""
import copy
import hashlib
import importlib.util
import json
from pathlib import Path
import tempfile
import unittest
from urllib.parse import quote

SPEC = importlib.util.spec_from_file_location(
    "trending_evidence", Path(__file__).with_name("verify-trending-retention-evidence.py"))
VERIFY = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(VERIFY)

BROAD = "2026-01-02T03:04:05.3217651Z"
LOOKUP = "2026-01-02T03:04:06.3217652Z"


def candidate(repo, stamp, cohorts, file="test.gguf"):
    rev = "f" * 40
    key = hashlib.sha256(f"huggingface\n{repo}\n{rev}\n{file}".encode()).hexdigest()
    return dict(key=key, repoId=repo, revision=rev, repoFilePath=file, provider="huggingface", providerAdapterVersion=1,
                lifecycle="Candidate", disposition="active", integrityStatus="unverified", publicUngatedVerified=True,
                pinnedUrl=f"https://huggingface.co/{repo}/resolve/{rev}/{quote(file)}", declaredSizeBytes=105, declaredSha256="a" * 64, lastSeenUtc=stamp, discoveryCohorts=cohorts)


class TrendingEvidenceTests(unittest.TestCase):
    def setUp(self):
        trend = candidate("fixture/trending", BROAD, ["trending"])
        lookup = candidate("fixture/lookup", LOOKUP, [])
        self.trend, self.lookup = trend["key"], lookup["key"]
        self.before = dict(schemaVersion=1, candidates=[trend],
                           lastSuccessUtc=BROAD, lastBroadSuccessUtc=BROAD, lastAttemptUtc=BROAD)
        self.after = copy.deepcopy(self.before)
        self.after.update(lastSuccessUtc=LOOKUP, lastAttemptUtc=LOOKUP)
        self.after["candidates"].append(lookup)
        self.receipt = dict(observedUtc=LOOKUP, outcome="refreshed", candidateCount=2)

    def verify(self):
        return VERIFY.verify(self.before, self.after, self.receipt, self.trend, self.lookup,
                             VERIFY.ticks(BROAD) - 1, VERIFY.ticks(LOOKUP) + 1)

    def test_exact_metadata_retention_and_lookup_at_100ns_precision(self):
        result = self.verify()
        self.assertEqual(self.trend, result["retainedTrendingCandidateKey"])
        self.assertEqual(self.lookup, result["unrelatedLookupCandidateKey"])
        self.assertEqual(105, result["retainedDeclaredSizeBytes"])
        self.receipt["observedUtc"] = LOOKUP.replace("652Z", "651Z")
        with self.assertRaisesRegex(VERIFY.EvidenceError, "matching_successful_lookup_receipt_required"):
            self.verify()

    def test_replaced_broad_epoch_or_failed_broad_refresh_refuses(self):
        self.after["lastBroadSuccessUtc"] = LOOKUP
        with self.assertRaisesRegex(VERIFY.EvidenceError, "fresh_ordered_unchanged_broad_epoch_required"):
            self.verify()
        self.after.update(lastBroadSuccessUtc=BROAD, broadRefreshFailed=True)
        with self.assertRaisesRegex(VERIFY.EvidenceError, "invalid_or_failed_catalog_epoch"):
            self.verify()

    def test_revised_candidate_or_disappearing_capacity_evidence_refuses(self):
        self.before["capacityLimitedBroadRefreshUtc"] = BROAD
        with self.assertRaisesRegex(VERIFY.EvidenceError, "broad_capacity_evidence_changed"):
            self.verify()
        self.after["capacityLimitedBroadRefreshUtc"] = BROAD
        self.assertTrue(self.verify()["broadCapacityLimited"])
        self.after["candidates"][0]["declaredSha256"] = "b" * 64
        with self.assertRaisesRegex(VERIFY.EvidenceError, "exact_trending_candidate_not_retained"):
            self.verify()

    def test_timestamp_only_or_already_observed_lookup_refuses(self):
        lookup = self.after["candidates"].pop()
        self.receipt["candidateCount"] = 1
        with self.assertRaisesRegex(VERIFY.EvidenceError, "exact_candidate_not_found"):
            self.verify()
        self.after["candidates"].append(lookup)
        self.receipt["candidateCount"] = 2
        self.before["candidates"].append(copy.deepcopy(lookup))
        with self.assertRaisesRegex(VERIFY.EvidenceError, "no_exact_unrelated_lookup_observation"):
            self.verify()

    def test_same_repository_with_different_casing_and_different_key_refuses(self):
        self.after["candidates"][1] = candidate("FIXTURE/TRENDING", LOOKUP, [])
        self.lookup = self.after["candidates"][1]["key"]
        with self.assertRaisesRegex(VERIFY.EvidenceError, "no_exact_unrelated_lookup_observation"):
            self.verify()

    def test_exact_pin_identity_and_public_flag_refuse(self):
        bad = self.after["candidates"][1]
        bad["revision"] = "e" * 40
        with self.assertRaisesRegex(VERIFY.EvidenceError, "candidate_missing_exact_public_pin"):
            self.verify()
        bad.update(revision="f" * 40, publicUngatedVerified="true")
        with self.assertRaisesRegex(VERIFY.EvidenceError, "candidate_missing_exact_public_pin"):
            self.verify()

    def test_wrong_trending_download_url_refuses_even_if_unchanged(self):
        for value in (None, "https://example.invalid/fixture.gguf",
                      "https://huggingface.co/fixture/trending/resolve/main/test.gguf"):
            with self.subTest(value=value):
                self.before["candidates"][0]["pinnedUrl"] = value
                self.after["candidates"][0]["pinnedUrl"] = value
                with self.assertRaisesRegex(VERIFY.EvidenceError, "candidate_missing_exact_public_pin"):
                    self.verify()

    def test_lookup_requires_exact_escaped_path_without_query_or_fragment(self):
        row = candidate("fixture/lookup", LOOKUP, [], "release 1/modèle (A).gguf")
        self.after["candidates"][1] = row
        self.lookup = row["key"]
        self.assertEqual(self.lookup, self.verify()["unrelatedLookupCandidateKey"])
        expected = row["pinnedUrl"]
        for path in (expected + "?download=true", expected + "#other", expected.replace("%20", " ")):
            with self.subTest(path=path):
                row["pinnedUrl"] = path
                with self.assertRaisesRegex(VERIFY.EvidenceError, "candidate_missing_exact_public_pin"):
                    self.verify()

    def test_file_segment_bound_counts_utf16_units_like_core(self):
        row = candidate("fixture/lookup", LOOKUP, [], "😀" * 118 + ".gguf")
        self.after["candidates"][1] = row
        self.lookup = row["key"]
        with self.assertRaisesRegex(VERIFY.EvidenceError, "invalid_exact_candidate_path"):
            self.verify()

    def test_accepts_96_character_repo_parts_like_core(self):
        row = candidate("a" * 96 + "/" + "z" * 96, LOOKUP, [])
        self.after["candidates"][1] = row
        self.lookup = row["key"]
        self.assertEqual(self.lookup, self.verify()["unrelatedLookupCandidateKey"])

    def test_receipt_requires_exact_actual_count_not_boolean_or_stale_count(self):
        for count in (None, True, 1, 3):
            self.receipt["candidateCount"] = count
            with self.assertRaisesRegex(VERIFY.EvidenceError, "matching_successful_lookup_receipt_required"):
                self.verify()

    def test_windows_control_in_candidate_file_refuses_before_identity(self):
        self.after["candidates"][1]["repoFilePath"] = "dir/test\u0085.gguf"
        with self.assertRaisesRegex(VERIFY.EvidenceError, "invalid_exact_candidate_path"):
            self.verify()

    def test_duplicate_keys_oversized_input_and_symlink_refuse(self):
        with tempfile.TemporaryDirectory() as root:
            p = Path(root) / "evidence.json"
            p.write_text(json.dumps(self.before), encoding="utf-8")
            self.assertEqual(self.before, VERIFY.read_copy(p, VERIFY.MAX_CATALOG)[0])
            with self.assertRaisesRegex(VERIFY.EvidenceError, "evidence_size_or_type_refused"):
                VERIFY.read_copy(p, 1)
            p.write_text('{"schemaVersion":1,"SchemaVersion":2}', encoding="utf-8")
            with self.assertRaisesRegex(VERIFY.EvidenceError, "duplicate_evidence_field"):
                VERIFY.read_copy(p, VERIFY.MAX_CATALOG)
            if VERIFY.os.name != "nt":
                alias = Path(root) / "alias.json"
                alias.symlink_to(p)
                with self.assertRaisesRegex(VERIFY.EvidenceError, "linked_or_offline_evidence"):
                    VERIFY.read_copy(alias, VERIFY.MAX_CATALOG)


if __name__ == "__main__":
    unittest.main()
