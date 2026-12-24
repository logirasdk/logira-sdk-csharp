# Logira C# SDK

Official C#/.NET client library for the [Logira](https://logirasdk.com) logging platform.

## Requirements

- .NET 6 or later
- No external dependencies — uses `System.Net.Http` and `System.Text.Json` from the runtime

## Installation

**dotnet CLI**

```bash
dotnet add package Logira.Sdk
```

**NuGet Package Manager**

```
Install-Package Logira.Sdk
```

## Quick Start

```csharp
using Logira;

await using var logger = new Logger(new LoggerConfig
{
    ApiKey = "lgr_sandbox_your_key_here",
    Service = "my-api",
});

logger.Info("Server started");
logger.Warn("High memory usage", new Dictionary<string, object?> { ["used_mb"] = 850 });
logger.Error("Payment failed", new Dictionary<string, object?>
{
    ["order_id"] = "ord_123",
    ["reason"] = "card_declined",
}, traceId: "trace-abc-456");

await logger.FlushAsync();
```

Always use `await using` (or `await logger.DisposeAsync()`) so the SDK performs a final flush before your process exits.

## Configuration

Pass a `LoggerConfig` record to the constructor. All properties except `ApiKey` are optional.

| Property | Type | Default | Description |
|---|---|---|---|
| `ApiKey` | `string` | **required** | API key for the target project. Must match `lgr_(sandbox\|live)_[0-9a-f]{64}`. |
| `Service` | `string?` | `null` | Service name attached to every log entry. |
| `Environment` | `string?` | `APP_ENV` env var | Deployment environment (e.g. `"production"`, `"staging"`). Falls back to the `APP_ENV` environment variable when not set. |
| `Endpoint` | `string` | `https://api.logirasdk.com` | Base URL of the Logira API. Do not include a `/v1` suffix — the SDK appends it automatically. |
| `BatchSize` | `int` | `20` | Number of entries per batch (1–100). The queue flushes eagerly when this threshold is reached. |
| `FlushInterval` | `TimeSpan` | `5s` | How often the background timer drains the queue. Minimum `100ms`. |
| `MaxQueueSize` | `int?` | `null` | Maximum number of queued entries. `null` means unlimited. When the limit is reached, new entries are dropped. |

**Validation rules**

- `ApiKey` must match `lgr_(sandbox|live)_[0-9a-f]{64}` — an `ArgumentException` is thrown at construction if the key is invalid.
- Live keys (`lgr_live_`) require an `https://` endpoint. Using `http://` with a live key throws `ArgumentException`.
- `BatchSize` outside 1–100 throws `ArgumentOutOfRangeException`.
- `FlushInterval` below 100 ms throws `ArgumentOutOfRangeException`.

## Log Levels

| Method | Description |
|---|---|
| `Info(message, metadata?, traceId?)` | Informational messages |
| `Warn(message, metadata?, traceId?)` | Warnings |
| `Error(message, metadata?, traceId?)` | Errors |
| `Debug(message, metadata?, traceId?)` | Debug output |
| `Custom(level, message, metadata?, traceId?)` | Arbitrary level string (trimmed, lowercased, max 50 chars) |

All methods accept an optional `Dictionary<string, object?>` metadata payload and an optional `traceId` string.

```csharp
logger.Custom("trace", "DB query executed", new Dictionary<string, object?>
{
    ["table"] = "users",
    ["duration_ms"] = 12,
});
```

## Dependency Injection (ASP.NET Core)

Register the logger as a singleton so it is shared across requests and disposed cleanly on application shutdown.

```csharp
// Program.cs
using Logira;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSingleton(sp => new Logger(new LoggerConfig
{
    ApiKey = builder.Configuration["LOGIRA_API_KEY"]!,
    Service = "my-web-app",
    Environment = builder.Environment.EnvironmentName.ToLower(),
}));

var app = builder.Build();

// Ensure DisposeAsync is called on shutdown
app.Lifetime.ApplicationStopping.Register(() =>
{
    var logger = app.Services.GetRequiredService<Logger>();
    logger.DisposeAsync().AsTask().GetAwaiter().GetResult();
});
```

Inject into controllers or services as usual:

```csharp
public class OrdersController : ControllerBase
{
    private readonly Logger _logger;

    public OrdersController(Logger logger) => _logger = logger;

    [HttpPost]
    public IActionResult CreateOrder(CreateOrderRequest req)
    {
        _logger.Info("Order created", new Dictionary<string, object?> { ["order_id"] = req.Id });
        return Ok();
    }
}
```

## Batching and Flushing

Log entries are buffered in memory and sent in batches to `POST /v1/logs/batch`.

- **Eager flush** — the queue flushes automatically when the number of buffered entries reaches `BatchSize`.
- **Timer flush** — a background timer drains the full queue every `FlushInterval`.
- **Manual flush** — call `await logger.FlushAsync()` to drain the queue immediately and wait for all in-flight HTTP requests to complete.

If a batch fails (non-2xx response or network error), the entries are re-prepended to the front of the queue and retried on the next flush. When `MaxQueueSize` is set, only entries that fit below the cap are re-prepended; excess entries are dropped.

## Disposal

The `Logger` class implements `IAsyncDisposable` and `IDisposable`.

**Preferred — `await using`**

```csharp
await using var logger = new Logger(new LoggerConfig { ApiKey = "lgr_sandbox_..." });
// logger.DisposeAsync() is called automatically at end of scope
```

**Explicit async disposal**

```csharp
await logger.DisposeAsync();
```

**Sync disposal (blocks the calling thread)**

```csharp
logger.Dispose(); // avoid in async code — use DisposeAsync instead
```

Calling `DisposeAsync` more than once is safe and idempotent.

The SDK also registers `AppDomain.CurrentDomain.ProcessExit` and `Console.CancelKeyPress` handlers that perform a best-effort final flush on unexpected shutdown. These handlers are deregistered when the logger is disposed normally.

## Raw HTTP API

If you prefer to send logs without the SDK, POST directly to the ingest endpoint:

```bash
curl -X POST https://api.logirasdk.com/v1/logs/batch \
  -H "Content-Type: application/json" \
  -H "x-api-key: lgr_sandbox_your_key_here" \
  -d '{
    "logs": [
      {
        "level": "info",
        "message": "Hello from curl",
        "service": "my-service",
        "environment": "production"
      }
    ]
  }'
```

See the [API reference](https://logirasdk.com/api-reference) for the full log entry schema and error codes.
