using AppearanceUiRegression;
using BassPlayerIpc.Shared;
using CommunityToolkit.WinUI.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinUIMusicPlayer.ViewModel.Controls;

internal static class PcmSettingsRegression
{
    internal static async Task RunAsync(Panel host)
    {
        var vm = new DspSettingsViewModel();
        var view = new PcmControl(vm);
        host.Children.Add(view);
        try
        {
            await Task.Delay(100);
            ComboBox mode = (ComboBox)view.FindName("ResampleMode");
            ComboBox target = (ComboBox)view.FindName("ResampleTarget");
            NumberBox ceiling = (NumberBox)view.FindName("Ceiling");
            ComboBox preset = (ComboBox)view.FindName("CrossfeedPreset");
            NumberBox amount = (NumberBox)view.FindName("CrossfeedAmount");
            NumberBox cutoff = (NumberBox)view.FindName("CrossfeedCutoff");
            vm.LoadSavedRate();
            vm.PublishPcmState(true);
            Check(!target.IsEnabled, "Source mode must disable the target");
            mode.SelectedIndex = 1;
            Check(target.IsEnabled && vm.ResampleTargetLabel == "Target sample rate", "Fixed rate did not enable target");
            target.SelectedIndex = 3;
            mode.SelectedIndex = 2;
            Check(target.IsEnabled && vm.ResampleTargetLabel == "Integer-multiple rate limit", "Integer mode label did not update");
            int limitMode = (int)PcmResampleMode.DownsampleAboveLimit;
            mode.SelectedIndex = limitMode;
            var targetCard = (SettingsCard)view.FindName("ResampleTargetCard");
            Check(mode.Items.Count == 4 && ((ComboBoxItem)mode.SelectedItem).Content as string == "Downsample above limit"
                && vm.ResampleModeIndex == limitMode && target.IsEnabled && target.SelectedIndex == 3
                && targetCard.Header as string == "Sample rate limit", "Downsample mode selection or limit binding failed");
            vm.ResampleModeIndex = -1;
            vm.ResampleModeIndex = 4;
            Check(mode.SelectedIndex == limitMode, "Invalid mode changed the selection");
            mode.SelectedIndex = 0;
            Check(!target.IsEnabled && target.SelectedIndex == 3, "Source mode lost the stored target");
            vm.ResampleModeIndex = limitMode;
            Check(mode.SelectedIndex == limitMode && target.IsEnabled && target.SelectedIndex == 3,
                "ViewModel mode did not restore the selection and limit");
            Check(!ceiling.IsEnabled, "All three peak consumers off must disable ceiling");
            vm.NormalizeLoudness = true;
            Check(ceiling.IsEnabled, "Normalization alone must enable shared ceiling");
            ceiling.Value = -6;
            Check(vm.TruePeakCeilingDb == -6, "Ceiling input did not reach the production ViewModel");
            vm.NormalizeLoudness = false;
            var compressor = (ToggleSwitch)view.FindName("Compressor");
            compressor.IsOn = true;
            Check(ceiling.IsEnabled, "Compressor alone must enable the shared ceiling");
            ceiling.Value = -9;
            Check(vm.TruePeakCeilingDb == -9, "Compressor ceiling did not use the shared input");
            compressor.IsOn = false;
            Check(!ceiling.IsEnabled && ceiling.Value == -9, "Disabling compressor lost the shared preference");
            vm.TruePeakLimiterEnabled = true;
            Check(ceiling.IsEnabled && ceiling.Value == -9, "Limiter alone lost the shared value");
            vm.PublishPcmState(true, canSeek: false);
            Check(!((ToggleSwitch)view.FindName("Limiter")).IsEnabled && ceiling.IsEnabled,
                "Nonseekable stream must retain hot ceiling editing without allowing topology changes");
            amount.Value = 30;
            Check(vm.CrossfeedAmount == 30 && preset.SelectedIndex == -1 && preset.PlaceholderText == "Custom",
                "Custom crossfeed did not display a meaningful preset state");
            Check(cutoff.IsEnabled, "Nonzero crossfeed must enable cutoff");
            preset.SelectedIndex = 0;
            Check(amount.Value == 0 && !cutoff.IsEnabled, "Off preset did not disable cutoff");
            vm.PublishPcmState(true, channels: 6);
            Check(!preset.IsEnabled && !amount.IsEnabled && !cutoff.IsEnabled, "Multichannel crossfeed controls remained editable");
            vm.PublishPcmState(false);
            Check(!target.IsEnabled && !ceiling.IsEnabled && ceiling.Value == -9, "DSP bypass lost or exposed dependent settings");
        }
        finally { host.Children.Remove(view); }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
