// Sends 80 test log entries across 4 services.
// Usage: dotnet run --project scripts/ConsumeTest
// Set LGR_API_KEY to a sandbox key (lgr_sandbox_...) before running.

using Logira;

var apiKey = Environment.GetEnvironmentVariable("LGR_API_KEY")
    ?? throw new InvalidOperationException(
        "Set the LGR_API_KEY environment variable to a sandbox API key before running.");

var services = new[] { "auth-service", "billing-service", "api-gateway", "worker" };

await using var logger = new Logger(new LoggerConfig
{
    ApiKey        = apiKey,
    BatchSize     = 20,
    FlushInterval = TimeSpan.FromSeconds(2),
    Service       = "consume-test",
    Environment   = "sandbox"
});

for (int i = 0; i < 80; i++)
{
    var service  = services[i % services.Length];
    var level    = (i % 5) switch { 0 => "error", 1 => "warn", _ => "info" };
    var metadata = new Dictionary<string, object?>
    {
        ["index"]   = i,
        ["service"] = service
    };

    logger.Custom(level, $"[{service}] test log entry {i + 1}/80", metadata, traceId: $"trace-{i:D4}");

    if ((i + 1) % 20 == 0)
        Console.WriteLine($"Enqueued {i + 1}/80 entries...");
}

Console.WriteLine("Flushing remaining entries on dispose...");
// DisposeAsync is called by await using above — final flush happens here.
