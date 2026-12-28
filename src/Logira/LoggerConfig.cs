namespace Logira;

/// <summary>
/// Configuration for a <see cref="Logger"/> instance.
/// </summary>
public sealed class LoggerConfig
{
    /// <summary>
    /// API key used to authenticate log ingestion requests.
    /// Must match the format <c>lgr_sandbox_{64 hex}</c> or <c>lgr_live_{64 hex}</c>.
    /// Live keys require an <c>https://</c> endpoint.
    /// </summary>
    public required string ApiKey { get; init; }

    /// <summary>
    /// Base URL of the Logira ingest API. Defaults to the production endpoint.
    /// Use <c>http://localhost:3000</c> for local development only.
    /// </summary>
    public string Endpoint { get; init; } = "https://api.logirasdk.com";

    /// <summary>
    /// Number of log entries to accumulate before an eager flush is triggered.
    /// Must be between 1 and 100. Defaults to 20.
    /// </summary>
    public int BatchSize { get; init; } = 20;

    /// <summary>
    /// How often the background timer flushes the queue. Defaults to 5 seconds.
    /// </summary>
    public TimeSpan FlushInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Service name stamped on every log entry produced by this logger instance.
    /// </summary>
    public string? Service { get; init; }

    /// <summary>
    /// Environment label (e.g. <c>"production"</c>, <c>"staging"</c>) stamped on every
    /// log entry. Falls back to the <c>APP_ENV</c> environment variable when not set.
    /// </summary>
    public string? Environment { get; init; }

    /// <summary>
    /// Maximum number of log entries held in the in-memory queue at any one time.
    /// When the queue is full, incoming entries are silently dropped until a flush
    /// reduces the depth below this cap. <c>null</c> (default) means unlimited.
    /// Must be greater than zero when set.
    /// </summary>
    public int? MaxQueueSize { get; init; }
}
