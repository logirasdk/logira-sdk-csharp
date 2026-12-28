# CLAUDE.md — logira-sdk-csharp

C#/.NET client library for the Logira logging API.

## Package

- NuGet: `logira-sdk-csharp`
- Namespace: `Logira`
- Target framework: .NET 6+
- Solution: `Logira.sln`

## Commands

```bash
dotnet build                                  # build all projects
dotnet test                                   # run xUnit tests
dotnet run --project scripts/ConsumeTest      # send 80 test logs across 4 services
dotnet pack src/Logira --configuration Release  # build NuGet package
dotnet nuget push src/Logira/bin/Release/logira-sdk-csharp.0.1.0.nupkg \
  --api-key <NUGET_API_KEY> \
  --source https://api.nuget.org/v3/index.json  # publish to NuGet
```

## Publishing

- Published to NuGet as `logira-sdk-csharp`
- CI workflow at `.github/workflows/logira-sdk-csharp.yml` triggers on `v*` tags
- Requires `NUGET_API_KEY` GitHub secret (NuGet API key scoped to `logira-sdk-csharp`)
- To publish manually: run `dotnet nuget push` with the key above

## Structure

```
src/Logira/
  Logger.cs               # Logger class (IAsyncDisposable + IDisposable)
  LoggerConfig.cs         # config record
  LogEntry.cs             # internal log entry model
  LogLevel.cs             # enum: Info, Warn, Error, Debug + ToValue() extension
  RuntimeTypeConverter.cs # STJ converter for Dictionary<string, object?> metadata
  Polyfills.cs            # C# 11 required-member polyfills for .NET 6 SDK (#if !NET7_0_OR_GREATER)
  Logira.csproj           # InternalsVisibleTo("Logira.Tests")
scripts/ConsumeTest/
  Program.cs              # 80 logs across 4 services using sandbox key
tests/
  LoggerTests.cs          # xUnit tests using CapturingLogger subclass
example/
  Program.cs              # minimal usage example
```

## Architecture

- `Logger` implements both `IAsyncDisposable` and `IDisposable`; prefer `await using` in async code — `Dispose()` is a sync shim that runs `DisposeAsync` on the thread pool via `Task.Run`
- `System.Threading.Timer` drives periodic flushing; each tick calls `ScheduledFlushAsync` which drains the **entire** queue (not just one batch) via `DrainQueueAsync`
- Eager flush: `EnqueueCore` calls `FireAndForgetScheduledFlush` whenever `_queue.Count >= _batchSize`, so batches are sent before the timer fires when load is high
- `AppDomain.CurrentDomain.ProcessExit` and `Console.CancelKeyPress` both call `FlushOnShutdown`, which runs `DisposeAsync` with a 5-second budget
- `_lock` protects all queue reads and writes; the disposed-flag check (`Volatile.Read(ref _disposedFlag)`) lives **inside** the lock in `EnqueueCore` to close the TOCTOU race between flag-set and final drain
- `_flushSemaphore` (count=1) serialises all concurrent flush callers; `DisposeAsync` waits up to 15 s to acquire it before the final drain
- `SendBatchAsync` is `internal virtual` — tests subclass and override without hitting the network; `InternalsVisibleTo("Logira.Tests")` in `.csproj` exposes internals
- `DisposeAsync` is `virtual` — required so test subclasses (e.g. `CapturingLogger`) can override it to dispose their own resources (e.g. `BatchSentSignal`) after calling `base.DisposeAsync()`
- `JsonOptions` is `internal static` — the same `JsonSerializerOptions` instance is used by both `SendBatchAsync` and tests, so serialization tests verify the exact wire format without duplicating options
- HTTP via `System.Net.Http.HttpClient` with `x-api-key` request header — no external dependencies
- JSON via `System.Text.Json` with `[JsonPropertyName]` attributes; `RuntimeTypeConverter` serialises `Dictionary<string, object?>` values using their actual runtime type so nested objects, numbers, and lists are not erased to `{}`

## Public API

```csharp
// Construction
var logger = new Logger(LoggerConfig config, HttpClient? httpClient = null);

// Logging
logger.Info(string message, Dictionary<string, object?>? metadata = null, string? traceId = null);
logger.Warn(...);
logger.Error(...);
logger.Debug(...);
logger.Custom(string level, string message, ...); // arbitrary level string, trimmed then lowercased; max 50 chars

// On-demand flush — drains entire queue, waits for sends to complete
await logger.FlushAsync();

// Disposal — final drain, deregisters shutdown handlers
await logger.DisposeAsync();   // preferred
logger.Dispose();               // sync shim, blocks calling thread
```

## LoggerConfig validation rules

