using System.Text;

namespace Porthole.Core.Security;

/// <summary>
/// Crockford Base32: digits and capitals with I, L, O and U left out, so a code read
/// off one screen and typed on another survives the usual look-alike mistakes.
/// </summary>
public static class Base32
{
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    public static string Encode(ReadOnlySpan<byte> data)
    {
        var text = new StringBuilder((data.Length * 8 + 4) / 5);
        var buffer = 0;
        var bits = 0;
        foreach (var value in data)
        {
            buffer = (buffer << 8) | value;
            bits += 8;
            while (bits >= 5)
            {
                text.Append(Alphabet[(buffer >> (bits - 5)) & 31]);
                bits -= 5;
            }

            buffer &= (1 << bits) - 1;
        }

        if (bits > 0)
        {
            text.Append(Alphabet[(buffer << (5 - bits)) & 31]);
        }

        return text.ToString();
    }

    /// <summary>
    /// Decodes exactly <paramref name="destination"/>.Length bytes. Dashes and spaces are skipped,
    /// case is ignored, and O, I and L are read as the digits they resemble.
    /// </summary>
    public static bool TryDecode(ReadOnlySpan<char> text, Span<byte> destination)
    {
        var expectedChars = (destination.Length * 8 + 4) / 5;
        var buffer = 0;
        var bits = 0;
        var written = 0;
        var chars = 0;

        foreach (var raw in text)
        {
            if (raw is '-' or ' ' or '\t')
            {
                continue;
            }

            var c = char.ToUpperInvariant(raw) switch
            {
                'O' => '0',
                'I' or 'L' => '1',
                var other => other,
            };

            var value = Alphabet.IndexOf(c);
            if (value < 0 || ++chars > expectedChars)
            {
                return false;
            }

            buffer = (buffer << 5) | value;
            bits += 5;
            if (bits >= 8)
            {
                destination[written++] = (byte)(buffer >> (bits - 8));
                bits -= 8;
                buffer &= (1 << bits) - 1;
            }
        }

        // Every character must be present and any padding bits must be zero.
        return chars == expectedChars && written == destination.Length && buffer == 0;
    }
}
