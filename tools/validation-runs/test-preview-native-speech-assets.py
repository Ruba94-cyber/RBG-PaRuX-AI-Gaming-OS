import copy
import importlib.util
import io
import json
from pathlib import Path
import unittest

file = Path(__file__).with_name("preview-native-speech-assets.py")
spec = importlib.util.spec_from_file_location("speech_meta_preview", file)
mod = importlib.util.module_from_spec(spec)
spec.loader.exec_module(mod)


class SpeechAssetPreviewFixtures(unittest.TestCase):
    def setUp(self):
        self.repository = {"full_name": mod.RUNTIME_REPOSITORY, "license": {"spdx_id": "Apache-2.0"}}
        self.info = {"id": mod.MODEL_ID, "sha": "a" * 40, "pipeline_tag": "automatic-speech-recognition",
                     "gated": False, "cardData": {"license": "cc-by-4.0"}}
        self.url = f"{mod.MODEL_API}/tree/{self.info['sha']}?recursive=true"
        self.tree = [{"type": "file", "path": mod.MODEL_FILE, "size": 768, "lfs": {"oid": "b" * 64, "size": 768}}]
        self.release = {"tag_name": "v1.2.3", "draft": False, "prerelease": False,
                        "html_url": f"{mod.RELEASE_SITE}/tag/v1.2.3", "assets": []}
        for backend in ("cpu", "cuda", "vulkan"):
            name = f"nemo-speech-1.2.3-windows-x86_64-{backend}.zip"
            self.release["assets"].append({
                "name": name, "state": "uploaded", "size": 1000, "digest": "sha256:" + "c" * 64,
                "browser_download_url": f"{mod.RELEASE_SITE}/download/v1.2.3/{name}"
            })

    def preview(self):
        return mod.preview("x86_64", self.repository, self.release, self.info, self.url, self.tree)

    def test_exact_publisher_pair_is_metadata_only_and_leaves_backend_unselected(self):
        result = self.preview()
        self.assertEqual(["cpu", "vulkan", "cuda"], [x["backend"] for x in result["runtimeOptions"]])
        self.assertEqual("Apache-2.0", result["runtimeLicense"])
        self.assertEqual("NOT RUN", result["nativeValidation"])
        self.assertFalse(result["downloadsStarted"])
        self.assertIsNone(result["selectedBackend"])
        self.assertEqual("b" * 64, result["model"]["publisherSha256"])

    def test_missing_hash_foreign_url_ambiguous_platform_or_prerelease_are_refused(self):
        before = copy.deepcopy(self.release)
        changed = (
            lambda x: x["assets"][0].update(digest=None),
            lambda x: x["assets"][0].update(browser_download_url="https://example.invalid/cpu.zip"),
            lambda x: x["assets"].append(copy.deepcopy(x["assets"][0])),
            lambda x: x.update(prerelease=True),
        )
        for alter in changed:
            with self.subTest(alter=alter):
                self.release = copy.deepcopy(before)
                alter(self.release)
                with self.assertRaises(ValueError):
                    self.preview()
        self.release = before
        with self.assertRaises(ValueError):
            mod.preview("aarch64", self.repository, self.release, self.info, self.url, self.tree)

    def test_wrong_licence_or_conflicting_model_metadata_are_refused(self):
        self.repository["license"]["spdx_id"] = "not-reviewed"
        with self.assertRaises(ValueError):
            self.preview()
        self.repository["license"]["spdx_id"] = "Apache-2.0"
        self.info["cardData"]["license"] = "not-reviewed"
        with self.assertRaises(ValueError):
            self.preview()
        self.info["cardData"]["license"] = "cc-by-4.0"
        self.tree[0]["lfs"]["size"] = 767
        with self.assertRaises(ValueError):
            self.preview()
        self.tree[0]["lfs"]["size"] = 768
        self.url = self.url.replace("a" * 40, "d" * 40)
        with self.assertRaises(ValueError):
            self.preview()

    def test_different_exact_bytes_change_the_preview_identity(self):
        prior = self.preview()["previewSha256"]
        self.tree[0]["lfs"]["oid"] = "d" * 64
        self.assertNotEqual(prior, self.preview()["previewSha256"])

    def test_parse_refuses_duplicate_json_fields_and_oversized_content(self):
        with self.assertRaises(ValueError):
            mod.bounded_json(io.BytesIO(b'{"sha":1,"sha":2}'))
        with self.assertRaises(ValueError):
            mod.bounded_json(io.BytesIO(b" " * (mod.MAX_JSON + 1)))
        self.assertEqual({}, mod.bounded_json(io.BytesIO(b"{}")))


if __name__ == "__main__":
    unittest.main()
