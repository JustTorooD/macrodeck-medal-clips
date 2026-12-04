// Checks the plugin: dotnet run --project MedalDeck.Probe. The first checks need nothing; the live ones need Medal open
// with a game recording. Saves nothing.
using System.Text.Json;
using MedalDeck;
void Check(bool ok, string what) { Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {what}"); if (!ok) Environment.ExitCode = 1; }
Check(ClipAction.Format(30) == "30 seconds", "format 30");
Check(ClipAction.Format(120) == "2 minutes", "format 120");
Check(ClipAction.Format(90) == "1 min 30 s", "format 90");
// Medal sends null for sessionStartTime when no long recording runs; reading it once crashed the client.
var parsed = MedalClient.ParseStatus(JsonDocument.Parse(
    """{"recorderStatus":"capturing","canCapture":true,"sessionRecording":false,"sessionStartTime":null,"clipLengths":[120,30,"x"],"game":null}""").RootElement);
Check(parsed is { RecorderStatus: "capturing", CanCapture: true, SessionStart: null, Game: null } && parsed.ClipLengths.SequenceEqual([30, 120]), "parses status with nulls");
var started = MedalClient.ParseStatus(JsonDocument.Parse("""{"sessionRecording":true,"sessionStartTime":1796399239000,"game":{"name":"Minecraft"}}""").RootElement);
Check(started is { SessionRecording: true, CanCapture: false, Game: "Minecraft" } && started.SessionStart == DateTimeOffset.FromUnixTimeMilliseconds(1796399239000), "parses a running long recording");
Check(MedalClient.ParseStatus(JsonDocument.Parse("[]").RootElement) is null, "ignores a non-object status");
using var medal = new MedalClient(new ConsoleLog());
var online = new TaskCompletionSource();
medal.StatusChanged += s => { Console.WriteLine($"status: {s}"); if (s.IsOnline) online.TrySetResult(); };
medal.Start();
Check(await Task.WhenAny(online.Task, Task.Delay(8000)) == online.Task, "connects and reads status");
Console.WriteLine($"lengths: {string.Join(",", medal.Status.ClipLengths)} game: {medal.Status.Game}");
try { await medal.CaptureClipAsync(9999, CancellationToken.None); Check(false, "invalid length refused"); }
catch (MedalRefusedException e) { Check(e.Code == "INVALID_LENGTH", $"invalid length refused ({e.Code})"); }
sealed class ConsoleLog : Microsoft.Extensions.Logging.ILogger
{
    public IDisposable? BeginScope<T>(T state) where T : notnull => null;
    public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel l) => true;
    public void Log<T>(Microsoft.Extensions.Logging.LogLevel l, Microsoft.Extensions.Logging.EventId id, T s, Exception? e, Func<T, Exception?, string> f) => Console.WriteLine($"[{l}] {f(s, e)} {e}");
}
