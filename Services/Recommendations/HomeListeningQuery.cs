using SQLite;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model.Recommendations;

namespace WinUIMusicPlayer.Services.Recommendations;

/// <summary>在 SQLite 中聚合有限窗口历史，避免把完整会话表物化到首页。</summary>
public static class HomeListeningQuery
{
    private const string EligibleRowsSql =
        "SELECT MusicId, COUNT(*) AS Count, MAX(StartedAt) AS LastPlayedTicks, " +
        "SUM(MIN(1.0, DurationPlayedMs / TotalDurationMs) / " +
        "(1.0 + MAX(0.0, (? - StartedAt) / 864000000000.0) / 30.0)) AS Weight " +
        "FROM PlaybackHistory WHERE StartedAt >= ? AND StartedAt <= ? AND MusicId > 0 " +
        "AND TotalDurationMs > 0 AND DurationPlayedMs >= TotalDurationMs * ?";

    internal const string AggregateSql = EligibleRowsSql + " GROUP BY MusicId";
    private const string EndedAggregateSql = EligibleRowsSql + " AND (EndedAt IS NULL OR EndedAt <= ?) GROUP BY MusicId";

    /// <summary>读取最近九十天的有效收听，三十天前的单次信号衰减至一半。</summary>
    public static async Task<List<HomeListening>> ReadAsync(SQLiteAsyncConnection database, DateTime nowUtc,
        double qualifiedRatio, CancellationToken token, DateTime? endedByUtc = null)
    {
        token.ThrowIfCancellationRequested();
        // 使用 SQLite 基础算术实现双曲衰减，不要求原生库启用额外数学函数。
        long startTicks = nowUtc.AddDays(-90).Ticks;
        // 首页按会话结束时间限制本批输入，旧记录中缺省的结束时间仍可计入。
        var rows = endedByUtc is { } cutoff
            ? await database.QueryAsync<HomeListening>(EndedAggregateSql, nowUtc.Ticks, startTicks, nowUtc.Ticks,
                qualifiedRatio, cutoff.Ticks).ConfigureAwait(false)
            : await database.QueryAsync<HomeListening>(AggregateSql, nowUtc.Ticks, startTicks, nowUtc.Ticks,
                qualifiedRatio).ConfigureAwait(false);
        // 等待查询实际完成后检查取消；不能把取消等待当作数据库工作已经结束。
        token.ThrowIfCancellationRequested();
        return rows;
    }
}
