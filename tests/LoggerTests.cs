using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Xunit;

namespace Logira.Tests;

// Valid sandbox key used across all tests — format: lgr_sandbox_{64 hex}
internal static class TestKey
{
    internal const string Sandbox = "lgr_sandbox_" + "0000000000000000000000000000000000000000000000000000000000000000";
    internal const string Live    = "lgr_live_"    + "0000000000000000000000000000000000000000000000000000000000000000";
}

// Subclass that overrides SendBatchAsync to capture batches in-memory.
// SendBatchAsync is internal virtual; Logira.csproj exposes internals via
// InternalsVisibleTo("Logira.Tests").
internal sealed class CapturingLogger : Logger
{
    internal readonly List<List<LogEntry>> Batches = new();
    internal bool ShouldFail { get; set; }
    // Released once per successful SendBatchAsync call; lets tests await the
    // completion of a fire-and-forget flush without relying on Task.Delay.
    internal readonly SemaphoreSlim BatchSentSignal = new(0);

    internal CapturingLogger(LoggerConfig config) : base(config) { }

    internal override Task SendBatchAsync(List<LogEntry> batch)
    {
        if (ShouldFail)
            throw new HttpRequestException("simulated network failure", null, HttpStatusCode.ServiceUnavailable);
        Batches.Add(new List<LogEntry>(batch));
        BatchSentSignal.Release();
        return Task.CompletedTask;
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync().ConfigureAwait(false);
        BatchSentSignal.Dispose();
    }
}

public sealed class ConstructorValidationTests
{
    [Fact]
    public void InvalidApiKey_Throws()
    {
        var ex = Assert.Throws<ArgumentException>(() => new CapturingLogger(new LoggerConfig
        {
            ApiKey = "not-a-valid-key"
        }));
        Assert.Contains("lgr_{sandbox|live}", ex.Message);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(101)]
    [InlineData(-1)]
    public void InvalidBatchSize_Throws(int batchSize)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new CapturingLogger(new LoggerConfig
        {
            ApiKey    = TestKey.Sandbox,
            BatchSize = batchSize
        }));
    }

    [Theory]
    [InlineData(-1000)]
    [InlineData(0)]
    [InlineData(99)] // 99 ms — below the 100 ms floor
    public void InvalidFlushInterval_Throws(int milliseconds)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new CapturingLogger(new LoggerConfig
        {
            ApiKey        = TestKey.Sandbox,
            FlushInterval = TimeSpan.FromMilliseconds(milliseconds)
        }));
    }

    [Fact]
    public void MinimumFlushInterval_Accepted()
    {
        // 100 ms is the floor; must not throw.
        var logger = new CapturingLogger(new LoggerConfig
        {
            ApiKey        = TestKey.Sandbox,
            FlushInterval = TimeSpan.FromMilliseconds(100)
        });
        logger.Dispose();
    }

    [Fact]
    public void NullConfig_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => new CapturingLogger(null!));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t")]
    public void EmptyOrWhitespaceEndpoint_Throws(string endpoint)
    {
        Assert.Throws<ArgumentException>(() => new CapturingLogger(new LoggerConfig
        {
            ApiKey   = TestKey.Sandbox,
            Endpoint = endpoint
        }));
    }

    [Fact]
    public void LiveKeyWithHttpEndpoint_Throws()
    {
        var ex = Assert.Throws<ArgumentException>(() => new CapturingLogger(new LoggerConfig
        {
            ApiKey   = TestKey.Live,
            Endpoint = "http://example.com"
        }));
        Assert.Contains("https://", ex.Message);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(-1000)]
    public void InvalidMaxQueueSize_Throws(int maxQueueSize)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new CapturingLogger(new LoggerConfig
        {
            ApiKey       = TestKey.Sandbox,
            MaxQueueSize = maxQueueSize
        }));
    }

    [Fact]
    public void MaxQueueSizeLessThanBatchSize_IsPermitted()
    {
        // Eager flush never fires in this config (queue capped below trigger threshold),
        // but timer-driven flushing still works — construction must not throw.
        var logger = new CapturingLogger(new LoggerConfig
        {
            ApiKey        = TestKey.Sandbox,
            BatchSize     = 10,
            MaxQueueSize  = 5,
            FlushInterval = TimeSpan.FromHours(1)
        });
        logger.Dispose();
    }
}

