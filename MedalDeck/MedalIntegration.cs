using MacroDeck.Sdk;
using MacroDeck.Sdk.Actions;
using MacroDeck.Sdk.Variables;
using Microsoft.Extensions.Logging;

namespace MedalDeck;

/// <summary>Medal's buttons, plus variables that keep its recording status on the deck.</summary>
public sealed class MedalIntegration : IPluginIntegration
{
    private readonly ILogger _logger;
    private readonly MedalClient _medal;
    private readonly Dictionary<string, Guid> _variables = [];
    private readonly SemaphoreSlim _publishGate = new(1, 1);
    private IIntegrationContext? _context;
    private Timer? _clock;
    private int _clipsSaved;

    public MedalIntegration(ILogger<MedalIntegration> logger)
    {
        _logger = logger;
        _medal = new MedalClient(logger);
        Actions =
        [
            new ClipAction(_medal),
            new ScreenshotAction(_medal),
            new LongRecordingAction(_medal),
            new BookmarkAction(_medal),
            new OpenMedalAction(),
        ];
    }

    public IReadOnlyList<IActionDefinition> Actions { get; }

    public async Task InitializeAsync(IIntegrationContext context)
    {
        _context = context;
        await EnsureAsync("medal_connected", VariableType.Boolean, false);
        await EnsureAsync("medal_can_clip", VariableType.Boolean, false);
        await EnsureAsync("medal_long_recording", VariableType.Boolean, false);
        await EnsureAsync("medal_long_recording_time", VariableType.Text, "");
        await EnsureAsync("medal_game", VariableType.Text, "");
        await EnsureAsync("medal_clips_this_session", VariableType.Numeric, 0);
        await EnsureAsync("medal_last_clip_time", VariableType.Text, "");

        _medal.StatusChanged += status => _ = PublishAsync();
        _medal.ClipFinished += result => { if (result.Success) _ = PublishClipAsync(Interlocked.Increment(ref _clipsSaved), result.At); };
        _medal.Start();
        // The recording time is the only value that changes without a message from Medal.
        _clock = new Timer(_ => { if (_medal.Status.SessionRecording) _ = PublishAsync(clockOnly: true); }, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
    }

    public Task ShutdownAsync()
    {
        _clock?.Dispose();
        _medal.Dispose();
        return Task.CompletedTask;
    }

    private async Task EnsureAsync(string name, VariableType type, object initial)
    {
        var api = _context!.Variables;
        var handle = await api.GetByNameAsync(name) ?? await api.CreateAsync(name, type, initial, null, null);
        _variables[name] = handle.Id;
        await api.SetValueAsync(handle.Id, initial);
    }

    private async Task PublishAsync(bool clockOnly = false)
    {
        if (_context is null)
        {
            return;
        }

        var status = _medal.Status;
        var elapsed = status is { SessionRecording: true, SessionStart: { } start } ? DateTimeOffset.UtcNow - start : (TimeSpan?)null;
        await _publishGate.WaitAsync();
        try
        {
            await SetAsync("medal_long_recording_time", elapsed is { } t ? Clock(t) : "");
            if (!clockOnly)
            {
                await SetAsync("medal_connected", status.IsOnline);
                await SetAsync("medal_can_clip", status.CanCapture);
                await SetAsync("medal_long_recording", status.SessionRecording);
                await SetAsync("medal_game", status.Game ?? "");
            }
        }
        catch (Exception e)
        {
            _logger.LogWarning("Could not update Medal variables: {Message}", e.Message);
        }
        finally
        {
            _publishGate.Release();
        }
    }

    // "This session" means since Macro Deck started the plugin; Medal does not report a count of its own.
    private async Task PublishClipAsync(int count, DateTimeOffset at)
    {
        await _publishGate.WaitAsync();
        try
        {
            await SetAsync("medal_clips_this_session", count);
            await SetAsync("medal_last_clip_time", at.ToLocalTime().ToString("HH:mm"));
        }
        catch (Exception e)
        {
            _logger.LogWarning("Could not update Medal variables: {Message}", e.Message);
        }
        finally
        {
            _publishGate.Release();
        }
    }

    private Task SetAsync(string name, object value) => _context!.Variables.SetValueAsync(_variables[name], value);

    private static string Clock(TimeSpan t) =>
        t < TimeSpan.Zero ? "0:00" : t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t:mm\\:ss}" : $"{(int)t.TotalMinutes}:{t:ss}";
}
