namespace FluxKnowledge.Application.Sources;

/// <summary>A safe provider failure category; diagnostic detail stays in the inner exception.</summary>
public sealed class SourceDeletionFailureException(string reasonCode, Exception innerException)
    : Exception("Source deletion could not complete its current cleanup unit.", innerException)
{
    public const string SqlTimeout = "source-delete-sql-timeout";
    public const string SqlDeadlock = "source-delete-sql-deadlock";

    public string ReasonCode { get; } = reasonCode;

    public static string? GetTransientSqlReason(int errorNumber) => errorNumber switch
    {
        -2 => SqlTimeout,
        1205 => SqlDeadlock,
        _ => null
    };

    public static bool IsTransientSqlReason(string reasonCode) => reasonCode is SqlTimeout or SqlDeadlock;
}
