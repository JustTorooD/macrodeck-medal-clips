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
    private readonly Dictionary<string, object> _published = [];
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
        await EnsureMissingAsync();

        _medal.StatusChanged += status => _ = PublishAsync();
        _medal.ClipFinished += result => { if (result.Success) _ = PublishClipAsync(Interlocked.Increment(ref _clipsSaved), result.At); };
        _medal.Start();
        // The recording time changes without a message from Medal. Each tick also retries a write Macro Deck refused;
        // unchanged values cost nothing, since SetAsync skips them.
        _clock = new Timer(_ => _ = PublishAsync(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
    }

    public Task ShutdownAsync()
    {
        _clock?.Dispose();
        _medal.Dispose();
        return Task.CompletedTask;
    }

    private static readonly (string Name, VariableType Type, object Initial)[] Definitions =
    [
        ("medal_connected", VariableType.Boolean, false),
        ("medal_can_clip", VariableType.Boolean, false),
        ("medal_long_recording", VariableType.Boolean, false),
        ("medal_long_recording_time", VariableType.Text, ""),
        ("medal_game", VariableType.Text, ""),
        // Text, not Numeric: Macro Deck 3.0.5 fails to create a Numeric variable from a plugin (InvalidCastException).
        ("medal_clips_this_session", VariableType.Text, "0"),
        ("medal_last_clip_time", VariableType.Text, ""),
    ];

    // Runs at start and on every publish, so a variable Macro Deck refused (it rate-limits plugins) is created later
    // instead of staying missing until the next restart. One refused variable never takes the buttons down.
    private async Task EnsureMissingAsync()
    {
        var api = _context!.Variables;
        foreach (var (name, type, initial) in Definitions)
        {
            if (_variables.ContainsKey(name))
            {
                continue;
            }

            try
            {
                if (await api.GetByNameAsync(name) is { } existing)
                {
                    // Left over from the last run: reset it, since Medal may have changed meanwhile.
                    await api.SetValueAsync(existing.Id, initial);
                    _variables[name] = existing.Id;
                }
                else
                {
                    _variables[name] = (await api.CreateAsync(name, type, initial, null, null)).Id;
                }

                _published[name] = initial;
            }
            catch (Exception e)
            {
                _logger.LogWarning("Could not create variable {Name}, will retry: {Message}", name, e.Message);
                return;
            }
        }
    }

    private async Task PublishAsync()
    {
        if (_context is null)
        {
            return;
        }

        await _publishGate.WaitAsync();
        try
        {
            if (_variables.Count < Definitions.Length)
            {
                await EnsureMissingAsync();
            }

            // Read inside the gate: queued publishes may run out of order, so each must write the newest status.
            var status = _medal.Status;
            var elapsed = status is { SessionRecording: true, SessionStart: { } start } ? DateTimeOffset.UtcNow - start : (TimeSpan?)null;
            await SetAsync("medal_long_recording_time", elapsed is { } t ? Clock(t) : "");
            await SetAsync("medal_connected", status.IsOnline);
            await SetAsync("medal_can_clip", status.CanCapture);
            await SetAsync("medal_long_recording", status.SessionRecording);
            await SetAsync("medal_game", status.Game ?? "");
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
            await SetAsync("medal_clips_this_session", count.ToString());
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

    // Macro Deck rate-limits plugins ("calling back into the host too quickly"), so unchanged values are not sent again.
    private async Task SetAsync(string name, object value)
    {
        if (!_variables.TryGetValue(name, out var id) || (_published.TryGetValue(name, out var last) && last.Equals(value)))
        {
            return;
        }

        await _context!.Variables.SetValueAsync(id, value);
        _published[name] = value;
    }

    private static string Clock(TimeSpan t) =>
        t < TimeSpan.Zero ? "0:00" : t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t:mm\\:ss}" : $"{(int)t.TotalMinutes}:{t:ss}";
}
