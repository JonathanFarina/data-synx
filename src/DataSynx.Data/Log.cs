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
}
