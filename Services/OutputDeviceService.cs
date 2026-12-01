using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Threading;
using BassPlayerIpc.Shared;
using Microsoft.UI.Dispatching;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using WinUIMusicPlayer.State;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.Services;

/// <summary>输出设备枚举与选择适配。停止后拒绝迟到枚举结果，等待实际枚举完成再释放 IPC。</summary>
public sealed class OutputDeviceService(
    AppState state, MusicDatabaseService database, ILogger<OutputDeviceService> logger) : IDisposable
{
    private Task _refresh = Task.CompletedTask;
    private bool _started, _stopped;
    private bool _restoringSavedDevice;
    private IpcService? _ipc;
    private DispatcherQueue? _dispatcher;
    private int _outputUpdateQueued;
    private (ActualOutputMode Mode, string? DeviceId, ConfirmedAudioOutput? Details, string? DeviceName) _presentedOutput;

    public void Attach(IpcService ipc, DispatcherQueue dispatcher)
    {
        if (_stopped || _ipc is not null) return;
        _ipc = ipc;
        _dispatcher = dispatcher;
        ipc.DspStateChanged += OnDspStateChanged;
        RefreshActualOutput();
    }

    private void OnDspStateChanged()
    {
        if (_dispatcher is not { } dispatcher || Interlocked.Exchange(ref _outputUpdateQueued, 1) != 0) return;
        if (!dispatcher.TryEnqueue(() =>
        {
            Interlocked.Exchange(ref _outputUpdateQueued, 0);
            RefreshActualOutput();
        })) Interlocked.Exchange(ref _outputUpdateQueued, 0);
    }

    private void RefreshActualOutput()
    {
        if (_stopped || state.Lifecycle.Phase == AppPhase.Stopping) return;
        var latest = _ipc is { IsConnected: true } ipc ? ipc.CurrentDspState?.State : null;
        var mode = latest?.ActualOutput ?? ActualOutputMode.None;
        var id = latest?.OutputDeviceId;
        var details = latest?.ConfirmedOutput;
        var name = details?.DeviceName;
        if (mode != ActualOutputMode.None && string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(id))
        {
            foreach (var item in state.Output.BassOutputDevices)
            {
                if (!item.IsAvailable || !string.Equals(item.EndpointId, id, StringComparison.OrdinalIgnoreCase)) continue;
                name = item.Name;
                break;
            }
        }
        var next = (mode, id, details, name);
        if (_presentedOutput == next) return;
        _presentedOutput = next;
        state.Output.ActualOutputText = OutputDeviceText.Format(mode, details, name);
    }

    public void Start()
    {
        if (_started || _stopped) return;
        _started = true;
        state.Output.PropertyChanged += Changed;
    }
    public Task RefreshAsync(bool restoreSavedDevice = false)
    {
        if (IsStopping) return Task.CompletedTask;
        Start();
        _restoringSavedDevice |= restoreSavedDevice;
        return _refresh.IsCompleted ? _refresh = RefreshDevicesCoreAsync() : _refresh;
    }

    private bool IsStopping => _stopped || state.Lifecycle.Phase == AppPhase.Stopping;

    private void Changed(object? sender, PropertyChangedEventArgs e)
    {
        if (IsStopping || state.Output.IsApplyingDeviceLists || !state.Lifecycle.IsReady
            || e.PropertyName != nameof(OutputState.SelectedDevice)
            || state.Output.SelectedDevice is not { IsAvailable: true } value)
            return;

        if (value.OutputMode == "ASIO")
            AppSettings.BassASIODeviceId = value.AsioId;
        else
        {
            AppSettings.BassOutputDeviceId = value.Id;
            AppSettings.WasapiEndpointId = value.EndpointId;
        }
        AppSettings.DeviceName = value.Name;
        AppSettings.OutputMode = value.OutputMode;

        var devices = state.Output.BassOutputDevices;
        for (int index = devices.Count - 1; index >= 0; index--)
        {
            if (!devices[index].IsAvailable) devices.RemoveAt(index);
        }
        _ = database.SaveSettingAsync();
        AppSettings.OnOutputSettingsChanged();
    }

    private async Task RefreshDevicesCoreAsync()
    {
        try
        {
            var ipc = _ipc ?? App.Services.GetRequiredService<IpcService>();
            if (!ipc.IsConnected) await ipc.InitializingAsync();
            if (IsStopping || !ipc.IsConnected) return;

            var asioDevices = await ipc.GetOutputDeviceOptionsAsync(asio: true);
            if (IsStopping) return;
            var wasapiDevices = await ipc.GetOutputDeviceOptionsAsync(asio: false);
            if (IsStopping) return;

            List<BassOutputDevice> devices =
            [
                CreateDevice("DirectSound", "DefaultDevice"),
                CreateDevice("WasapiShared", "DefaultDevice"),
                CreateDevice("WasapiExclusivePush", "DefaultDevice"),
                CreateDevice("WasapiExclusiveEvent", "DefaultDevice")
            ];
            foreach (var (id, name, endpointId) in asioDevices)
                devices.Add(CreateDevice("ASIO", name, endpointId: endpointId, asioId: id));

            var endpoints = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (id, name, endpointId) in wasapiDevices)
            {
                if (string.IsNullOrEmpty(endpointId) || !endpoints.Add(endpointId)) continue;
                devices.Add(CreateDevice("WasapiShared", name, id, endpointId));
                devices.Add(CreateDevice("WasapiExclusivePush", name, id, endpointId));
                devices.Add(CreateDevice("WasapiExclusiveEvent", name, id, endpointId));
            }
            ApplyDevices(devices);
        }
        catch (Exception ex)
        {
            if (!IsStopping) logger.LogWarning(ex, "Audio output device enumeration failed");
        }
        finally
        {
            _restoringSavedDevice = false;
        }
    }

    private void ApplyDevices(List<BassOutputDevice> devices)
    {
        // Resolve the preference after the await so a selection made during enumeration wins.
        string mode = AppSettings.OutputMode;
        string name = AppSettings.DeviceName;
        var current = state.Output.SelectedDevice;
        string? endpointId = mode switch
        {
            "ASIO" => current is { OutputMode: "ASIO" } && current.Name == name ? current.EndpointId : null,
            "DirectSound" => null,
            _ => AppSettings.WasapiEndpointId
        };
        var selected = devices.Find(device => device.OutputMode == mode && (string.IsNullOrEmpty(endpointId)
            ? device.Name == name
            : string.Equals(device.EndpointId, endpointId, StringComparison.OrdinalIgnoreCase)));

        if (_restoringSavedDevice)
        {
            if (selected is null)
            {
                // Initial restore has always fallen back to the default if the saved device is missing.
                selected = devices[0];
                AppSettings.OutputMode = selected.OutputMode;
                AppSettings.BassOutputDeviceId = selected.Id;
                AppSettings.WasapiEndpointId = null;
                AppSettings.DeviceName = selected.Name;
                AppSettings.OnOutputSettingsChanged();
            }
            else if (selected.OutputMode.StartsWith("Wasapi", StringComparison.Ordinal))
            {
                AppSettings.BassOutputDeviceId = selected.Id;
                AppSettings.WasapiEndpointId = selected.EndpointId;
            }
        }
        if (selected is null)
        {
            selected = CreateDevice(mode, name, AppSettings.BassOutputDeviceId, endpointId, AppSettings.BassASIODeviceId);
            selected.IsAvailable = false;
            selected.Tag = string.Format(ToolUtils.GetString("OutputDisconnectedDevice"), selected.Tag);
            devices.Add(selected);
        }

        state.Output.IsApplyingDeviceLists = true;
        try
        {
            int selectedIndex = devices.IndexOf(selected);
            var options = state.Output.BassOutputDevices;
            UpdateDeviceItems(options, devices);
            state.Output.SelectedDevice = options[selectedIndex];
            RefreshAtmosDevices();
            RefreshActualOutput();
        }
        finally
        {
            state.Output.IsApplyingDeviceLists = false;
        }
    }

    private static BassOutputDevice CreateDevice(string mode, string name, int id = -1, string? endpointId = null, int asioId = -1)
    {
        string modeLabel = mode switch
        {
            "WasapiShared" => ToolUtils.GetString("WasapiSharedText"),
            "WasapiExclusivePush" => ToolUtils.GetString("WasapiExclusivePushText"),
            "WasapiExclusiveEvent" => ToolUtils.GetString("WasapiExclusiveEventText"),
            _ => mode
        };
        string displayName = name == "DefaultDevice" ? ToolUtils.GetString("DefaultDevice") : name;
        return new BassOutputDevice
        {
            Name = name,
            Tag = $"{displayName} [{modeLabel}]",
            OutputMode = mode,
            Id = id,
            EndpointId = endpointId,
            AsioId = asioId
        };
    }

    // Preserve equal items and avoid a collection reset that would disrupt an open dropdown's scroll position.
    private static bool UpdateDeviceItems(ObservableCollection<BassOutputDevice> items, List<BassOutputDevice> desired)
    {
        bool changed = false;
        for (int index = items.Count - 1; index >= 0; index--)
        {
            var existing = items[index];
            if (desired.Exists(candidate => SameOption(existing, candidate))) continue;
            items.RemoveAt(index);
            changed = true;
        }
        for (int index = 0; index < desired.Count; index++)
        {
            var candidate = desired[index];
            int oldIndex = index;
            while (oldIndex < items.Count && !SameOption(items[oldIndex], candidate)) oldIndex++;
            if (oldIndex < items.Count)
            {
                var existing = items[oldIndex];
                existing.Id = candidate.Id;
                existing.AsioId = candidate.AsioId;
                if (oldIndex == index) continue;
                items.Move(oldIndex, index);
            }
            else
                items.Insert(index, candidate);
            changed = true;
        }
        while (items.Count > desired.Count)
        {
            items.RemoveAt(items.Count - 1);
            changed = true;
        }
        return changed;
    }

    private static bool SameOption(BassOutputDevice left, BassOutputDevice right) =>
        left.IsAvailable == right.IsAvailable
        && left.OutputMode == right.OutputMode && left.Name == right.Name && left.Tag == right.Tag
        && string.Equals(left.EndpointId, right.EndpointId, StringComparison.OrdinalIgnoreCase)
        && (!string.IsNullOrEmpty(left.EndpointId) || (left.Id == right.Id && left.AsioId == right.AsioId));

    private void RefreshAtmosDevices()
    {
        var devices = new List<BassOutputDevice>
        {
            new() { EndpointId = "", Name = ToolUtils.GetString("AtmosCurrentDevice") }
        };
        string? savedEndpoint = state.Preferences.Audio.AtmosEndpointId;
        bool found = string.IsNullOrEmpty(savedEndpoint);
        foreach (var device in state.Output.BassOutputDevices)
        {
            if (!device.IsAvailable || device.OutputMode != "WasapiShared" || string.IsNullOrEmpty(device.EndpointId)) continue;
            devices.Add(device);
            found |= string.Equals(device.EndpointId, savedEndpoint, StringComparison.OrdinalIgnoreCase);
        }
        if (!found)
            devices.Add(new BassOutputDevice { EndpointId = savedEndpoint, Name = ToolUtils.GetString("AtmosSavedDeviceUnavailable") });
        if (UpdateDeviceItems(state.Output.AtmosDevices, devices)) state.Output.NotifyAtmosDevicesChanged();
    }

    public async Task StopAsync()
    {
        Dispose();
        await _refresh;
    }
    public void Dispose()
    {
        if (_stopped) return;
        _stopped = true;
        state.Output.PropertyChanged -= Changed;
        if (_ipc is not null) _ipc.DspStateChanged -= OnDspStateChanged;
        if (_dispatcher is { HasThreadAccess: true }) state.Output.ActualOutputText = OutputDeviceText.Waiting;
    }
}
