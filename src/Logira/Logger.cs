using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Logira;

/// <summary>
/// Official .NET client for the Logira logging API.
/// Buffers log entries in memory and flushes them in batches over HTTP.
/// Implements both <see cref="IAsyncDisposable"/> and <see cref="IDisposable"/>; prefer <c>await using</c>.
/// </summary>
// Not sealed: internal virtual SendBatchAsync allows test subclasses to
// capture or simulate batches without hitting the network.
public class Logger : IAsyncDisposable, IDisposable
{
    private const int MaxBatchSize = 100;
    private const int MaxCustomLevelLength = 50;
    private static readonly Regex ApiKeyPattern =
        new(@"^lgr_(sandbox|live)_[0-9a-f]{64}$", RegexOptions.Compiled);

    private readonly string _apiKey;
    private readonly string _endpoint;
    private readonly int _batchSize;
    private readonly int? _maxQueueSize;
    private readonly string? _service;
    private readonly string? _hostname;
    private readonly string? _environment;

    private readonly List<LogEntry> _queue = new();
    private readonly object _lock = new();

    // Serialises concurrent FlushAsync calls; allows DisposeAsync to wait for
    // any in-flight flush before running the final drain.
    private readonly SemaphoreSlim _flushSemaphore = new(1, 1);
    private int _disposedFlag; // 0 = alive, 1 = disposed; accessed via Interlocked

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly Timer _timer;

