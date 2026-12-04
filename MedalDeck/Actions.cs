using System.Diagnostics;
using System.Text.Json;
using MacroDeck.Localization;
using MacroDeck.Sdk;
using MacroDeck.Sdk.Actions;

namespace MedalDeck;

/// <summary>A deck button that sends one command to Medal. Each action is its own executor.</summary>
public abstract class MedalAction(MedalClient medal) : IActionDefinition, IActionExecutor
{
    protected MedalClient Medal { get; } = medal;

    public abstract string Id { get; }

    public abstract LocalizedText Name { get; }

    public abstract LocalizedText Description { get; }

    public virtual IReadOnlyList<ActionParameter> Parameters { get; } = [];

    public MacroDeckPlatform Platforms => MacroDeckPlatform.Windows;

    public string? Role => null;

    public virtual ActionRiskCategory RiskCategory => ActionRiskCategory.None;

    public IActionExecutor CreateExecutor() => this;

    public async Task<ActionResult> ExecuteAsync(ActionExecutionContext context)
    {
        if (!Medal.Status.IsOnline)
        {
            // Like Medal's own Stream Deck plugin: a press while Medal is closed starts it. Never relaunch a running
            // Medal: that brings its window over the game.
            if (MedalApp.IsRunning)
            {
                return ActionResult.Failed(ActionErrorCodes.NotConnected, Literal("Medal is open but not answering yet. Try again in a few seconds."));
            }

            return MedalApp.Launch()
                ? ActionResult.Failed(ActionErrorCodes.NotConnected, Literal("Medal wasn't running. Starting it now; press again once it's open."))
                : ActionResult.Failed(ActionErrorCodes.NotFound, Literal("Medal isn't installed on this PC."));
        }

        try
        {
            await RunAsync(context);
            return ActionResult.Success();
        }
        catch (MedalRefusedException e)
        {
            return ActionResult.Failed(ActionErrorCodes.ProviderRejected, Literal(Explain(e.Code)));
        }
        catch (Exception e) when (e is IOException or TimeoutException or System.Net.WebSockets.WebSocketException)
        {
            return ActionResult.Failed(ActionErrorCodes.Unavailable, Literal("Medal didn't answer. Is it still open?"));
        }
    }

    protected abstract Task RunAsync(ActionExecutionContext context);

    protected static LocalizedText Literal(string text) => LocalizedText.FromLiteral(text);

    // Greyed out while Medal is closed or has no game to capture, so a press that would fail is visible beforehand.
    protected static readonly ActionStateDefinition Unavailable = new("unavailable", LocalizedText.FromLiteral("Unavailable"))
    {
        DefaultAppearance = new ActionStateAppearance { BackgroundColor = "#2b2b2b", LabelColor = "#7a7a7a" },
    };

    private static readonly ActionStateDefinition Ready = new("ready", LocalizedText.FromLiteral("Ready"));

    protected static readonly IReadOnlyList<ActionStateDefinition> ReadyStates = [Ready, Unavailable];

    // Clips and screenshots flash once Medal reports the file saved, or failed.
    private static readonly IReadOnlyList<ActionStateDefinition> CaptureStates =
    [
        Ready,
        new("saved", LocalizedText.FromLiteral("Saved"))
        {
            DefaultAppearance = new ActionStateAppearance { Label = "SAVED", BackgroundColor = "#1f8a4c", LabelColor = "#ffffff" },
        },
        new("failed", LocalizedText.FromLiteral("Failed"))
        {
            DefaultAppearance = new ActionStateAppearance { Label = "FAILED", BackgroundColor = "#c8102e", LabelColor = "#ffffff" },
        },
        Unavailable,
    ];

    // Longer than the 1 s poll, so every flash is seen at least once.
    private static readonly TimeSpan FlashTime = TimeSpan.FromSeconds(3);

    public TimeSpan StatePollInterval => TimeSpan.FromSeconds(1);

    protected static Task<ActionStateSnapshot?> State(IReadOnlyList<ActionStateDefinition> states, string id) =>
        Task.FromResult<ActionStateSnapshot?>(new ActionStateSnapshot(states, id));

