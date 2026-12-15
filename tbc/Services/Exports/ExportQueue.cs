using System.Threading.Channels;

namespace tbc.Services.Exports;

public sealed record ExportStatus(string Id, string Target, string State, int CompletedSteps, string FileName,
    long? Bytes, DateTimeOffset? ExpiresAt, string? Error, string? Image);

// Export is intentionally independent from the persistent deployment queue:
// no BotInstance, no schema version and no credentials are saved to PostgreSQL.
// A single worker bounds the additional build load; finished files are temporary.
public sealed class ExportQueue : BackgroundService
{
    private const int Capacity = 6;
    private const long MaxFileBytes = 1024L * 1024 * 1024;
    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly Channel<Entry> _queue = Channel.CreateBounded<Entry>(Capacity);
    private readonly string _root = Directory.CreateTempSubdirectory("tbc-exports-").FullName;
    private readonly string _templates;
    private readonly LiveEvents _live;
    private readonly ILogger<ExportQueue> _logger;
    private readonly IConfiguration _configuration;
    private bool _closing;

    private sealed class Entry(ExportSpec spec, ExportStatus status, string path)
    {
        public ExportSpec Spec { get; } = spec;
        public ExportStatus Status { get; set; } = status;
        public string Path { get; } = path;
        public Timer? Expiration { get; set; }
    }

    public ExportQueue(IWebHostEnvironment environment, IConfiguration configuration, LiveEvents live, ILogger<ExportQueue> logger)
    {
        _templates = Path.Combine(environment.ContentRootPath, "Templates");
        _configuration = configuration;
        _live = live;
        _logger = logger;
    }

    public bool AndroidEnabled => _configuration.GetValue<bool>("Exports:AndroidEnabled");

    public ExportStatus Submit(string? key, ExportRequest request)
    {
        if (!Guid.TryParseExact(key, "N", out var guid))
            throw new InvalidBuildRequestException("A valid export operation ID is required.");
        var id = guid.ToString("N");
        var spec = ExportSpec.Parse(request);
        if (spec.Target == "android-arm64" && !AndroidEnabled)
            throw new InvalidBuildRequestException("Android builder is not enabled. Prepare the Android SDK image first.");
        var file = ExportBuilder.FileName(id, spec.Target);
        var entry = new Entry(spec, new(id, spec.Target, "running", 1, file, null, null, null,
            spec.Target == "docker-x64" ? ExportBuilder.ImageTag(id) : null), Path.Combine(_root, file));
        lock (_gate)
        {
            if (_closing || _entries.ContainsKey(id) || _entries.Count >= Capacity)
                throw new ExportBusyException("Export queue is full or this operation already exists. Wait for existing exports to expire or remove a finished export.");
            _entries.Add(id, entry);
            // Publish acceptance before the worker can publish subsequent steps.
            Report(entry);
            if (!_queue.Writer.TryWrite(entry))
            {
                _entries.Remove(id);
                entry.Status = entry.Status with { State = "failed", Error = "Export queue unavailable." };
                Report(entry);
                throw new ExportBusyException("Export queue unavailable.");
            }
            return entry.Status;
        }
    }

    public ExportStatus? Get(string id)
    {
        lock (_gate) return _entries.TryGetValue(id, out var entry) ? entry.Status : null;
    }

    public (Stream Stream, ExportStatus Status)? Open(string id)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(id, out var e) || e.Status.State != "succeeded" || !File.Exists(e.Path)) return null;
            // On Unix an opened file remains readable after unlink; on Windows
            // FileShare.Delete also allows expiration without interrupting a download.
            return (new FileStream(e.Path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan), e.Status);
        }
    }

    public bool Release(string id)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(id, out var entry) || entry.Status.State == "running") return false;
            Expire(entry);
            return true;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var entry in _queue.Reader.ReadAllAsync(stoppingToken))
            {
                try
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    deadline.CancelAfter(TimeSpan.FromMinutes(45));
                    var builder = new ExportBuilder(_templates, _logger);
                    Advance(entry, 2);
                    await builder.BuildAsync(entry.Status.Id, entry.Spec, entry.Path, step => Advance(entry, step), deadline.Token);
                    var bytes = new FileInfo(entry.Path).Length;
                    if (bytes <= 0 || bytes > MaxFileBytes) throw new InvalidOperationException("Export exceeds file size limit.");
                    Finish(entry, "succeeded", bytes, null);
                }
                catch (Exception ex)
                {
                    TryDelete(entry.Path);
                    _logger.LogError("Export {Id} failed ({Type}). Inspect Docker/build configuration.", entry.Status.Id, ex.GetType().Name);
                    Finish(entry, "failed", null, ex is OperationCanceledException ? "Build interrupted or timed out." : "Build failed. See TBC API build logs.");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally
        {
            lock (_gate)
            {
                _closing = true;
                _queue.Writer.TryComplete();
                foreach (var entry in _entries.Values)
                {
                    entry.Expiration?.Dispose();
                    if (entry.Status.State == "running")
                    {
                        entry.Status = entry.Status with { State = "failed", Error = "Export worker stopped." };
                        Report(entry);
                    }
                }
            }
            try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private void Advance(Entry entry, int step)
    {
        lock (_gate)
        {
            entry.Status = entry.Status with { CompletedSteps = step };
            Report(entry);
        }
    }

    private void Finish(Entry entry, string state, long? bytes, string? error)
    {
        lock (_gate)
        {
            var lifetime = state == "succeeded" ? TimeSpan.FromHours(1) : TimeSpan.FromMinutes(5);
            entry.Status = entry.Status with { State = state, Bytes = bytes, Error = error,
                ExpiresAt = DateTimeOffset.UtcNow + lifetime, CompletedSteps = state == "succeeded" ? 6 : entry.Status.CompletedSteps };
            Report(entry);
            entry.Expiration = new Timer(_ => Expire(entry), null, lifetime, Timeout.InfiniteTimeSpan);
        }
    }

    private void Expire(Entry entry)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(entry.Status.Id, out var found) || !ReferenceEquals(found, entry)) return;
            TryDelete(entry.Path);
            _entries.Remove(entry.Status.Id);
            entry.Expiration?.Dispose();
        }
    }

    private void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) { _logger.LogWarning("Export file cleanup failed ({Type}).", ex.GetType().Name); }
    }

    private void Report(Entry e) => _live.Report(new OperationPhase("export:" + e.Status.Id, 0, null, "Export", e.Status.CompletedSteps, e.Status.State));
}

public sealed class ExportBusyException(string message) : Exception(message) { }