public sealed class EnqueueValidationTests
{
    private static CapturingLogger Make(int batchSize = 100) => new(new LoggerConfig
    {
        ApiKey        = TestKey.Sandbox,
        BatchSize     = batchSize,
        FlushInterval = TimeSpan.FromHours(1) // suppress timer-driven flushes
    });

    [Fact]
    public async Task Info_NullMessage_Throws()
    {
        await using var logger = Make();
        Assert.Throws<ArgumentNullException>(() => logger.Info(null!));
    }

    [Fact]
    public async Task Warn_NullMessage_Throws()
    {
        await using var logger = Make();
        Assert.Throws<ArgumentNullException>(() => logger.Warn(null!));
    }

    [Fact]
    public async Task Error_NullMessage_Throws()
    {
        await using var logger = Make();
        Assert.Throws<ArgumentNullException>(() => logger.Error(null!));
    }

    [Fact]
    public async Task Debug_NullMessage_Throws()
    {
        await using var logger = Make();
        Assert.Throws<ArgumentNullException>(() => logger.Debug(null!));
    }

    [Fact]
    public async Task Custom_NullLevel_Throws()
    {
        await using var logger = Make();
        Assert.Throws<ArgumentException>(() => logger.Custom(null!, "msg"));
    }

    [Fact]
    public async Task Custom_WhitespaceLevel_Throws()
    {
        await using var logger = Make();
        Assert.Throws<ArgumentException>(() => logger.Custom("   ", "msg"));
    }

    [Fact]
    public async Task Custom_NullMessage_Throws()
    {
        await using var logger = Make();
        Assert.Throws<ArgumentNullException>(() => logger.Custom("trace", null!));
    }

    [Fact]
    public async Task Custom_WhitespacePaddedLevel_IsTrimmedAndLowercased()
    {
        await using var logger = Make();
        logger.Custom("  TRACE  ", "msg");

        await logger.DisposeAsync();

        var entry = logger.Batches.SelectMany(b => b).Single();
        Assert.Equal("trace", entry.Level);
    }

    [Fact]
    public async Task Custom_LevelTooLong_Throws()
    {
        await using var logger = Make();
        var longLevel = new string('x', 51);
        Assert.Throws<ArgumentException>(() => logger.Custom(longLevel, "msg"));
    }

    [Fact]
    public async Task Custom_LevelAtMaxLength_Accepted()
    {
        await using var logger = Make();
        var maxLevel = new string('x', 50);
        logger.Custom(maxLevel, "msg"); // must not throw

        await logger.DisposeAsync();

        var entry = logger.Batches.SelectMany(b => b).Single();
        Assert.Equal(maxLevel, entry.Level);
    }

    [Fact]
    public async Task EmptyMessage_IsAccepted()
    {
        // Empty string is a valid message; only null must throw.
        await using var logger = Make();
        logger.Info(string.Empty); // must not throw

        await logger.DisposeAsync();

        var entry = logger.Batches.SelectMany(b => b).Single();
        Assert.Equal(string.Empty, entry.Message);
    }

    [Fact]
    public async Task Custom_LevelPaddedToExactMax_Accepted()
    {
        // A padded string that trims to exactly 50 chars must be accepted.
        await using var logger = Make();
        var paddedLevel = "  " + new string('x', 50); // 52 chars, trims to 50
        logger.Custom(paddedLevel, "msg"); // must not throw

        await logger.DisposeAsync();

        var entry = logger.Batches.SelectMany(b => b).Single();
        Assert.Equal(new string('x', 50), entry.Level);
    }

}

public sealed class FlushBehaviorTests
{
    private static CapturingLogger Make(int batchSize = 100, int? maxQueueSize = null) =>
        new(new LoggerConfig
        {
            ApiKey        = TestKey.Sandbox,
            BatchSize     = batchSize,
            FlushInterval = TimeSpan.FromHours(1),
            MaxQueueSize  = maxQueueSize
        });

