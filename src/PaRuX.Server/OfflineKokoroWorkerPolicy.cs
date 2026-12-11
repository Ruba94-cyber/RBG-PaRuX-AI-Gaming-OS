using System.Text.Json;
using PaRuX.Contracts;

namespace PaRuX.Server;

internal static class OfflineKokoroWorkerPolicy
{
    internal const string MissingAssetsCode = SpeechSynthesisFailure.LocalAssetsUnavailable;
    internal const string MissingAssetsMessage =
        "The selected voice or its local dependencies are unavailable. No speech assets were downloaded.";

    internal static bool IsMissingAssetsReply(string mode, JsonElement root) =>
        mode == "synthesize" && root.ValueKind == JsonValueKind.Object
        && root.EnumerateObject().Count() == 2
        && root.TryGetProperty("ok", out JsonElement ok) && ok.ValueKind == JsonValueKind.False
        && root.TryGetProperty("code", out JsonElement code) && code.ValueKind == JsonValueKind.String
        && code.GetString() == MissingAssetsCode;

    internal static string PythonSource => "LOCAL_KOKORO_ASSETS_CODE = '" + MissingAssetsCode + "'\n" + PythonPolicy;
    private const string PythonPolicy = """
class LocalKokoroAssetsUnavailable(RuntimeError):
    pass


def require_local_kokoro_phonemizer(lang_code):
    if lang_code in ('a', 'b'):
        from spacy.util import is_package
        if not is_package('en_core_web_sm'):
            # Misaki otherwise invokes its own downloader. Only PaRuX's
            # explicit dependency setup may repair this managed package.
            raise LocalKokoroAssetsUnavailable('The local English speech package is unavailable.')


def kokoro_mono_waveform(audio, np):
    if audio is None:
        return None
    if hasattr(audio, 'detach'):
        audio = audio.detach().cpu().numpy()
    values = np.asarray(audio)
    # The speech contract is one mono floating waveform, never flattened
    # channels or an invented sample for an invalid model output.
    if values.ndim != 1 or values.dtype.kind != 'f':
        raise ValueError('The selected voice returned a non-mono waveform.')
    with np.errstate(over='ignore', invalid='ignore'):
        values = values.astype(np.float32, copy=False)
    if not np.isfinite(values).all():
        raise ValueError('The selected voice returned invalid PCM samples.')
    return values


def is_local_kokoro_asset_failure(error):
    from huggingface_hub.errors import LocalEntryNotFoundError, OfflineModeIsEnabled
    return isinstance(error, (LocalKokoroAssetsUnavailable, LocalEntryNotFoundError, OfflineModeIsEnabled))
""";
}

internal sealed class LocalSpeechAssetsUnavailableException()
    : InvalidOperationException(OfflineKokoroWorkerPolicy.MissingAssetsMessage)
{
}
