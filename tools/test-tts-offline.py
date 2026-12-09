"""Test the shipped local Kokoro guard with only standard-library fixtures."""
from pathlib import Path
from types import ModuleType, SimpleNamespace
import unittest
from unittest.mock import patch

SERVER = Path(__file__).resolve().parents[1] / "src/PaRuX.Server"
raw = (SERVER / "OfflineKokoroWorkerPolicy.cs").read_text(encoding="utf-8")
helper_source = raw.split('const string PythonSource = """\n', 1)[1].split('\n""";', 1)[0]
raw = (SERVER / "ContinuousTtsWorker.cs").read_text(encoding="utf-8")
worker_source = raw.split('const string PythonScriptSource = """\n', 1)[1].split('\n""";', 1)[0]
worker_init = worker_source.split('\nemit({', 1)[0]


class LocalEntryNotFoundError(Exception):
    pass


class OfflineModeIsEnabled(Exception):
    pass


class KokoroOfflineFixtureTest(unittest.TestCase):
    def setUp(self):
        self.model_loads = []
        self.ready = False
        spacy = ModuleType("spacy")
        util = ModuleType("spacy.util")
        util.is_package = lambda name: name == "en_core_web_sm" and self.ready
        numpy = ModuleType("numpy")
        kokoro = ModuleType("kokoro")
        hub = ModuleType("huggingface_hub")
        errors = ModuleType("huggingface_hub.errors")
        errors.LocalEntryNotFoundError = LocalEntryNotFoundError
        errors.OfflineModeIsEnabled = OfflineModeIsEnabled

        def create(lang_code):
            self.model_loads.append(lang_code)
            return SimpleNamespace(language=lang_code)

        kokoro.KPipeline = create
        modules = patch.dict("sys.modules", {
            "spacy": spacy, "spacy.util": util, "numpy": numpy, "kokoro": kokoro,
            "huggingface_hub": hub, "huggingface_hub.errors": errors
        })
        modules.start()
        self.addCleanup(modules.stop)
        self.worker = {}
        exec(compile(helper_source + "\n" + worker_init, "kokoro-fixture", "exec"), self.worker)

    def test_missing_english_phonemizer_refuses_before_creating_the_synthesizer(self):
        with self.assertRaisesRegex(self.worker["LocalKokoroAssetsUnavailable"], "English speech package"):
            self.worker["pipeline_for"]("af_heart")
        self.assertEqual(self.model_loads, [])

    def test_present_english_and_other_language_presets_keep_their_own_pipelines(self):
        self.ready = True
        english = self.worker["pipeline_for"]("af_heart")
        self.assertIs(english, self.worker["pipeline_for"]("af_bella"))
        self.assertEqual("i", self.worker["pipeline_for"]("if_sara").language)
        self.assertEqual(self.model_loads, ["a", "i"])

    def test_only_known_asset_errors_get_the_local_assets_reason(self):
        classify = self.worker["is_local_kokoro_asset_failure"]
        self.assertTrue(classify(LocalEntryNotFoundError()))
        self.assertTrue(classify(OfflineModeIsEnabled()))
        self.assertFalse(classify(ValueError("other fixture failure")))


if __name__ == "__main__":
    unittest.main()
