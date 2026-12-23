using System.Linq;

namespace PaRuX.Contracts;

/// <summary>
/// Optional reason code that travels beside an English server sentence, so a client can show it in its own language.
/// The English text stays the contract: a client that does not know the code (or a code in the chain) shows that text.
/// </summary>
/// <param name="Code">Stable identifier of one sentence.</param>
/// <param name="Args">Already formatted values the sentence interpolates.</param>
/// <param name="Next">The following sentence, when the English text is composed of several.</param>
public sealed record UiNote(string Code, string[]? Args = null, UiNote? Next = null)
{
    public static UiNote Of(string code, params string[] args) => new(code, args.Length == 0 ? null : args);

    /// <summary>This chain followed by <paramref name="tail"/>.</summary>
    public UiNote Then(UiNote? tail) => tail is null ? this : this with { Next = Next?.Then(tail) ?? tail };

    public bool Equals(UiNote? other) => other is not null && Code == other.Code && Equals(Next, other.Next)
        && (Args ?? System.Array.Empty<string>()).SequenceEqual(other.Args ?? System.Array.Empty<string>());

    public override int GetHashCode() => System.HashCode.Combine(Code, Args?.Length ?? 0, Next);
}