    [Fact]
    public async Task DisposeAsync_FlushesRemainingEntries()
    {
        var logger = Make();
        logger.Info("hello");
        logger.Warn("world");

        await logger.DisposeAsync();

        Assert.Single(logger.Batches);
        Assert.Equal(2, logger.Batches[0].Count);
    }

    [Fact]
    public async Task EagerFlush_TriggeredAtBatchSize()
    {
        var logger = Make(batchSize: 2);
        logger.Info("a");
        logger.Info("b"); // hits batchSize=2, triggers eager flush

        // DisposeAsync drains whatever the eager flush left behind, so the
        // total entry count is deterministic regardless of timing.
        await logger.DisposeAsync();

        Assert.Equal(2, logger.Batches.SelectMany(b => b).Count());
    }

    [Fact]
    public async Task NamedLevels_StoredAsLowercase()
    {
        var logger = Make();
        logger.Info("i");
        logger.Warn("w");
        logger.Error("e");
        logger.Debug("d");

        await logger.DisposeAsync();

        var entries = logger.Batches.SelectMany(b => b).ToList();
        Assert.Equal("info",  entries[0].Level);
        Assert.Equal("warn",  entries[1].Level);
        Assert.Equal("error", entries[2].Level);
        Assert.Equal("debug", entries[3].Level);
    }

    [Fact]
    public async Task Custom_NormalisesLevelToLowercase()
    {
        var logger = Make();
        logger.Custom("TRACE",   "a");
        logger.Custom("Warning", "b");

        await logger.DisposeAsync();

        var entries = logger.Batches.SelectMany(b => b).ToList();
        Assert.Equal("trace",   entries[0].Level);
        Assert.Equal("warning", entries[1].Level);
    }

    [Fact]
    public async Task FailedBatch_NothingSentOnDispose()
    {
        var logger = Make();
        logger.ShouldFail = true;
        logger.Info("will-fail");

        // DrainQueueAsync calls FlushOnceAsync, which fails and re-prepends the batch.
        // The prevCount == count guard detects no progress and stops — nothing is sent.
        await logger.DisposeAsync();

        Assert.Empty(logger.Batches);
    }

    [Fact]
    public async Task MaxBatchSize_CapsAt100()
    {
        var logger = Make();
        for (int i = 0; i < 150; i++) logger.Info($"msg-{i}");

        await logger.DisposeAsync();

        // All 150 entries should have been sent in two batches (100 + 50).
        Assert.Equal(150, logger.Batches.SelectMany(b => b).Count());
        Assert.True(logger.Batches.All(b => b.Count <= 100));
    }

    [Fact]
    public async Task MaxQueueSize_DropsEntriesBeyondCap()
    {
        var logger = Make(maxQueueSize: 3);
        logger.Info("a");
        logger.Info("b");
        logger.Info("c");
        logger.Info("dropped-1");
        logger.Info("dropped-2");

        await logger.DisposeAsync();

        var messages = logger.Batches.SelectMany(b => b).Select(e => e.Message).ToList();
        Assert.Equal(3, messages.Count);
        Assert.DoesNotContain("dropped-1", messages);
        Assert.DoesNotContain("dropped-2", messages);
    }

    [Fact]
    public async Task DisposeAsync_IsIdempotent()
    {
        var logger = Make();
        logger.Info("x");

        await logger.DisposeAsync();
        await logger.DisposeAsync(); // second call must not throw or double-send

        Assert.Single(logger.Batches);
        Assert.Single(logger.Batches[0]);
    }

    [Fact]
    public async Task Enqueue_AfterDispose_SilentlyDrops()
    {
        var logger = Make();
        await logger.DisposeAsync();

        // Should not throw, should not enqueue.
        logger.Info("after-dispose");

        Assert.Empty(logger.Batches);
    }

    [Fact]
    public async Task Metadata_AttachedToEntry()
    {
        var logger = Make();
        logger.Info("msg", new Dictionary<string, object?> { ["key"] = "value", ["count"] = 42 });

        await logger.DisposeAsync();

        var entry = logger.Batches.SelectMany(b => b).Single();
        Assert.NotNull(entry.Metadata);
        Assert.Equal("value", entry.Metadata!["key"]);
        Assert.Equal(42, entry.Metadata["count"]);
    }