    protected Task<ActionStateSnapshot?> CaptureState(CaptureResult? last) => State(CaptureStates,
        last is { } r && DateTimeOffset.UtcNow - r.At < FlashTime ? (r.Success ? "saved" : "failed")
        : Medal.Status.CanCapture ? "ready" : "unavailable");

    // Medal's codes are not documented; the known ones get a plain sentence, the rest are shown as they come.
    private static string Explain(string code) => code switch
    {
        "INACTIVE_GAME" => "Medal isn't recording a game right now.",
        "RECORDER_OFFLINE" => "Medal's recorder isn't running.",
        "RECORDING_DISABLED" => "Recording is turned off in Medal.",
        "CLIPS_DISABLED" => "Clips are turned off in Medal.",
        "SCREENSHOTS_DISABLED" => "Screenshots are turned off in Medal.",
        "NO_SESSION_RECORDING" => "Start a long recording first.",
        "INVALID_LENGTH" => "Medal only clips the lengths set under Settings > Capture Hotkeys. Add this length there, or pick another.",
        "RECORDER_UNSUPPORTED" => "Medal can't record this game.",
        "CAPTURE_FAILED" or "TIMEOUT" => "Medal couldn't save it. Try again.",
        _ => $"Medal couldn't do that ({code}).",
    };

    protected static string? Read(ActionExecutionContext context, string name) =>
        context.Parameters.TryGetValue(name, out var value) ? value switch
        {
            null => null,
            JsonElement { ValueKind: JsonValueKind.String } e => e.GetString(),
            JsonElement { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } => null,
            JsonElement e => e.ToString(),
            _ => value.ToString(),
        } : null;
}

public sealed class ClipAction(MedalClient medal) : MedalAction(medal), IDynamicOptionsActionDefinition, IStateProviderActionDefinition
{
    public Task<ActionStateSnapshot?> GetActionStateAsync(IReadOnlyDictionary<string, object?> parameters, CancellationToken cancellationToken) =>
        CaptureState(Medal.LastClip);

    private const string LengthKey = "length";

    public override string Id => "clip";

    public override LocalizedText Name => Literal("Save clip");

    public override LocalizedText Description => Literal("Saves the last moments of the game Medal is recording.");

    public override IReadOnlyList<ActionParameter> Parameters { get; } =
    [
        ActionParameter.DynamicChoice(
            LengthKey,
            LocalizedText.FromLiteral("Clip length"),
            LocalizedText.FromLiteral("Medal only offers the lengths set under Settings > Capture Hotkeys. Leave empty for Medal's default."),
            null,
            LocalizedText.FromLiteral("Medal's default"),
            required: false),
    ];

    public Task<DynamicOptionsResult> GetDynamicOptionsAsync(DynamicOptionsContext context, CancellationToken cancellationToken)
    {
        var lengths = Medal.Status.ClipLengths;
        return Task.FromResult(lengths.Count == 0
            ? new DynamicOptionsResult { Options = [], AllowsCustomValue = true, Error = Literal("Open Medal to list your clip lengths, or type a length in seconds.") }
            : new DynamicOptionsResult
            {
                Options = [.. lengths.Select(l => new ActionParameterOption { Value = l.ToString(), Label = Literal(Format(l)) })],
                AllowsCustomValue = true,
            });
    }

    protected override Task RunAsync(ActionExecutionContext context) =>
        Medal.CaptureClipAsync(int.TryParse(Read(context, LengthKey), out var length) && length > 0 ? length : null, context.CancellationToken);

    internal static string Format(int seconds) => seconds switch
    {
        < 60 => $"{seconds} seconds",
        _ when seconds % 60 == 0 => seconds == 60 ? "1 minute" : $"{seconds / 60} minutes",
        _ => $"{seconds / 60} min {seconds % 60} s",
    };
}

public sealed class ScreenshotAction(MedalClient medal) : MedalAction(medal), IStateProviderActionDefinition
{
    public Task<ActionStateSnapshot?> GetActionStateAsync(IReadOnlyDictionary<string, object?> parameters, CancellationToken cancellationToken) =>
        CaptureState(Medal.LastScreenshot);