    // RuntimeTypeConverter ensures Dictionary<string, object?> metadata values
    // are serialised using their actual runtime type, not erased to object ({}).
    // internal so tests can verify the exact JSON output of LogEntry payloads.
    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new RuntimeTypeConverter() }
    };

    /// <summary>
    /// Creates a new <see cref="Logger"/> instance.
    /// </summary>
    /// <param name="config">Logger configuration.</param>
    /// <param name="httpClient">
    /// Optional <see cref="HttpClient"/> to use for sending log batches.
    /// When provided the caller owns the client's lifetime and <strong>must</strong>
    /// set <see cref="HttpClient.Timeout"/> to a finite value (10 seconds recommended).
    /// An infinite timeout means <see cref="DisposeAsync"/> can block for up to the
    /// 15-second semaphore budget on a non-responsive server.
    /// When omitted the SDK creates an internal client with a 10-second timeout.
    /// </param>
    public Logger(LoggerConfig config, HttpClient? httpClient = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (!ApiKeyPattern.IsMatch(config.ApiKey))
            throw new ArgumentException(
                "ApiKey must match the format lgr_{sandbox|live}_{64 hex}.", nameof(config));
        if (config.BatchSize < 1 || config.BatchSize > MaxBatchSize)
            throw new ArgumentOutOfRangeException(
                nameof(config), $"BatchSize must be between 1 and {MaxBatchSize}.");
        if (config.FlushInterval < TimeSpan.FromMilliseconds(100))
            throw new ArgumentOutOfRangeException(
                nameof(config), "FlushInterval must be at least 100 ms.");
        if (string.IsNullOrWhiteSpace(config.Endpoint))
            throw new ArgumentException("Endpoint must not be empty or whitespace.", nameof(config));
        if (config.MaxQueueSize.HasValue && config.MaxQueueSize.Value < 1)
            throw new ArgumentOutOfRangeException(
                nameof(config), "MaxQueueSize must be greater than zero when set.");
        // If MaxQueueSize < BatchSize the queue is capped below the eager-flush threshold,
        // so eager flushes never fire and entries are drained only by the background timer.
        // Allow it — timer-driven flushing still works — but surface it early.
        if (config.MaxQueueSize.HasValue && config.MaxQueueSize.Value < config.BatchSize)
            Console.Error.WriteLine(
                $"[logira-sdk] Warning: MaxQueueSize ({config.MaxQueueSize.Value}) is less than " +
                $"BatchSize ({config.BatchSize}). Eager flushes will never trigger; " +
                "entries are flushed only on the timer interval.");

        _endpoint = config.Endpoint.TrimEnd('/');

        if (config.ApiKey.StartsWith("lgr_live_", StringComparison.Ordinal) &&
            _endpoint.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException(
                "A live API key must not be used with a plaintext http:// endpoint. Use https://.", nameof(config));

        _apiKey       = config.ApiKey;
        _batchSize    = config.BatchSize;
        _maxQueueSize = config.MaxQueueSize;
        _service      = config.Service;
        _environment  = config.Environment ?? Environment.GetEnvironmentVariable("APP_ENV");

        try { _hostname = System.Net.Dns.GetHostName(); }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException
                                       or PlatformNotSupportedException
                                       or InvalidOperationException)
        { _hostname = null; }

        _ownsHttpClient = httpClient is null;
        _httpClient     = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(10) };

        // Register shutdown handlers before starting the timer so no flush
        // window exists where the timer fires but handlers aren't yet registered.
        AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
        Console.CancelKeyPress             += OnCancelKeyPress;

        _timer = new Timer(OnTimerTick, null, config.FlushInterval, config.FlushInterval);
    }

    /// <summary>Enqueues an info-level log entry.</summary>
    public void Info(string message,  Dictionary<string, object?>? metadata = null, string? traceId = null) => Enqueue(LogLevel.Info,  message, metadata, traceId);
    /// <summary>Enqueues a warn-level log entry.</summary>
    public void Warn(string message,  Dictionary<string, object?>? metadata = null, string? traceId = null) => Enqueue(LogLevel.Warn,  message, metadata, traceId);
    /// <summary>Enqueues an error-level log entry.</summary>
    public void Error(string message, Dictionary<string, object?>? metadata = null, string? traceId = null) => Enqueue(LogLevel.Error, message, metadata, traceId);
    /// <summary>Enqueues a debug-level log entry.</summary>
    public void Debug(string message, Dictionary<string, object?>? metadata = null, string? traceId = null) => Enqueue(LogLevel.Debug, message, metadata, traceId);
    /// <summary>Enqueues a log entry with an arbitrary <paramref name="level"/> string (trimmed and lowercased; max 50 characters).</summary>
    public void Custom(string level, string message, Dictionary<string, object?>? metadata = null, string? traceId = null) => EnqueueRaw(level, message, metadata, traceId);

    /// <summary>
    /// Performs a final flush and releases all resources owned by this logger.
    /// Deregisters process-exit and Ctrl+C handlers. Safe to call multiple times.
    /// Prefer <c>await using</c> over calling this directly.
    /// </summary>
    public virtual async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposedFlag, 1) != 0) return;

        AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
        Console.CancelKeyPress             -= OnCancelKeyPress;

        // Stop the timer and wait for any in-progress callback to finish.
        // DisposeAsync() (IAsyncDisposable on Timer, .NET 6+) completes only
        // after the last in-progress callback returns, so no new ScheduledFlushAsync
        // tasks can be queued after this line.
        await _timer.DisposeAsync().ConfigureAwait(false);

        // Acquire the flush semaphore to wait for any ScheduledFlushAsync that was
        // queued by the last timer tick and may still be running.
        // A 15-second timeout guards against a caller-supplied HttpClient with
        // no Timeout set that is blocked on a non-responsive server.
        bool acquired = await _flushSemaphore.WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
        if (acquired)
        {
            try
            {
                await DrainQueueAsync().ConfigureAwait(false);
            }
            finally
            {
                _flushSemaphore.Release();
            }
        }
        else
        {
            Console.Error.WriteLine("[logira-sdk] DisposeAsync timed out waiting for in-flight flush — pending logs may have been lost.");
        }

        if (_ownsHttpClient) _httpClient.Dispose();
        _flushSemaphore.Dispose();
    }

    /// <summary>
    /// Synchronous disposal shim. Blocks the calling thread until the final flush completes.
    /// Prefer <see cref="DisposeAsync"/> in async code to avoid blocking.
    /// </summary>
    public void Dispose() => Task.Run(() => DisposeAsync().AsTask()).GetAwaiter().GetResult();

    /// <summary>
    /// Immediately flushes all buffered log entries and waits until they are sent
    /// (or until a network error stops progress). Safe to call concurrently with
    /// normal logging. Returns immediately if the logger has been disposed.
    /// </summary>
    public async Task FlushAsync()
    {
        if (Volatile.Read(ref _disposedFlag) == 1) return;
        bool acquired;
        try
        {
            // Wait up to 30 seconds; a caller-supplied HttpClient without a Timeout
            // could otherwise block indefinitely on a non-responsive server.
            acquired = await _flushSemaphore.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
        }
        catch (ObjectDisposedException) { return; }
        if (!acquired) return;
        try
        {
            await DrainQueueAsync().ConfigureAwait(false);
        }
        finally
        {
            try { _flushSemaphore.Release(); }
            catch (ObjectDisposedException) { }
        }
    }

    internal virtual async Task SendBatchAsync(List<LogEntry> batch)
    {
        var payload = new { logs = batch };
        var content = JsonContent.Create(payload, options: JsonOptions);

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{_endpoint}/v1/logs/batch")
        {
            Content = content
        };
        request.Headers.Add("x-api-key", _apiKey);

        var response = await _httpClient.SendAsync(request).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

    // Called by the timer on its own thread-pool thread.
    private void OnTimerTick(object? state) => FireAndForgetScheduledFlush();

    // Non-blocking: skips if another flush is already in progress or disposed.
    // Drains the full queue (not just one batch) so a burst that fills the queue
    // between two timer ticks does not accumulate unbounded lag.
    private async Task ScheduledFlushAsync()
    {
        if (Volatile.Read(ref _disposedFlag) == 1) return;
        bool acquired;
        try
        {
            acquired = await _flushSemaphore.WaitAsync(0).ConfigureAwait(false);
        }
        catch (ObjectDisposedException) { return; }
        if (!acquired) return;
        try
        {
            await DrainQueueAsync().ConfigureAwait(false);
        }
        finally
        {
            try { _flushSemaphore.Release(); }
            catch (ObjectDisposedException) { /* disposed between WaitAsync and Release — safe to ignore */ }
        }
    }

    // Dequeues up to MaxBatchSize entries and sends them. On error, prepends
    // them back so the next flush can retry.
    private async Task FlushOnceAsync()
    {
        List<LogEntry> batch;
        lock (_lock)
        {
            if (_queue.Count == 0) return;
            int take = Math.Min(_queue.Count, MaxBatchSize);
            batch = _queue.GetRange(0, take);
            _queue.RemoveRange(0, take);
        }

        try
        {
            await SendBatchAsync(batch).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            var msg = ex.Message;
            if (msg.Length > 200) msg = string.Concat(msg.AsSpan(0, 200), "…");
            Console.Error.WriteLine($"[logira-sdk] Flush failed ({ex.GetType().Name}): {msg}");
            lock (_lock)
            {
                // Re-prepend only as many entries as the cap allows, so a failed
                // flush never pushes the queue above MaxQueueSize. Excess entries
                // at the tail of the failed batch are dropped rather than violating
                // the documented cap.
                int available = _maxQueueSize.HasValue
                    ? Math.Max(0, _maxQueueSize.Value - _queue.Count)
                    : batch.Count;
                _queue.InsertRange(0, available < batch.Count ? batch.GetRange(0, available) : batch);
            }
        }
    }

    // Drains the entire queue, sending batches of up to MaxBatchSize. Stops
    // if the queue stops shrinking (i.e. a send error re-prepended the batch).
    private async Task DrainQueueAsync()
    {
        int prevCount = -1;
        while (true)
        {
            int count;
            lock (_lock) { count = _queue.Count; }
            if (count == 0 || count == prevCount) break;
            prevCount = count;
            await FlushOnceAsync().ConfigureAwait(false);
        }
    }

    private void EnqueueRaw(string level, string message, Dictionary<string, object?>? metadata, string? traceId = null)
    {
        if (string.IsNullOrWhiteSpace(level))
            throw new ArgumentException("level must not be empty.", nameof(level));
        if (message is null)
            throw new ArgumentNullException(nameof(message));
        level = level.Trim();
        if (level.Length > MaxCustomLevelLength)
            throw new ArgumentException(
                $"level must be {MaxCustomLevelLength} characters or fewer.", nameof(level));
        EnqueueCore(level.ToLowerInvariant(), message, metadata, traceId);
    }

    private void Enqueue(LogLevel level, string message, Dictionary<string, object?>? metadata, string? traceId = null)
    {
        if (message is null)
            throw new ArgumentNullException(nameof(message));
        EnqueueCore(level.ToValue(), message, metadata, traceId);
    }

    // The disposed flag is checked inside the lock to close a TOCTOU race:
    // without it, an entry added between Interlocked.Exchange (flag set to 1) and
    // DrainQueueAsync completing its final pass would never be flushed.
    private void EnqueueCore(string level, string message, Dictionary<string, object?>? metadata, string? traceId)
    {
        bool shouldFlush;
        lock (_lock)
        {
            if (Volatile.Read(ref _disposedFlag) == 1) return;
            if (_maxQueueSize.HasValue && _queue.Count >= _maxQueueSize.Value) return;
            _queue.Add(new LogEntry
            {
                Level       = level,
                Message     = message,
                Metadata    = metadata is null ? null : new Dictionary<string, object?>(metadata),
                Environment = _environment,
                Service     = _service,
                Hostname    = _hostname,
                TraceId     = traceId
            });
            shouldFlush = _queue.Count >= _batchSize;
        }

        if (shouldFlush) FireAndForgetScheduledFlush();
    }

    private void FireAndForgetScheduledFlush()
    {
        _ = Task.Run(ScheduledFlushAsync).ContinueWith(
            t =>
            {
                var msg = t.Exception?.GetBaseException().Message ?? string.Empty;
                if (msg.Length > 200) msg = string.Concat(msg.AsSpan(0, 200), "…");
                Console.Error.WriteLine($"[logira-sdk] Unexpected flush error: {msg}");
            },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);
    }

    // Returns true if the flush completed within the budget, false if it timed out.
    private bool FlushOnShutdown()
    {
        try
        {
            DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            return true;
        }
        catch (TimeoutException) { return false; }
        catch (Exception) { return true; } // non-timeout errors are not data-loss signals
    }

    private void OnProcessExit(object? sender, EventArgs e)
    {
        // Best-effort: give the final flush up to 5 s before the CLR kills us.
        FlushOnShutdown();
    }

    private void OnCancelKeyPress(object? sender, ConsoleCancelEventArgs e)
    {
        e.Cancel = true; // prevent immediate process kill so we can flush
        bool completed = FlushOnShutdown();
        // Exit 1 when the flush timed out so callers can detect potential data loss.
        Environment.Exit(completed ? 0 : 1);
    }
}
