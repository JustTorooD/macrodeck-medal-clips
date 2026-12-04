using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace MedalDeck;

/// <summary>What Medal reports about itself. Offline means Medal is closed or did not answer.</summary>
public sealed record MedalStatus(
    bool CanCapture,
    bool SessionRecording,
    DateTimeOffset? SessionStart,
    IReadOnlyList<int> ClipLengths,
    string? Game)
{
    public static readonly MedalStatus Offline = new(false, false, null, [], null);

    public bool IsOnline => !ReferenceEquals(this, Offline);
}

/// <summary>How a clip or screenshot ended, as Medal reports it once the file is written (or not).</summary>
public sealed record CaptureResult(bool Success, DateTimeOffset At);

/// <summary>A refusal from Medal, such as no game being recorded. The code is Medal's own.</summary>
public sealed class MedalRefusedException(string code) : Exception($"Medal refused: {code}")
{
    public string Code { get; } = code;
}

/// <summary>
/// Talks to the Medal desktop app on this PC. Medal serves its Stream Deck plugin a JSON-RPC 2.0 WebSocket on
/// 127.0.0.1:12680; it is undocumented, so every reply is read defensively. Medal keeps one connection at a time.
/// </summary>
public sealed class MedalClient : IDisposable
{
    private static readonly Uri Address = new("ws://127.0.0.1:12680");
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(5);
    private static readonly string PluginVersion = $"macrodeck-{typeof(MedalClient).Assembly.GetName().Version?.ToString(3)}";

    private readonly ILogger _logger;
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private ClientWebSocket? _socket;
    private int _nextId;
    private Task? _loop;

    public MedalClient(ILogger logger) => _logger = logger;

    public MedalStatus Status { get; private set; } = MedalStatus.Offline;

    public event Action<MedalStatus>? StatusChanged;

    public CaptureResult? LastClip { get; private set; }

    public CaptureResult? LastScreenshot { get; private set; }

    /// <summary>Raised with a clip's result; screenshots only update <see cref="LastScreenshot"/>.</summary>
    public event Action<CaptureResult>? ClipFinished;

    public void Start() => _loop ??= Task.Run(() => RunAsync(_stop.Token));

    /// <summary>Saves a clip. A null length uses Medal's default; otherwise it must be one of <see cref="MedalStatus.ClipLengths"/>.</summary>
    public Task CaptureClipAsync(int? length, CancellationToken token) =>
        CaptureAsync("captureClip", length is { } seconds ? new { captureId = NewCaptureId(), length = seconds } : new { captureId = NewCaptureId() }, token);

    public Task CaptureScreenshotAsync(CancellationToken token) =>
        CaptureAsync("captureScreenshot", new { captureId = NewCaptureId() }, token);

    public Task ToggleLongRecordingAsync(CancellationToken token) => CaptureAsync("toggleSessionRecording", null, token);

    public Task AddBookmarkAsync(CancellationToken token) => CaptureAsync("addBookmark", null, token);

    private static string NewCaptureId() => $"macrodeck-{Guid.NewGuid():N}";

    // Medal answers "accepted": false with an errorCode when it cannot act, for example when no game is recorded.
    private async Task CaptureAsync(string method, object? parameters, CancellationToken token)
    {
        var data = await CallAsync(method, parameters, token);
        if (data.ValueKind == JsonValueKind.Object
            && data.TryGetProperty("accepted", out var accepted) && accepted.ValueKind == JsonValueKind.False)
        {
            throw new MedalRefusedException(Text(data, "errorCode") ?? "Unknown");
        }
    }

