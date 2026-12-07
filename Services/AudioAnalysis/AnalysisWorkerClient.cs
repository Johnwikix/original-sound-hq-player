using System;
using BassPlayerIpc.Shared;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.AudioAnalysis;
namespace WinUIMusicPlayer.Services.AudioAnalysis;

internal sealed class AnalysisWorkerException(string stage, string reason, bool isTrackFailure = false) : IOException(reason)
{
    public string Stage { get; } = stage;
    public bool IsTrackFailure { get; } = isTrackFailure;
}

/// <summary>串行拥有一个按需启动的进程；取消必须先确认进程退出再释放输入租约。</summary>
public sealed class AnalysisWorkerClient : IAsyncDisposable
{
    private Process? _process;
    /// <summary>发送单个固定任务；没有网络或播放进程依赖。</summary>
    public Task<float[]> AnalyzeAsync(string path, CancellationToken token) => AnalyzeAsync(new AudioInput(path), token);

    public async Task<float[]> AnalyzeAsync(AudioInput input, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        input.Validate();
        if (_process is null || _process.HasExited)
        {
            await DisposeAsync();
            string executable = Path.Combine(AppContext.BaseDirectory, "AudioAnalysisWorker.exe");
            try
            {
                _process = Process.Start(new ProcessStartInfo(executable)
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
                    WorkingDirectory = AppContext.BaseDirectory
                }) ?? throw new AnalysisWorkerException("worker-start", "Process.Start returned no process.");
            }
            catch (Win32Exception ex)
            {
                throw new AnalysisWorkerException("worker-start", "Windows error " + ex.NativeErrorCode.ToString(CultureInfo.InvariantCulture));
            }
        }
        var process = _process;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(4));
        string stage = "send-request";
        AnalysisReply? reply;
        try
        {
            // 老版 worker 只识别 Path。区间任务不给它整轨路径，接错版本时明确失败。
            var request = input.SampleRange is null ? new AnalysisRequest(input.Path) : new AnalysisRequest("", input);
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(request, AnalysisJsonContext.Default.AnalysisRequest).AsMemory(), deadline.Token);
            await process.StandardInput.FlushAsync(deadline.Token);
            stage = "read-reply";
            string? line = await process.StandardOutput.ReadLineAsync(deadline.Token);
            if (line is null)
            {
                string reason = process.HasExited
                    ? "Worker exited before replying. Exit code " + process.ExitCode.ToString(CultureInfo.InvariantCulture)
                    : "Worker closed its output before replying.";
                throw new AnalysisWorkerException("worker-exit", reason, isTrackFailure: true);
            }
            stage = "reply-protocol";
            if (line.Length > 32768) throw new AnalysisWorkerException(stage, "Worker reply exceeded 32768 characters.");
            reply = JsonSerializer.Deserialize(line, AnalysisJsonContext.Default.AnalysisReply);
            if (reply is null) throw new AnalysisWorkerException(stage, "Worker reply was empty.");
            if (reply.Features is { } vector)
            {
                if (vector.Length != 384) throw new AnalysisWorkerException(stage, "Worker returned an incorrect number of features.");
                foreach (float value in vector)
                    if (!float.IsFinite(value)) throw new AnalysisWorkerException(stage, "Worker returned a non-finite feature.");
                return vector;
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            await DisposeAsync();
            throw new AnalysisWorkerException("worker-timeout", "No complete worker reply within four minutes.", isTrackFailure: true);
        }
        catch (Exception ex)
        {
            await DisposeAsync();
            if (ex is OperationCanceledException or AnalysisWorkerException) throw;
            throw new AnalysisWorkerException(stage, ex.GetType().Name + " while exchanging the worker request.");
        }

        // The worker answered normally and can handle the next track, even when this file could not be analyzed.
        throw new AnalysisWorkerException("track-analysis", SafeReason(reply.Error), isTrackFailure: true);
    }

    internal static string SafeReason(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason)) return "Worker did not provide a reason.";
        if (reason.Length > 512 || reason.AsSpan().IndexOfAny("/\\@?=%#") >= 0)
            return "Worker diagnostic omitted because it contains path or link data.";
        foreach (char character in reason)
            if (char.IsControl(character)) return "Worker diagnostic omitted because it contains control characters.";
        return reason;
    }

    /// <summary>先停止并等待真实进程，再释放管道；重复调用安全。</summary>
    public async ValueTask DisposeAsync()
    {
        var process = _process;
        _process = null;
        if (process is null) return;
        try
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) when (process.HasExited) { }
            catch (Win32Exception)
            {
                // 即使终止请求失败，也保留所有权并等待受限任务/空闲超时真正退出。
                process.StandardInput.Close();
            }
            await process.WaitForExitAsync();
        }
        finally { process.Dispose(); }
    }
}