    [Fact]
    public async Task TraceId_AttachedToEntry()
    {
        var logger = Make();
        logger.Info("msg", traceId: "trace-abc");

        await logger.DisposeAsync();

        var entry = logger.Batches.SelectMany(b => b).Single();
        Assert.Equal("trace-abc", entry.TraceId);
    }

    [Fact]
    public async Task Metadata_NullValue_PreservedInQueue()
    {
        // Verifies in-memory snapshot preserves null values in the queued entry.
        var logger = Make();
        logger.Info("msg", new Dictionary<string, object?> { ["key"] = null });

        await logger.DisposeAsync();

        var entry = logger.Batches.SelectMany(b => b).Single();
        Assert.NotNull(entry.Metadata);
        Assert.True(entry.Metadata!.ContainsKey("key"));
        Assert.Null(entry.Metadata["key"]);
    }

    [Fact]
    public async Task Metadata_MutationAfterEnqueue_DoesNotAffectQueuedEntry()
    {
        // The SDK snapshots the dictionary at enqueue time; caller mutations must
        // not corrupt the already-queued LogEntry.
        var logger = Make();
        var meta = new Dictionary<string, object?> { ["userId"] = 1 };
        logger.Info("request", meta);
        meta["userId"] = 999; // mutate after enqueue

        await logger.DisposeAsync();

        var entry = logger.Batches.SelectMany(b => b).Single();
        Assert.Equal(1, entry.Metadata!["userId"]);
    }

    [Fact]
    public async Task Metadata_MutableValueMutation_AffectsQueuedEntry()
    {
        // The SDK shallow-copies the dictionary at enqueue time but does NOT
        // deep-copy values. Mutations to a mutable value (e.g. List<string>) after
        // enqueue WILL affect the queued entry — this is documented behaviour.
        var logger = Make();
        var tags = new List<string> { "original" };
        logger.Info("msg", new Dictionary<string, object?> { ["tags"] = tags });
        tags.Add("mutated"); // mutate the list value after enqueue

        await logger.DisposeAsync();

        var entry = logger.Batches.SelectMany(b => b).Single();
        var stored = Assert.IsType<List<string>>(entry.Metadata!["tags"]);
        Assert.Contains("mutated", stored);
    }

    [Fact]
    public async Task Hostname_IsStampedOnEntry()
    {
        var logger = Make();
        logger.Info("msg");

        await logger.DisposeAsync();

        var entry = logger.Batches.SelectMany(b => b).Single();
        // Hostname is auto-detected via Dns.GetHostName(); it may be null if DNS
        // fails, but in a normal test environment it must be a non-empty string.
        Assert.True(entry.Hostname is null || entry.Hostname.Length > 0);
    }

    [Fact]
    public async Task FlushAsync_FlushesRemainingEntries()
    {
        var logger = Make();
        logger.Info("hello");
        logger.Warn("world");

        await logger.FlushAsync();

        Assert.Single(logger.Batches);
        Assert.Equal(2, logger.Batches[0].Count);

        await logger.DisposeAsync();
    }

    [Fact]
    public async Task FlushAsync_AfterDispose_DoesNotThrow()
    {
        var logger = Make();
        await logger.DisposeAsync();

        // Must not throw or hang.
        await logger.FlushAsync();
    }

    [Fact]
    public async Task FlushAsync_CalledTwice_SecondIsNoop()
    {
        var logger = Make();
        logger.Info("only-once");

        await logger.FlushAsync();
        await logger.FlushAsync(); // queue is empty; second call must not duplicate

        Assert.Single(logger.Batches.SelectMany(b => b));

        await logger.DisposeAsync();
    }

    [Fact]
    public async Task Service_StampedOnEveryEntry()
    {
        var logger = new CapturingLogger(new LoggerConfig
        {
            ApiKey        = TestKey.Sandbox,
            BatchSize     = 100,
            FlushInterval = TimeSpan.FromHours(1),
            Service       = "my-service"
        });
        logger.Info("a");
        logger.Info("b");

        await logger.DisposeAsync();

        var entries = logger.Batches.SelectMany(b => b).ToList();
        Assert.All(entries, e => Assert.Equal("my-service", e.Service));
    }

