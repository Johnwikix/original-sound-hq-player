using Microsoft.Extensions.Logging;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;
using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace WinUIMusicPlayer.Services;

/// <summary>Global notification gateway: bounded deduplication and non-fatal delivery.</summary>
public sealed partial class NotificationService(ILogger<NotificationService> logger) : IDisposable
{
    private readonly ILogger<NotificationService> _logger = logger;
    private readonly object _gate = new();
    private readonly Dictionary<string, long> _lastSent = new(StringComparer.Ordinal);
    private AppNotificationManager? _manager;
    private Action? _requestForeground;
    private bool _disposed;

    /// <summary>Called by the primary application's STA before reading package activation arguments.</summary>
    internal void Initialize(Action requestForeground)
    {
        lock (_gate)
        {
            if (_disposed || _manager is not null) return;
            try
            {
                if (!AppNotificationManager.IsSupported()) return;
                var manager = AppNotificationManager.Default;
                Volatile.Write(ref _requestForeground, requestForeground);
                manager.NotificationInvoked += OnNotificationInvoked;
                try { manager.Register(); }
                catch
                {
                    manager.NotificationInvoked -= OnNotificationInvoked;
                    throw;
                }
                _manager = manager;
            }
            catch (Exception ex)
            {
                Volatile.Write(ref _requestForeground, null);
                _logger.LogWarning(ex, "System notifications could not be registered");
            }
        }
    }

    private void OnNotificationInvoked(AppNotificationManager sender, AppNotificationActivatedEventArgs args)
        => Volatile.Read(ref _requestForeground)?.Invoke();

    public void SendNotification(string title, string content, string? key = null)
    {
        lock (_gate)
        {
            if (_manager is not { } manager) return;
            string tag = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key ?? title + "\n" + content)))[..16];
            long now = Environment.TickCount64;
            if (_lastSent.TryGetValue(tag, out long previous) && now - previous < 30_000) return;
            try
            {
                var notification = new AppNotificationBuilder().AddText(title).AddText(content).BuildNotification();
                notification.Tag = tag;
                notification.Group = "Player";
                manager.Show(notification);
                if (_lastSent.Count >= 128 && !_lastSent.ContainsKey(tag))
                {
                    string? oldest = null;
                    long oldestTime = long.MaxValue;
                    foreach (var entry in _lastSent)
                    {
                        if (entry.Value >= oldestTime) continue;
                        oldest = entry.Key;
                        oldestTime = entry.Value;
                    }
                    if (oldest != null) _lastSent.Remove(oldest);
                }
                _lastSent[tag] = now;
            }
            catch (Exception ex) { _logger.LogWarning(ex, "System notification could not be delivered"); }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _lastSent.Clear();
            Volatile.Write(ref _requestForeground, null);
            if (_manager is not { } manager) return;
            _manager = null;
            try { manager.NotificationInvoked -= OnNotificationInvoked; }
            catch (Exception ex) { _logger.LogWarning(ex, "Notification activation handler could not be removed"); }
            try { manager.Unregister(); }
            catch (Exception ex) { _logger.LogWarning(ex, "System notifications could not be unregistered"); }
        }
    }
}