| Property | Rule |
|---|---|
| `ApiKey` | Must match `lgr_(sandbox\|live)_[0-9a-f]{64}` |
| `BatchSize` | 1–100 (default 20) |
| `FlushInterval` | ≥ 100 ms (default 5 s) |
| `Endpoint` | Non-null, non-whitespace (default `https://api.logirasdk.com`) |
| `MaxQueueSize` | > 0 when set, `null` = unlimited |
| live key + `http://` endpoint | Rejected — must use `https://` |
| `Custom` level | Non-null, non-whitespace, ≤ 50 chars after trimming |

## Gotchas

- `Logger` implements both `IAsyncDisposable` and `IDisposable` — always use `await using` or call `DisposeAsync()` explicitly to guarantee the final flush; `Dispose()` works but blocks the calling thread
- `InternalsVisibleTo("Logira.Tests")` must match the test assembly name exactly
- `FlushInterval` minimum is **100 ms** — values below this throw `ArgumentOutOfRangeException` at construction time
- `Endpoint` must be the **base URL without a `/v1` suffix** — the SDK appends `/v1/logs/batch` itself; passing `https://api.logirasdk.com/v1` would produce a double-prefixed path
- `Endpoint` with trailing slashes is normalised by `TrimEnd('/')` before use; whitespace-only values throw at construction (not at send time)
- Metadata dictionary is **shallow-copied** at enqueue time — mutations to the dictionary reference after `Info/Warn/etc` do not affect the queued entry, but mutations to mutable values inside the dictionary (e.g. a `List<string>`) do
- `ScheduledFlushAsync` calls `DrainQueueAsync` and drains the full queue per tick, not just one batch; a timer tick that finds the queue already being drained (semaphore held) is a no-op
- `DrainQueueAsync` exits when count reaches 0 or stops decreasing (network failure) — it does not retry with backoff; failed batches are re-prepended to the front of the queue for the next flush
- Failed batches respect `MaxQueueSize`: only as many entries as fit below the cap are re-prepended; excess tail entries are dropped rather than exceeding the documented cap
- `SendBatchAsync` posts to `{Endpoint}/v1/logs/batch` with `x-api-key` header; `EnsureSuccessStatusCode()` throws `HttpRequestException` on non-2xx, which `FlushOnceAsync` catches, logs to stderr, and re-prepends
- `DisposeAsync` is idempotent — calling it multiple times is safe and will not double-send
- `AppDomain.CurrentDomain.ProcessExit` and `Console.CancelKeyPress` are deregistered in `DisposeAsync`; failing to dispose a logger keeps it reachable until process exit (intentional: ensures final flush for leaked loggers)
- `Environment` on `LoggerConfig` falls back to the `APP_ENV` environment variable when not set; hostname is auto-detected via `Dns.GetHostName()` with silent fallback to `null` on `SocketException`, `PlatformNotSupportedException`, or `InvalidOperationException`
- `RuntimeTypeConverter` handles `null` metadata values explicitly (`HandleNull = true`) — omitting this causes STJ to skip the converter and write `null` before it can be intercepted
- `RuntimeTypeConverter.Read` is dead code for normal SDK use (the SDK never deserialises metadata); it exists to satisfy the abstract contract and returns `JsonElement` for round-trip fidelity
- `Custom` level strings are **trimmed then lowercased** — `" ERROR "` becomes `"error"`; strings over 50 characters throw `ArgumentException` at call time
- `MaxQueueSize < BatchSize` is allowed but logs a stderr warning at construction: the queue fills to `MaxQueueSize` before reaching the eager-flush threshold, so only timer-driven flushes fire
- Both `FlushOnceAsync` and `FireAndForgetScheduledFlush` truncate error/exception messages to 200 characters before writing to stderr — prevents large server error bodies or deep exception chains from flooding logs
- `DisposeAsync` timeout path (15 s semaphore budget) can race with a concurrently running `FlushAsync` that holds the semaphore: if the owned `HttpClient` is disposed before the in-flight request completes, the batch is re-prepended but never flushed — always set a finite `Timeout` on caller-supplied `HttpClient` (10 s recommended)
- Empty string `""` is a valid message — only `null` throws `ArgumentNullException`; all four named level methods and `Custom` follow this rule
- `Polyfills.cs` provides `RequiredMemberAttribute`, `CompilerFeatureRequiredAttribute`, and `SetsRequiredMembersAttribute` under `#if !NET7_0_OR_GREATER` — needed because the .NET 6 SDK does not inject these automatically for C# 11 `required` members; `<LangVersion>preview</LangVersion>` in the csproj opts in to C# 11 on the .NET 6 SDK
- Test subclasses that hold `IDisposable` fields (e.g. `SemaphoreSlim`) must override `DisposeAsync`, call `await base.DisposeAsync()`, then dispose their own fields — `CapturingLogger.BatchSentSignal` follows this pattern
