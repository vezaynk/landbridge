using LiveSet.Postgrest;

namespace LiveSet.Supabase;

/// <summary>Supabase refused a request, a write or a live subscription.</summary>
public sealed class SupabaseException : PostgrestException
{
    /// <summary>Creates the exception with a message.</summary>
    public SupabaseException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with a message and the error that caused it.</summary>
    public SupabaseException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }

    internal SupabaseException(PostgrestError error)
        : base(error)
    {
    }
}
