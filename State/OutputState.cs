using CommunityToolkit.Mvvm.ComponentModel;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.Model;
using System.Collections.ObjectModel;

namespace WinUIMusicPlayer.State;

/// <summary>后端确认的输出展示状态，与用户请求的音频偏好分开。</summary>
public sealed class OutputState : ObservableObject
{
    internal bool IsApplyingDeviceLists { get; set; }
    public ObservableCollection<BassOutputDevice> BassOutputDevices { get; } = new();
    public BassOutputDevice SelectedDevice { get; set => SetProperty(ref field, value); } = null!;
    public ActualOutputPresentation ActualOutput { get; internal set => SetProperty(ref field, value); } = OutputDeviceText.Waiting;
    public ObservableCollection<BassOutputDevice> AtmosDevices { get; } = new();
    internal void NotifyAtmosDevicesChanged() => OnPropertyChanged("SelectedAtmosDevice");
    public string AtmosStatusText { get; internal set => SetProperty(ref field, value); } = ToolUtils.GetString("AtmosWaiting");
    public string SurroundStatusText { get; internal set => SetProperty(ref field, value); } = ToolUtils.GetString("SurroundWaiting");
}