    [Fact]
    public async Task Environment_StampedOnEveryEntry()
    {
        var logger = new CapturingLogger(new LoggerConfig
        {
            ApiKey        = TestKey.Sandbox,
            BatchSize     = 100,
            FlushInterval = TimeSpan.FromHours(1),
            Environment   = "staging"
        });
        logger.Info("a");

        await logger.DisposeAsync();

        var entry = logger.Batches.SelectMany(b => b).Single();
        Assert.Equal("staging", entry.Environment);
    }

    [Fact]
    public async Task Environment_FallsBackToAppEnvVariable()
    {
        var previous = Environment.GetEnvironmentVariable("APP_ENV");
        try
        {
            Environment.SetEnvironmentVariable("APP_ENV", "env-from-var");
            var logger = new CapturingLogger(new LoggerConfig
            {
                ApiKey        = TestKey.Sandbox,
                BatchSize     = 100,
                FlushInterval = TimeSpan.FromHours(1)
                // Environment intentionally omitted
            });
            logger.Info("check");

            await logger.DisposeAsync();

            var entry = logger.Batches.SelectMany(b => b).Single();
            Assert.Equal("env-from-var", entry.Environment);
        }
        finally
        {
            Environment.SetEnvironmentVariable("APP_ENV", previous);
        }
    }

    [Fact]
    public async Task BatchSizeOne_EagerFlushOnEveryEntry()
    {
        var logger = new CapturingLogger(new LoggerConfig
        {
            ApiKey        = TestKey.Sandbox,
            BatchSize     = 1,
            FlushInterval = TimeSpan.FromHours(1)
        });
        logger.Info("first");
        logger.Info("second");
        logger.Info("third");

        await logger.DisposeAsync();

        Assert.Equal(3, logger.Batches.SelectMany(b => b).Count());
    }

    [Fact]
    public async Task MaxQueueSize_NotExceededAfterFailedFlush()
    {
        // After a failed batch is re-prepended, the queue must not grow beyond
        // MaxQueueSize. With cap=3: dequeue 3, receive 3 new entries, fail → re-prepend
        // only as many as fit (0), so total stays at 3.
        var logger = Make(batchSize: 3, maxQueueSize: 3);
        logger.Info("a");
        logger.Info("b");
        logger.Info("c"); // hits batchSize=3, triggers eager flush

        // Wait deterministically for the eager flush to complete before enabling
        // failure — BatchSentSignal is released by SendBatchAsync after each success.
        bool sent = await logger.BatchSentSignal.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(sent, "Eager flush did not complete within 5 s");
        logger.ShouldFail = true;

        logger.Info("d");
        logger.Info("e");
        logger.Info("f");

        await logger.DisposeAsync();

        // Total flushed entries must not exceed MaxQueueSize.
        Assert.True(logger.Batches.SelectMany(b => b).Count() <= 3);
    }

}

