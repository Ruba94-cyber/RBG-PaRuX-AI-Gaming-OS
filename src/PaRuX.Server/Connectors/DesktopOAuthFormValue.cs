using System.Text;

namespace PaRuX.Server.Connectors;

/// <summary>Strict bounded form-value decoder for the Desktop loopback adapters.</summary>
internal static class DesktopOAuthFormValue
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static bool IsVisibleAscii(char ch) => ch is >= '!' and <= '~';

    internal static bool TryDecode(ReadOnlySpan<char> field, out string? value)
    {
        value = null;
        byte[] bytes = new byte[field.Length];
        int length = 0;
        try
        {
            for (int i = 0; i < field.Length; i++)
            {
                char ch = field[i];
                if (ch == '%')
                {
                    if (field.Length - i < 3 || Hex(field[i + 1]) is not int hi || Hex(field[i + 2]) is not int lo)
                        return false;
                    bytes[length++] = (byte)((hi << 4) + lo);
                    i += 2;
                }
                else
                {
                    if (!IsVisibleAscii(ch) || ch == '#') return false;
                    bytes[length++] = ch == '+' ? (byte)' ' : (byte)ch;
                }
            }
            string decoded = StrictUtf8.GetString(bytes, 0, length);
            if (decoded.Any(char.IsControl)) return false;
            value = decoded;
            return true;
        }
        catch (DecoderFallbackException) { return false; }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes); }
    }

    private static int? Hex(char ch) => ch switch
    {
        >= '0' and <= '9' => ch - '0',
        >= 'a' and <= 'f' => ch - 'a' + 10,
        >= 'A' and <= 'F' => ch - 'A' + 10,
        _ => null
    };
}
