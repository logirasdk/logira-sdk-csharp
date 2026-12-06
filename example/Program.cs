using Logira;

var apiKey = Environment.GetEnvironmentVariable("LGR_API_KEY")
    ?? throw new InvalidOperationException(
        "Set the LGR_API_KEY environment variable to your sandbox or live API key before running.");

await using var logger = new Logger(new LoggerConfig
{
    ApiKey      = apiKey,
    Service     = "my-service",
    Environment = "production",
    BatchSize   = 20,
});

logger.Info("Server started", new Dictionary<string, object?> { ["port"] = 3000 });
logger.Warn("High memory usage", new Dictionary<string, object?> { ["mb"] = 512 });
logger.Error("Unhandled exception", new Dictionary<string, object?> { ["code"] = "ERR_001" });
logger.Debug("Cache miss", new Dictionary<string, object?> { ["key"] = "user:42" });
logger.Custom("trace", "DB query", new Dictionary<string, object?> { ["ms"] = 14 }, traceId: "req-abc");

// Logger flushes remaining entries automatically on disposal.
