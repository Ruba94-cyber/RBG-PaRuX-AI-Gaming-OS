using System.Text;
using PaRuX.Intelligence;

namespace PaRuX.Server;

/// <summary>Assembles one dispatched external chat message, not one JSON-shaped data line.</summary>
internal sealed class ExternalChatSseDispatch
{
    internal const int MaximumDataFields = 256;
    private const int MaximumCharacters = BoundedSseLineReader.MaximumLineCharacters;
    private string? _first;
    private StringBuilder? _continuations;
    private bool _isMessage = true;
    private bool _isError;
    private int _fields;

    internal bool HasPendingMessage => (_isMessage || _isError) && _fields > 0;

    // The caller supplies only lines with a physical delimiter. In particular
    // EOF is not a blank event delimiter.
    internal string? AcceptTerminatedLine(string line)
    {
        if (line.Length == 0)
        {
            bool error = _isError && _fields > 0;
            string? dispatched = _isMessage ? _continuations?.ToString() ?? _first : null;
            _first = null;
            _continuations = null;
            _isMessage = true;
            _isError = false;
            _fields = 0;
            if (error) throw new ExternalChatSseErrorEventException();
            return dispatched;
        }

        int colon = line.IndexOf(':');
        ReadOnlySpan<char> field = colon < 0 ? line.AsSpan() : line.AsSpan(0, colon);
        ReadOnlySpan<char> value = colon < 0 ? [] : line.AsSpan(colon + 1);
        if (!value.IsEmpty && value[0] == ' ') value = value[1..];

        if (field.SequenceEqual("event"))
        {
            _isMessage = value.IsEmpty || value.SequenceEqual("message");
            _isError = value.SequenceEqual("error");
        }
        else if (field.SequenceEqual("data"))
        {
            int length = _continuations?.Length ?? _first?.Length ?? 0;
            int separator = _fields == 0 ? 0 : 1;
            if (_fields >= MaximumDataFields || value.Length > MaximumCharacters - length - separator)
                throw new SseLineTooLongException();

            if (_fields++ == 0) _first = value.ToString();
            else
            {
                _continuations ??= new StringBuilder(_first);
                _continuations.Append('\n').Append(value);
            }
        }
        return null;
    }
}

internal sealed class ExternalChatSseErrorEventException : Exception;
