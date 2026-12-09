namespace PaRuX.Server;

internal static class OfflineKokoroWorkerPolicy
{
    internal const string MissingAssetsCode = "speech_assets_missing";
    internal const string MissingAssetsMessage =
        "The selected voice or its local dependencies are unavailable. No speech assets were downloaded.";

    internal const string PythonSource = """
class LocalKokoroAssetsUnavailable(RuntimeError):
    pass


def require_local_kokoro_phonemizer(lang_code):
    if lang_code in ('a', 'b'):
        from spacy.util import is_package
        if not is_package('en_core_web_sm'):
            # Misaki otherwise invokes its own downloader. Only PaRuX's
            # explicit dependency setup may repair this managed package.
            raise LocalKokoroAssetsUnavailable('The local English speech package is unavailable.')


def is_local_kokoro_asset_failure(error):
    from huggingface_hub.errors import LocalEntryNotFoundError, OfflineModeIsEnabled
    return isinstance(error, (LocalKokoroAssetsUnavailable, LocalEntryNotFoundError, OfflineModeIsEnabled))
""";
}

internal sealed class LocalSpeechAssetsUnavailableException()
    : InvalidOperationException(OfflineKokoroWorkerPolicy.MissingAssetsMessage)
{
}