    public override string Id => "screenshot";

    public override LocalizedText Name => Literal("Take screenshot");

    public override LocalizedText Description => Literal("Takes a screenshot of the game Medal is recording.");

    protected override Task RunAsync(ActionExecutionContext context) => Medal.CaptureScreenshotAsync(context.CancellationToken);
}

public sealed class LongRecordingAction(MedalClient medal) : MedalAction(medal), IStateProviderActionDefinition
{
    private static readonly IReadOnlyList<ActionStateDefinition> States =
    [
        new("idle", LocalizedText.FromLiteral("Not recording")),
        new("recording", LocalizedText.FromLiteral("Recording"))
        {
            DefaultAppearance = new ActionStateAppearance { Label = "REC", BackgroundColor = "#c8102e", LabelColor = "#ffffff" },
        },
        Unavailable,
    ];

    public override string Id => "long-recording";

    public override LocalizedText Name => Literal("Start or stop long recording");

    public override LocalizedText Description =>
        Literal("Starts a long recording in Medal, or stops the one running. The button turns red while recording.");

    // A running recording can always be stopped, so "recording" wins over "unavailable".
    public Task<ActionStateSnapshot?> GetActionStateAsync(IReadOnlyDictionary<string, object?> parameters, CancellationToken cancellationToken) =>
        State(States, Medal.Status.SessionRecording ? "recording" : Medal.Status.CanCapture ? "idle" : "unavailable");

    protected override Task RunAsync(ActionExecutionContext context) => Medal.ToggleLongRecordingAsync(context.CancellationToken);
}

public sealed class BookmarkAction(MedalClient medal) : MedalAction(medal), IStateProviderActionDefinition
{
    // Bookmarks only mark a long recording, so the button is grey without one.
    public Task<ActionStateSnapshot?> GetActionStateAsync(IReadOnlyDictionary<string, object?> parameters, CancellationToken cancellationToken) =>
        State(ReadyStates, Medal.Status.SessionRecording ? "ready" : "unavailable");

    public override string Id => "bookmark";

    public override LocalizedText Name => Literal("Add bookmark");

    public override LocalizedText Description => Literal("Marks this moment in the long recording that is running.");

    protected override Task RunAsync(ActionExecutionContext context) => Medal.AddBookmarkAsync(context.CancellationToken);
}

/// <summary>Opens Medal, or brings it to the front when it already runs.</summary>
public sealed class OpenMedalAction : IActionDefinition, IActionExecutor
{
    public string Id => "open";

    public LocalizedText Name => LocalizedText.FromLiteral("Open Medal");

    public LocalizedText Description => LocalizedText.FromLiteral("Starts Medal, or brings it to the front.");

    public IReadOnlyList<ActionParameter> Parameters { get; } = [];

    public MacroDeckPlatform Platforms => MacroDeckPlatform.Windows;

    public string? Role => null;

    public ActionRiskCategory RiskCategory => ActionRiskCategory.Programs;

    public IActionExecutor CreateExecutor() => this;

    public Task<ActionResult> ExecuteAsync(ActionExecutionContext context) => Task.FromResult(MedalApp.Launch()
        ? ActionResult.Success()
        : ActionResult.Failed(ActionErrorCodes.NotFound, LocalizedText.FromLiteral("Medal isn't installed on this PC.")));
}

internal static class MedalApp
{
    // Medal's installer puts its launcher here; running it again focuses the open window.
    private static readonly string Launcher =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Medal", "Medal.exe");

    public static bool IsRunning
    {
        get
        {
            var running = Process.GetProcessesByName("Medal");
            foreach (var process in running)
            {
                process.Dispose();
            }

            return running.Length > 0;
        }
    }

    public static bool Launch()
    {
        if (!File.Exists(Launcher))
        {
            return false;
        }

        Process.Start(new ProcessStartInfo(Launcher) { UseShellExecute = true })?.Dispose();
        return true;
    }
}
