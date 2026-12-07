using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Windows.AppNotifications;
using System.Reflection;
using System.Xml.Linq;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;

int passed = 0;

void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
    passed++;
    Console.WriteLine("PASS " + message);
}

using var gateway = new NotificationService(NullLogger<NotificationService>.Instance);
var os = AppNotificationManager.Default;
int activations = 0;
gateway.SendNotification("Unregistered", "Must not send");
os.Supported = false;
gateway.Initialize(() => activations++);
Check(os.Registrations == 0 && os.Sent.Count == 0, "unregistered and unsupported delivery are skipped");
os.Supported = true;
gateway.Initialize(() => activations++);
gateway.Initialize(() => activations++);
os.Invoke();
Check(os.Registrations == 1 && activations == 1, "initialization is idempotent and forwards notification activation");

Parallel.For(0, 100, _ => gateway.SendNotification("Atmos", "Busy", "atmos-busy"));
Check(os.Sent.Count == 1, "concurrent identical failures produce one system notification");
gateway.SendNotification("Atmos", "Disconnected", "atmos-disconnected");
Check(os.Sent.Count == 2, "a different failure is not suppressed");
os.Fail = true;
gateway.SendNotification("Metadata", "Could not write", "metadata");
os.Fail = false;
gateway.SendNotification("Metadata", "Could not write", "metadata");
Check(os.Sent.Count == 3, "OS failure is non-fatal and does not suppress a later successful delivery");
var cache = (Dictionary<string, long>)typeof(NotificationService).GetField("_lastSent", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(gateway)!;
cache[os.Sent[0].Tag] = Environment.TickCount64 - 31_000;
gateway.SendNotification("Atmos", "Busy again", "atmos-busy");
Check(os.Sent.Count == 4 && os.Sent[0].Tag == os.Sent[3].Tag, "cooldown expires and stable tag replaces the prior notification");
for (int i = 0; i < 300; i++) gateway.SendNotification("Failure", "Distinct", "key-" + i);
Check(cache.Count == 128, "deduplication storage is bounded");

int prior = os.Sent.Count;
string path = Path.Combine("ignored-private-parent", "Rock & 'Roll' 🎧.m3u8");
var writePending = new TaskCompletionSource<FavoriteM3u8ExportResult>(TaskCreationOptions.RunContinuationsAsynchronously);
var saveAndNotify = gateway.CompleteFavoriteExportAsync(path, () => writePending.Task);
Check(os.Sent.Count == prior && !saveAndNotify.IsCompleted, "no successful notification until the pending save completes");
writePending.SetResult(new FavoriteM3u8ExportResult(17, 3));
Check(await saveAndNotify == new FavoriteM3u8ExportResult(17, 3) && os.Sent.Count == prior + 1,
    "only one notification after a successful save");
var partial = XElement.Parse(os.Sent[^1].Payload).Elements("text").Select(text => text.Value).ToArray();
Check(partial.SequenceEqual(["Favorites exported", "17 favorites saved, 3 skipped. File: Rock & 'Roll' 🎧.m3u8"]),
    "literal filename and exact counts display with valid XML and no parent path");

await gateway.CompleteFavoriteExportAsync(path, () => Task.FromResult(new FavoriteM3u8ExportResult(3, 0)));
var full = XElement.Parse(os.Sent[^1].Payload).Elements("text").Select(text => text.Value).ToArray();
Check(os.Sent.Count == prior + 2 && os.Sent[^1].Tag != os.Sent[^2].Tag &&
    full.SequenceEqual(["Favorites exported", "3 favorites saved to Rock & 'Roll' 🎧.m3u8."]),
    "independent saves to the same filename each notify without displaying zero skips");

prior = os.Sent.Count;
Check(await gateway.CompleteFavoriteExportAsync(path, () => Task.FromResult(new FavoriteM3u8ExportResult(0, 8))) ==
    new FavoriteM3u8ExportResult(0, 8) && os.Sent.Count == prior, "zero written does not notify");
try
{
    await gateway.CompleteFavoriteExportAsync(path,
        () => Task.FromCanceled<FavoriteM3u8ExportResult>(new CancellationToken(true)));
    throw new Exception("Expected cancellation");
}
catch (OperationCanceledException)
{
    Check(os.Sent.Count == prior, "cancelled save does not notify");
}
try
{
    await gateway.CompleteFavoriteExportAsync(path, () => Task.FromException<FavoriteM3u8ExportResult>(new IOException("full disk")));
    throw new Exception("Expected an I/O exception");
}
catch (IOException)
{
    Check(os.Sent.Count == prior, "failed save does not notify or hide the error");
}
os.Fail = true;
Check(await gateway.CompleteFavoriteExportAsync(path, () => Task.FromResult(new FavoriteM3u8ExportResult(3, 0))) ==
    new FavoriteM3u8ExportResult(3, 0) && os.Sent.Count == prior, "failed OS delivery preserves a successful export");
os.Fail = false;
string longName = "Start\u0001" + string.Concat(Enumerable.Repeat("🎵", 70)) + ".m3u8";
await gateway.CompleteFavoriteExportAsync(longName, () => Task.FromResult(new FavoriteM3u8ExportResult(1, 0)));
string bounded = XElement.Parse(os.Sent[^1].Payload).Elements("text").Last().Value;
Check(bounded.Contains("….", StringComparison.Ordinal) && bounded.Length < 125 &&
    !bounded.Contains('\u0001') && !bounded.EnumerateRunes().Any(rune => rune.Value == 0xfffd),
    "filename is bounded without splitting Unicode or emitting invalid XML characters");

using var entered = new ManualResetEventSlim();
using var release = new ManualResetEventSlim();
os.BeforeShow = () => { entered.Set(); release.Wait(); };
var send = Task.Run(() => gateway.SendNotification("Last", "In flight", "last"));
Check(entered.Wait(2000), "delivery entered the OS boundary");
var dispose = Task.Run(gateway.Dispose);
release.Set();
await Task.WhenAll(send, dispose);
int finalCount = os.Sent.Count;
gateway.Dispose();
gateway.SendNotification("Late", "Must not send", "late");
os.Invoke();
Check(os.Sent.Count == finalCount && cache.Count == 0 && os.Unregistrations == 1 &&
    activations == 1, "shutdown finishes in-flight delivery, unregisters once and rejects late signals");
Console.WriteLine($"Notification regression: {passed}/{passed} passed (OS boundary simulated).");