    private async Task RunAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            var wait = TimeSpan.FromSeconds(3);
            try
            {
                wait = await ConnectAndServeAsync(token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch (Exception e) when (e is WebSocketException or IOException or TimeoutException)
            {
                // Medal is closed most of the time; that is not worth more than a debug line.
                _logger.LogDebug("Medal connection: {Message}", e.Message);
            }
            catch (Exception e)
            {
                // Anything else must not end the loop, or the plugin would stay offline until Macro Deck restarts.
                _logger.LogWarning(e, "Medal connection failed");
            }

            SetStatus(MedalStatus.Offline);
            foreach (var call in _pending.Values)
            {
                call.TrySetException(new IOException("Medal disconnected"));
            }

            _pending.Clear();
            try
            {
                await Task.Delay(wait, token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    // Returns how long to wait before the next try.
    private async Task<TimeSpan> ConnectAndServeAsync(CancellationToken token)
    {
        // ClientWebSocket sends no Origin header, which Medal requires: it turns away connections from web pages.
        using var socket = new ClientWebSocket();
        await socket.ConnectAsync(Address, token);
        _socket = socket;
        try
        {
            var receiving = ReceiveAsync(socket, token);
            await CallAsync("handshake", new { pluginVersion = PluginVersion, supportedVersions = new[] { 1 } }, token);
            _logger.LogInformation("Connected to Medal");
            SetStatus(ParseStatus(await CallAsync("getStatus", null, token)) ?? Status);
            await receiving;
        }
        finally
        {
            _socket = null;
        }

        // Medal keeps one client: its own Stream Deck plugin takes the connection over. Back off instead of fighting.
        if (socket.CloseStatusDescription?.Contains("replaced", StringComparison.OrdinalIgnoreCase) == true)
        {
            _logger.LogWarning("Another app (likely Medal's Stream Deck plugin) took over the Medal connection");
            return TimeSpan.FromSeconds(30);
        }

        return TimeSpan.FromSeconds(3);
    }

    private async Task ReceiveAsync(ClientWebSocket socket, CancellationToken token)
    {
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();
        while (socket.State == WebSocketState.Open)
        {
            var part = await socket.ReceiveAsync(buffer, token);
            if (part.MessageType == WebSocketMessageType.Close)
            {
                return;
            }

            message.Write(buffer, 0, part.Count);
            if (!part.EndOfMessage)
            {
                continue;
            }

            try
            {
                Handle(JsonDocument.Parse(message.ToArray()).RootElement.Clone());
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException)
            {
                _logger.LogWarning("Unreadable message from Medal: {Message}", e.Message);
            }

            message.SetLength(0);
        }
    }

    internal void Handle(JsonElement message)
    {
        if (message.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number && id.TryGetInt32(out var callId))
        {
            if (_pending.TryRemove(callId, out var call))
            {
                Complete(call, message);
            }

            return;
        }

        switch (Text(message, "method"))
        {
            case "status" when message.TryGetProperty("params", out var status) && ParseStatus(status) is { } parsed:
                SetStatus(parsed);
                break;
            case "clipResult" or "screenshotResult" when message.TryGetProperty("params", out var result) && result.ValueKind == JsonValueKind.Object:
                var outcome = new CaptureResult(Flag(result, "success"), DateTimeOffset.UtcNow);
                if (!outcome.Success)
                {
                    _logger.LogWarning("Medal could not save a capture: {Code} {Detail}", Text(result, "errorCode"), Text(result, "detail"));
                }

                if (Text(message, "method") == "clipResult")
                {
                    LastClip = outcome;
                    ClipFinished?.Invoke(outcome);
                }
                else
                {
                    LastScreenshot = outcome;
                }

                break;
        }
    }

    // Medal wraps every answer as {"result":"success","errorMessage":null,"data":{...}} inside the JSON-RPC result.
    private static void Complete(TaskCompletionSource<JsonElement> call, JsonElement message)
    {
        if (message.TryGetProperty("error", out var error))
        {
            call.TrySetException(new MedalRefusedException(Text(error, "message") ?? "Error"));
        }
        else if (message.TryGetProperty("result", out var result) && Text(result, "result") is { } outcome && outcome != "success")
        {
            call.TrySetException(new MedalRefusedException(Text(result, "errorMessage") ?? outcome));
        }
        else
        {
            call.TrySetResult(result.ValueKind == JsonValueKind.Object && result.TryGetProperty("data", out var data) ? data : result);
        }
    }

    private async Task<JsonElement> CallAsync(string method, object? parameters, CancellationToken token)
    {
        var socket = _socket ?? throw new IOException("Medal is not running");
        var id = Interlocked.Increment(ref _nextId);
        var call = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = call;
        try
        {
            var body = JsonSerializer.SerializeToUtf8Bytes(parameters is null
                ? new { jsonrpc = "2.0", id, method }
                : (object)new { jsonrpc = "2.0", id, method, @params = parameters });
            await _sendGate.WaitAsync(token);
            try
            {
                await socket.SendAsync(body, WebSocketMessageType.Text, true, token);
            }
            finally
            {
                _sendGate.Release();
            }

            return await call.Task.WaitAsync(CallTimeout, token);
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    /// <summary>Reads Medal's status message; null when it is not an object. Missing or null fields read as off.</summary>
    internal static MedalStatus? ParseStatus(JsonElement s)
    {
        if (s.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var lengths = s.TryGetProperty("clipLengths", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Where(l => l.ValueKind == JsonValueKind.Number && l.TryGetInt32(out _)).Select(l => l.GetInt32()).Order().ToArray()
            : [];
        DateTimeOffset? start = s.TryGetProperty("sessionStartTime", out var time) && time.ValueKind == JsonValueKind.Number && time.TryGetInt64(out var ms)
            ? DateTimeOffset.FromUnixTimeMilliseconds(ms)
            : null;
        var game = s.TryGetProperty("game", out var g) && g.ValueKind == JsonValueKind.Object ? Text(g, "name") : null;
        return new MedalStatus(
            Flag(s, "canCapture"),
            Flag(s, "sessionRecording"),
            start,
            lengths,
            game);
    }

    private void SetStatus(MedalStatus status)
    {
        var previous = Status;
        if (previous.IsOnline == status.IsOnline && previous with { ClipLengths = [] } == status with { ClipLengths = [] }
            && previous.ClipLengths.SequenceEqual(status.ClipLengths))
        {
            return;
        }

        Status = status;
        StatusChanged?.Invoke(status);
    }

    private static string? Text(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool Flag(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    public void Dispose()
    {
        _stop.Cancel();
        _socket?.Abort();
        _stop.Dispose();
    }
}
