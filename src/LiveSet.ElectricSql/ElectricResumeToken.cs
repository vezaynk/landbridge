using System.Globalization;
using System.Text;
using ElectricSql;

namespace LiveSet.ElectricSql;

/// <summary>
/// Encodes a shape handle and offset, plus the txid evidence the rows already reflect (snapshot visibility and recent
/// txids, see <see cref="ShapeSeed{TRow}.Snapshots"/>), as a <see cref="LiveSeed{TRow}.ResumeToken"/> (spec §8.3).
/// Format: <c>electric1:{handle}@{offset}</c>, then optionally <c>|s={snapshot};…</c> and <c>|t={txid}.…</c>, where a
/// snapshot is <c>{mark},{lsn},{xmin},{xmax},{xip}.…</c>. Handle, offset and LSN are percent-escaped, so <c>|</c>,
/// <c>;</c> and <c>,</c> never appear inside them.
/// </summary>
internal static class ElectricResumeToken
{
    private const string Prefix = "electric1:";

    public static string Encode(string handle, Offset offset) => Encode(handle, offset, [], []);

    public static string Encode(string handle, Offset offset, IReadOnlyList<SnapshotMetadata> snapshots, IReadOnlyList<ulong> txIds)
    {
        var token = new StringBuilder(Prefix)
            .Append(Uri.EscapeDataString(handle))
            .Append('@')
            .Append(Uri.EscapeDataString(offset.Value));
        if (snapshots.Count > 0)
        {
            token.Append("|s=").AppendJoin(';', snapshots.Select(s => string.Join(',',
                s.SnapshotMark.ToString(CultureInfo.InvariantCulture),
                Uri.EscapeDataString(s.DatabaseLsn),
                s.Xmin.ToString(CultureInfo.InvariantCulture),
                s.Xmax.ToString(CultureInfo.InvariantCulture),
                string.Join('.', s.XipList.Select(x => x.ToString(CultureInfo.InvariantCulture))))));
        }

        if (txIds.Count > 0)
        {
            token.Append("|t=").AppendJoin('.', txIds.Select(t => t.ToString(CultureInfo.InvariantCulture)));
        }

        return token.ToString();
    }

    /// <summary>Parses a token; anything malformed is rejected so the source resyncs from scratch.</summary>
    public static bool TryParse(string? token, out string handle, out Offset offset) =>
        TryParse(token, out handle, out offset, out _, out _);

    /// <inheritdoc cref="TryParse(string?, out string, out Offset)"/>
    public static bool TryParse(
        string? token,
        out string handle,
        out Offset offset,
        out IReadOnlyList<SnapshotMetadata> snapshots,
        out IReadOnlyList<ulong> txIds)
    {
        handle = string.Empty;
        offset = Offset.Initial;
        snapshots = [];
        txIds = [];
        if (token is null || !token.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return false;
        }

        var sections = token[Prefix.Length..].Split('|');
        var body = sections[0].AsSpan();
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
            foreach (var section in sections.Skip(1))
            {
                if (section.StartsWith("s=", StringComparison.Ordinal) && snapshots.Count == 0)
                {
                    snapshots = section[2..].Split(';').Select(ParseSnapshot).ToList();
                }
                else if (section.StartsWith("t=", StringComparison.Ordinal) && txIds.Count == 0)
                {
                    txIds = section[2..].Split('.').Select(ParseU64).ToList();
                }
                else
                {
                    return false;
                }
            }

            return true;
        }
        catch (Exception ex) when (ex is UriFormatException or FormatException or OverflowException)
        {
            return false;
        }
    }

    private static SnapshotMetadata ParseSnapshot(string text)
    {
        var fields = text.Split(',');
        if (fields.Length != 5)
        {
            throw new FormatException("A snapshot has five fields.");
        }

        return new SnapshotMetadata(
            long.Parse(fields[0], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture),
            Uri.UnescapeDataString(fields[1]),
            ParseU64(fields[2]),
            ParseU64(fields[3]),
            fields[4].Length == 0 ? [] : fields[4].Split('.').Select(ParseU64).ToList());
    }

    private static ulong ParseU64(string text) => ulong.Parse(text, NumberStyles.None, CultureInfo.InvariantCulture);
}