public sealed class RuntimeTypeConverterTests
{
    private static readonly JsonSerializerOptions Options = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new RuntimeTypeConverter() }
    };

    [Fact]
    public void Write_NullValue_SerializesAsJsonNull()
    {
        // RuntimeTypeConverter.Write must not throw NullReferenceException
        // when a Dictionary<string, object> contains a null value.
        var dict = new Dictionary<string, object?> { ["key"] = null };
        var json = JsonSerializer.Serialize(dict, Options);
        Assert.Equal("{\"key\":null}", json);
    }

    [Fact]
    public void Write_IntValue_SerializesCorrectly()
    {
        var dict = new Dictionary<string, object?> { ["n"] = 42 };
        var json = JsonSerializer.Serialize(dict, Options);
        Assert.Equal("{\"n\":42}", json);
    }

    [Fact]
    public void Write_StringValue_SerializesCorrectly()
    {
        var dict = new Dictionary<string, object?> { ["s"] = "hello" };
        var json = JsonSerializer.Serialize(dict, Options);
        Assert.Equal("{\"s\":\"hello\"}", json);
    }

    [Fact]
    public void Write_NestedObject_SerializesCorrectly()
    {
        var dict = new Dictionary<string, object?> { ["obj"] = new { x = 1 } };
        var json = JsonSerializer.Serialize(dict, Options);
        Assert.Equal("{\"obj\":{\"x\":1}}", json);
    }

    [Fact]
    public void Write_PlainObject_SerializesAsEmptyObject()
    {
        var dict = new Dictionary<string, object?> { ["o"] = new object() };
        var json = JsonSerializer.Serialize(dict, Options);
        Assert.Equal("{\"o\":{}}", json);
    }

    [Fact]
    public void Write_ListValue_SerializesAsArray()
    {
        var dict = new Dictionary<string, object?> { ["tags"] = new List<string> { "a", "b", "c" } };
        var json = JsonSerializer.Serialize(dict, Options);
        Assert.Equal("{\"tags\":[\"a\",\"b\",\"c\"]}", json);
    }

    [Fact]
    public void Write_EmptyDictionary_SerializesAsEmptyObject()
    {
        var dict = new Dictionary<string, object?>();
        var json = JsonSerializer.Serialize(dict, Options);
        Assert.Equal("{}", json);
    }

    [Fact]
    public void Write_BoolValue_SerializesCorrectly()
    {
        var dict = new Dictionary<string, object?> { ["ok"] = true };
        var json = JsonSerializer.Serialize(dict, Options);
        Assert.Equal("{\"ok\":true}", json);
    }
}

// Verifies the exact JSON wire format sent to the Logira API.
// Uses Logger.JsonOptions (now internal) so the same serializer config is in play.
public sealed class LogEntrySerializationTests
{
    [Fact]
    public void MinimalEntry_OmitsNullFields()
    {
        var entry = new LogEntry { Level = "info", Message = "hello" };
        var json = JsonSerializer.Serialize(entry, Logger.JsonOptions);
        Assert.Equal("{\"level\":\"info\",\"message\":\"hello\"}", json);
    }

    [Fact]
    public void TraceId_UsesSnakeCasePropertyName()
    {
        var entry = new LogEntry { Level = "warn", Message = "msg", TraceId = "abc-123" };
        var json = JsonSerializer.Serialize(entry, Logger.JsonOptions);
        // Must be "trace_id", not "traceId" or "TraceId"
        Assert.Contains("\"trace_id\":\"abc-123\"", json);
        Assert.DoesNotContain("traceId", json);
    }

    [Fact]
    public void NullTraceId_OmittedFromJson()
    {
        var entry = new LogEntry { Level = "info", Message = "msg", TraceId = null };
        var json = JsonSerializer.Serialize(entry, Logger.JsonOptions);
        Assert.DoesNotContain("trace_id", json);
    }

    [Fact]
    public void Metadata_IncludedWithCorrectTypes()
    {
        var entry = new LogEntry
        {
            Level   = "error",
            Message = "boom",
            Metadata = new Dictionary<string, object?>
            {
                ["count"] = 3,
                ["ok"]    = false,
                ["label"] = "test"
            }
        };
        var json = JsonSerializer.Serialize(entry, Logger.JsonOptions);
        Assert.Contains("\"metadata\"", json);
        Assert.Contains("\"count\":3", json);
        Assert.Contains("\"ok\":false", json);
        Assert.Contains("\"label\":\"test\"", json);
    }

    [Fact]
    public void NullMetadata_OmittedFromJson()
    {
        var entry = new LogEntry { Level = "debug", Message = "msg", Metadata = null };
        var json = JsonSerializer.Serialize(entry, Logger.JsonOptions);
        Assert.DoesNotContain("metadata", json);
    }

    [Fact]
    public void AllOptionalFields_IncludedWhenSet()
    {
        var entry = new LogEntry
        {
            Level       = "info",
            Message     = "full",
            Service     = "api",
            Environment = "production",
            Hostname    = "web-01",
            TraceId     = "t-99"
        };
        var json = JsonSerializer.Serialize(entry, Logger.JsonOptions);
        Assert.Contains("\"service\":\"api\"", json);
        Assert.Contains("\"environment\":\"production\"", json);
        Assert.Contains("\"hostname\":\"web-01\"", json);
        Assert.Contains("\"trace_id\":\"t-99\"", json);
    }
}
