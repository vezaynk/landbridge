using System.Buffers.Text;
using System.Text;
using System.Text.Json;
using LiveSet.Postgrest;

namespace LiveSet.Supabase;

/// <summary>An access token and what decides which rows it may read.</summary>
internal sealed class SupabaseToken
{
    // These change on every refresh and grant nothing.
    private static readonly HashSet<string> Volatile = ["iat", "exp", "nbf", "jti"];

    private SupabaseToken(string? value, string subject, string claims)
    {
        Value = value;
        Subject = subject;
        Claims = claims;
        Sequence = PostgrestClock.Next();
    }

    public static SupabaseToken Anonymous { get; } = new(null, "anonymous", string.Empty);

    /// <summary>Later tokens have a higher number.</summary>
    public long Sequence { get; }

    /// <summary>The JWT, or null to act as the API key's role.</summary>
    public string? Value { get; }

    /// <summary>Who the token is for. Rows read as one subject are never kept for another.</summary>
    public string Subject { get; }

    /// <summary>Every claim a policy could read, so a refresh that grants something new can be told from one that doesn't.</summary>
    public string Claims { get; }

    public static SupabaseToken Create(string? token)
    {
        if (string.IsNullOrEmpty(token))
        {
            return new SupabaseToken(null, Anonymous.Subject, string.Empty);
        }

        try
        {
            var parts = token.Split('.');
            if (parts.Length == 3)
            {
                using var payload = JsonDocument.Parse(Base64Url.DecodeFromChars(parts[1]));
                string? subject = null, role = null, issuer = null;
                var claims = new StringBuilder();
                foreach (var claim in payload.RootElement.EnumerateObject().OrderBy(static c => c.Name, StringComparer.Ordinal))
                {
                    switch (claim.Name)
                    {
                        case "sub": subject = claim.Value.GetRawText(); break;
                        case "role": role = claim.Value.GetRawText(); break;
                        case "iss": issuer = claim.Value.GetRawText(); break;
                    }

                    if (!Volatile.Contains(claim.Name))
                    {
                        claims.Append(claim.Name).Append('=').Append(claim.Value.GetRawText()).Append('\n');
                    }
                }

                if (subject is not null)
                {
                    return new SupabaseToken(token, $"{issuer}\n{subject}\n{role}", claims.ToString());
                }
            }
        }
        catch (Exception ex) when (ex is FormatException or JsonException or InvalidOperationException)
        {
        }

        // It doesn't say who it is for, so any other token has to be treated as another user's.
        return new SupabaseToken(token, token, token);
    }
}
