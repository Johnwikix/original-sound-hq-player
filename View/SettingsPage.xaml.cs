using CommunityToolkit.WinUI.Controls;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.ViewModel;

namespace WinUIMusicPlayer.View
{
    /// <summary>设置页按需创建分区，返回时恢复上次选中的分区。</summary>
    public sealed partial class SettingsPage : Page
    {
        private readonly ConditionalWeakTable<FrameworkElement, SectionViewState> _sections = new();
        private int _visit;
        private bool _restoreSectionOnLoad;
        private bool _activeVisit;
        private string? _shownSection;

        public SettingsViewModel ViewModel { get; }

        public SettingsPage()
        {
            InitializeComponent();
            UiLayoutDiagnostics.Track(this);
            SectionSelector.SelectionChanged += OnSectionSelectionChanged;
            ViewModel = App.Services.GetRequiredService<SettingsViewModel>();
            SectionSelector.SelectedItem = GetRememberedSection();
            DataContext = this;
            NavigationCacheMode = NavigationCacheMode.Enabled;
        }

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            _visit++;
            _activeVisit = true;
            _restoreSectionOnLoad = true;
            _ = ViewModel.AppViewModel.RefreshOutputDevicesAsync();
        }

        protected override void OnNavigatingFrom(NavigatingCancelEventArgs e)
        {
            base.OnNavigatingFrom(e);
            if (SectionSelector.SelectedItem?.Tag is string tag)
                ViewModel.LastSectionTag = tag;
        }

        protected override void OnNavigatedFrom(NavigationEventArgs e)
        {
            _activeVisit = false;
            base.OnNavigatedFrom(e);
        }

        private SelectorBarItem GetRememberedSection()
        {
            foreach (var item in SectionSelector.Items)
                if (item.Tag is string tag && tag == ViewModel.LastSectionTag)
                    return item;

            return GeneralSection;
        }

        private void OnSectionSelectorLoaded(object sender, RoutedEventArgs e)
        {
            if (!_restoreSectionOnLoad) return;

            _restoreSectionOnLoad = false;
            int visit = _visit;
            var remembered = GetRememberedSection();
            var beforeRestore = SectionSelector.SelectedItem;
            // The SelectorBar template can still reset highlights during Loaded, including after Frame cache eviction.
            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
            {
                if (!_activeVisit || visit != _visit || !SectionSelector.IsLoaded) return;
                var selected = SectionSelector.SelectedItem;
                if (selected is not null && selected != beforeRestore && selected != remembered) return;
                if (selected != remembered) SectionSelector.SelectedItem = remembered;
                if (!remembered.IsSelected) remembered.IsSelected = true;
                remembered.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
            });
        }

        private void OnSectionSelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
        {
            if (IsLoaded) UiLayoutDiagnostics.RecordTab(this, "SelectionChanged", _shownSection, sender.SelectedItem?.Tag as string);
        }

        private void OnSectionLoaded(object sender, RoutedEventArgs e)
        {
            var section = (FrameworkElement)sender;
            string? previous = _shownSection;
            _shownSection = SectionSelector.SelectedItem?.Tag as string;
            UiLayoutDiagnostics.RecordTab(this, "SectionLoaded", previous, _shownSection);
            if (!_sections.TryGetValue(section, out var state))
            {
                state = new SectionViewState(_visit);
                state.CaptureDefaults(section);
                _sections.Add(section, state);
            }
            else if (state.Visit != _visit)
            {
                state.Visit = _visit;
                state.RestoreDefaults();
            }
        }

        private sealed class SectionViewState(int visit)
        {
            internal int Visit = visit;
            private WeakReference<ScrollViewer>? _scroll;
            private readonly List<(WeakReference<SettingsExpander> Expander, bool Expanded)> _expanders = [];

            // Each lazily created section is inspected once. Reentry restores only its own view state.
            internal void CaptureDefaults(DependencyObject element)
            {
                if (_scroll is null && element is ScrollViewer scroll)
                    _scroll = new(scroll);
                if (element is SettingsExpander expander)
                    _expanders.Add((new(expander), expander.IsExpanded));

                int count = VisualTreeHelper.GetChildrenCount(element);
                for (int i = 0; i < count; i++)
                    CaptureDefaults(VisualTreeHelper.GetChild(element, i));
            }

            internal void RestoreDefaults()
            {
                foreach (var (reference, expanded) in _expanders)
                    if (reference.TryGetTarget(out var expander) && expander.IsExpanded != expanded)
                        expander.IsExpanded = expanded;

                if (_scroll?.TryGetTarget(out var scroll) == true &&
                    (scroll.HorizontalOffset != 0 || scroll.VerticalOffset != 0))
                    scroll.ChangeView(0, 0, null, disableAnimation: true);
            }
        }
    }
}