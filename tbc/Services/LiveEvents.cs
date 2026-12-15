using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Http.Features;

namespace tbc.Services;

public sealed record OperationPhase(string Key, int BotId, long? JobId, string Kind, int CompletedSteps, string State);

// One connection per main UI, not one connection per operation. The bounded
// stream never waits on clients from the Docker/build code. Slow clients are
// disconnected and resynchronize on reconnect rather than silently losing events.
public sealed class LiveEvents
{
    private sealed record Message(string Name, string Data);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly object _gate = new();
    private readonly HashSet<Channel<Message>> _subscribers = new();
    private readonly Dictionary<string, OperationPhase> _phases = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _order = new();
    private const int HistoryLimit = 256;

    public void Invalidate(string scope = "all") => Publish(new("refresh", JsonSerializer.Serialize(new { scope }, Json)));

    public void Report(OperationPhase phase)
    {
        lock (_gate)
        {
            if (_phases.TryGetValue(phase.Key, out var previous))
            {
                // Prevent a late acceptance or duplicate progress event from
                // overwriting a terminal result or moving the timeline backwards.
                if (previous.State != "running" || phase.CompletedSteps < previous.CompletedSteps) return;
                _order.Remove(phase.Key);
            }
            _phases[phase.Key] = phase;
            _order.AddLast(phase.Key);
            while (_order.Count > HistoryLimit)
            {
                _phases.Remove(_order.First!.Value);
                _order.RemoveFirst();
            }
            PublishLocked(new("progress", JsonSerializer.Serialize(phase, Json)));
        }
    }

    private void Publish(Message message)
    {
        lock (_gate) PublishLocked(message);
    }

    private void PublishLocked(Message message)
    {
        foreach (var subscriber in _subscribers.ToArray())
        {
            if (subscriber.Writer.TryWrite(message)) continue;
            subscriber.Writer.TryComplete();
            _subscribers.Remove(subscriber);
        }
    }

    public async Task StreamAsync(HttpContext context)
    {
        var response = context.Response;
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted,
            context.RequestServices.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping);
        var ct = shutdown.Token;
        response.ContentType = "text/event-stream; charset=utf-8";
        response.Headers["Cache-Control"] = "no-cache, no-store, no-transform";
        response.Headers["X-Accel-Buffering"] = "no";
        context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
        var channel = Channel.CreateBounded<Message>(new BoundedChannelOptions(256)
        {
            SingleReader = true, SingleWriter = false, FullMode = BoundedChannelFullMode.Wait
        });
        OperationPhase[] snapshot;
        lock (_gate)
        {
            snapshot = _order.Select(key => _phases[key]).ToArray();
            _subscribers.Add(channel);
        }
        try
        {
            await response.WriteAsync("retry: 2000\n\n", ct);
            foreach (var phase in snapshot)
                await Send(new("progress", JsonSerializer.Serialize(phase, Json)));
            await Send(new("ready", "{}"));
            while (!ct.IsCancellationRequested)
            {
                using var heartbeat = CancellationTokenSource.CreateLinkedTokenSource(ct);
                heartbeat.CancelAfter(TimeSpan.FromSeconds(15));
                try
                {
                    if (!await channel.Reader.WaitToReadAsync(heartbeat.Token)) break;
                    while (channel.Reader.TryRead(out var message)) await Send(message);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    // Transport keepalive only: no Docker/DB read or data polling.
                    await response.WriteAsync(": heartbeat\n\n", ct);
                    await response.Body.FlushAsync(ct);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (IOException) { /* browser/proxy disconnected */ }
        finally
        {
            lock (_gate) _subscribers.Remove(channel);
            channel.Writer.TryComplete();
        }

        async Task Send(Message message)
        {
            await response.WriteAsync($"event: {message.Name}\ndata: {message.Data}\n\n", ct);
            await response.Body.FlushAsync(ct);
        }
    }
}

// Scoped to a single request or worker claim. Only identifiers and completed
// milestone numbers are sent, never raw build output, schema or credentials.
public sealed class OperationTrace(LiveEvents live)
{
    private OperationPhase? _phase;
    public bool IsDirect => _phase?.JobId is null && _phase is not null;

    public void BeginBuild(long jobId, int botId, string kind)
    {
        _phase = new($"build:{jobId}", botId, jobId, kind, 2, "running");
        live.Report(_phase);
    }

    public void BeginRequest(string? key, int botId, string kind)
    {
        if (!Guid.TryParseExact(key, "N", out var id)) return;
        _phase = new(id.ToString("N"), botId, null, kind, 0, "running");
        live.Report(_phase);
    }

    public void Advance(int completedSteps)
    {
        if (_phase is null || _phase.State != "running" || completedSteps <= _phase.CompletedSteps) return;
        _phase = _phase with { CompletedSteps = completedSteps };
        live.Report(_phase);
    }

    public void Finish(string state)
    {
        if (_phase is null || _phase.State != "running") return;
        _phase = _phase with { State = state };
        live.Report(_phase);
    }
}
