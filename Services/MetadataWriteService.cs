using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace WinUIMusicPlayer.Services;

/// <summary>后台重试持久化标签任务，退出时未完成的任务留待下次启动。</summary>
public sealed class MetadataWriteService(MusicDatabaseService database, AppLifecycle lifecycle, ShutdownCoordinator shutdown,
    ILogger<MetadataWriteService> logger) : BackgroundService
{
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        // 启动中退出时 Host 可能还未登记 Stop，清理阶段仍须等在途写入收尾。
        shutdown.RegisterCleanup(() => StopAsync(CancellationToken.None));
        return base.StartAsync(cancellationToken);
    }

    public override Task StopAsync(CancellationToken cancellationToken) =>
        // 同步保存标签不可中断，必须等保存结果和队列确认完成。
        base.StopAsync(CancellationToken.None);

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, lifecycle.StoppingToken);
        var token = lifetime.Token;
        try
        {
            await database.WhenInitialized.WaitAsync(token).ConfigureAwait(false);
            while (true)
            {
                TimeSpan delay;
                try { delay = await database.FlushDueMetadataWritesAsync(token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                catch (Exception ex)
                {
                    logger.LogError(ex, "重试标签写入队列失败");
                    delay = TimeSpan.FromSeconds(3);
                }
                await database.WaitForMetadataWritesAsync(delay, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }
}
