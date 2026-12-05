using ElectricSql;

namespace LiveSet.ElectricSql;

/// <summary>Encodes a shape handle and offset as a <see cref="LiveSeed{TRow}.ResumeToken"/> (spec §8.3).</summary>
internal static class ElectricResumeToken
{
    private const string Prefix = "electric1:";

    public static string Encode(string handle, Offset offset) =>
        Prefix + Uri.EscapeDataString(handle) + "@" + Uri.EscapeDataString(offset.Value);

    /// <summary>Parses a token; anything malformed is rejected so the source resyncs from scratch.</summary>
    public static bool TryParse(string? token, out string handle, out Offset offset)
    {
        handle = string.Empty;
        offset = Offset.Initial;
        if (token is null || !token.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return false;
        }

        var body = token.AsSpan(Prefix.Length);
        var at = body.IndexOf('@');
        if (at <= 0 || at == body.Length - 1 || body[(at + 1)..].Contains('@'))
        {
            return false;
        }

        try
        {
            handle = Uri.UnescapeDataString(body[..at].ToString());
            var offsetValue = Uri.UnescapeDataString(body[(at + 1)..].ToString());
            if (handle.Length == 0 || offsetValue.Length == 0 || offsetValue == Offset.Now.Value)
            {
                return false;
            }

            offset = new Offset(offsetValue);
            return true;
        }
        catch (UriFormatException)
        {
            return false;
        }
    }
}
