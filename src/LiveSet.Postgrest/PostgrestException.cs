using System.Net;

namespace LiveSet.Postgrest;

/// <summary>PostgREST refused a request, or a write had no effect.</summary>
public class PostgrestException : Exception
{
    /// <summary>Creates the exception with a message.</summary>
    public PostgrestException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with a message and the error that caused it.</summary>
    public PostgrestException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }

    internal PostgrestException(PostgrestError error)
        : base(error.Message)
    {
        StatusCode = error.StatusCode;
        Code = error.Code;
        Details = error.Details;
        IsTransient = error.IsTransient;
    }

    /// <summary>The HTTP status, when the API answered with an error.</summary>
    public HttpStatusCode? StatusCode { get; init; }

    /// <summary>The PostgREST (<c>PGRST…</c>) or Postgres error code (<c>23505</c> is a duplicate key), when there is one.</summary>
    public string? Code { get; init; }

    /// <summary>
    /// The server's details. They can quote column values, so they are not part of <see cref="Exception.Message"/>, which
    /// ends up in logs.
    /// </summary>
    public string? Details { get; init; }

    /// <summary>Whether the same request can succeed later without a change to it or to the database.</summary>
    internal bool IsTransient { get; }
}
