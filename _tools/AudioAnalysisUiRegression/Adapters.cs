using Microsoft.Extensions.DependencyInjection;
using WinUIMusicPlayer.Services.AudioAnalysis;
namespace WinUIMusicPlayer
{
    public static class App { public static IServiceProvider Services { get; set; } = null!; }
}
namespace WinUIMusicPlayer.Utils
{
    public static class ToolUtils
    {
        private static readonly Dictionary<string,string> Values=System.Xml.Linq.XDocument.Load(Path.Combine(AppContext.BaseDirectory,"resources.resw")).Root!.Elements("data").ToDictionary(x=>(string)x.Attribute("name")!,x=>(string)x.Element("value")!);
        public static string GetString(string key)=>Values.TryGetValue(key,out var value)?value:key;
    }
}
internal sealed class Source : IAudioAnalysisSettingsSource
{
    private AnalysisProgress _progress = new();
    public AnalysisProgress Progress => Volatile.Read(ref _progress);
    public int RetryRequests { get; private set; }
    public TaskCompletionSource<bool> AdmitRetry { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public event Action? Changed;
    public async Task SetEnabledAsync(bool enabled) { await Task.Delay(40); Publish(Progress with {Enabled=enabled,Running=false,Phase=enabled?"Idle":"Disabled",CurrentTitle=""}); }
    public async Task<bool> RetryFailedAsync()
    {
        RetryRequests++;
        if (!await AdmitRetry.Task) return false;
        Publish(Progress with { RetryPending = true });
        return true;
    }

    public void Publish(AnalysisProgress progress)
    {
        Volatile.Write(ref _progress, progress);
        Changed?.Invoke();
    }
}
