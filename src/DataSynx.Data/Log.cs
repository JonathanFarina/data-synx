using Microsoft.Extensions.Logging;

namespace DataSynx.Data;

/// <summary>Source-generated log messages (no secrets: versions and names only).</summary>
internal static partial class Log
{
    [LoggerMessage(EventId = 3001, Level = LogLevel.Information, Message = "Applying migration {Version} ({Name}).")]
    public static partial void ApplyingMigration(ILogger logger, int version, string name);

    [LoggerMessage(EventId = 3002, Level = LogLevel.Warning, Message = "Database schema is at version {DatabaseVersion}, ahead of this build ({CodeVersion}); continuing (expand/contract rolling deploy).")]
    public static partial void DatabaseAhead(ILogger logger, int databaseVersion, int codeVersion);

    [LoggerMessage(EventId = 3003, Level = LogLevel.Information, Message = "Database schema at version {Version} ({Applied} migrations applied).")]
    public static partial void SchemaReady(ILogger logger, int version, int applied);

    [LoggerMessage(EventId = 3101, Level = LogLevel.Information, Message = "Usage snapshot for {Day}: {Accounts} accounts.")]
    public static partial void UsageSnapshot(ILogger logger, DateOnly day, int accounts);

    [LoggerMessage(EventId = 3102, Level = LogLevel.Information, Message = "Purged {Rows} usage rows older than the retention period.")]
    public static partial void UsagePurged(ILogger logger, int rows);

    [LoggerMessage(EventId = 3103, Level = LogLevel.Error, Message = "Usage metering run failed; retrying at the next interval.")]
    public static partial void UsageRunFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 3104, Level = LogLevel.Warning, Message = "The daily reconcile corrected the usage counters of {Accounts} accounts.")]
    public static partial void UsageReconciled(ILogger logger, int accounts);

    [LoggerMessage(EventId = 3201, Level = LogLevel.Information, Message = "Retention sweep removed {Versions} expired versions and purged {Nodes} items from trash.")]
    public static partial void RetentionSwept(ILogger logger, int versions, int nodes);

    [LoggerMessage(EventId = 3202, Level = LogLevel.Error, Message = "Retention sweep failed; retrying at the next interval.")]
    public static partial void RetentionRunFailed(ILogger logger, Exception exception);
}
