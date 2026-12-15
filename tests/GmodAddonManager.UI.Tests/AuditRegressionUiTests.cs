using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using GmodAddonManager.Core.Models;
using GmodAddonManager.Core.Services;
using GmodAddonManager.UI.Models;
using GmodAddonManager.UI.Services;
using GmodAddonManager.UI.ViewModels;
using GmodAddonManager.UI.Views;

namespace GmodAddonManager.UI.Tests;

public sealed class AuditRegressionUiTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), $"gam-audit-ui-{Guid.NewGuid():N}");

    [AvaloniaFact]
    public Task AddonDragClearRemovesOpeningStyleClassWhenCancelledWithoutNavigation() =>
        WithWindowAsync(async (window, _, _) =>
        {
            window.Width = 640;
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(
                window.UpdateLayout,
                Avalonia.Threading.DispatcherPriority.Render);

            var splitView = Assert.IsType<SplitView>(window.FindControl<SplitView>("AssetSplitView"));
            Assert.False(splitView.IsPaneOpen);
            Assert.DoesNotContain("addonDragOpening", splitView.Classes);

            Assert.True(window.BeginAddonDrag(["100"], new Point(320, 240)));
            Assert.True(splitView.IsPaneOpen);
            Assert.Contains("addonDragOpening", splitView.Classes);

            window.ClearAddonDrag();
            Assert.DoesNotContain("addonDragOpening", splitView.Classes);
        });

    [AvaloniaFact]
    public Task SearchBoxKeepsFocusOnInternalClickAndSupportsCtrlFAndEscape() =>
        WithWindowAsync(async (window, _, _) =>
        {
            window.Width = 1200;
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(
                window.UpdateLayout,
                Avalonia.Threading.DispatcherPriority.Render);

            var search = Assert.IsType<TextBox>(window.FindControl<TextBox>("SearchTextBox"));
            var dock = Assert.IsType<DockPanel>(window.FindControl<DockPanel>("MainDockPanel"));
            dock.Focus();
            Assert.False(search.IsFocused);

            window.KeyPressQwerty(PhysicalKey.F, RawInputModifiers.Control);
            Assert.True(search.IsFocused);

            search.Text = "Alpha";
            var center = search.TranslatePoint(new Point(search.Bounds.Width / 2, search.Bounds.Height / 2), window)!.Value;
            window.MouseDown(center, MouseButton.Left, RawInputModifiers.LeftMouseButton);
            window.MouseUp(center, MouseButton.Left, RawInputModifiers.None);
            Assert.True(search.IsFocused);

            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Assert.Equal(string.Empty, search.Text);

            var outside = new Point(window.ClientSize.Width / 2, window.ClientSize.Height - 10);
            window.MouseDown(outside, MouseButton.Left, RawInputModifiers.LeftMouseButton);
            window.MouseUp(outside, MouseButton.Left, RawInputModifiers.None);
            Assert.False(search.IsFocused);
        });

    [AvaloniaFact]
    public Task GlobalShortcutsDoNotStealFocusOrFireWhenAnotherTextBoxIsFocused() =>
        WithWindowAsync(async (window, main, manager) =>
        {
            window.Width = 1200;
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(
                window.UpdateLayout,
                Avalonia.Threading.DispatcherPriority.Render);

            await manager.CreateAssetAsync("KeepMe");
            Assert.True(manager.GetUndoManager().CanUndo);

            var search = Assert.IsType<TextBox>(window.FindControl<TextBox>("SearchTextBox"));
            var dock = Assert.IsType<DockPanel>(window.FindControl<DockPanel>("MainDockPanel"));
            var otherInput = new TextBox { Name = "SecondaryInput", Text = "keep text" };
            dock.Children.Add(otherInput);
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(
                window.UpdateLayout,
                Avalonia.Threading.DispatcherPriority.Render);

            otherInput.Focus();
            Assert.True(otherInput.IsFocused);
            Assert.False(search.IsFocused);

            var undoCountBefore = manager.GetUndoManager().GetHistory(10).Count;
            window.KeyPressQwerty(PhysicalKey.F, RawInputModifiers.Control);
            window.KeyPressQwerty(PhysicalKey.F5, RawInputModifiers.None);
            window.KeyPressQwerty(PhysicalKey.R, RawInputModifiers.Control);
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            await Task.Delay(50);

            Assert.True(otherInput.IsFocused);
            Assert.False(search.IsFocused);
            Assert.Equal("keep text", otherInput.Text);

            // Ctrl+Z belongs to the focused TextBox, not MainWindow's global Undo command.
            window.KeyPressQwerty(PhysicalKey.Z, RawInputModifiers.Control);
            await Task.Delay(50);

            Assert.True(otherInput.IsFocused);
            Assert.False(search.IsFocused);
            Assert.Equal(undoCountBefore, manager.GetUndoManager().GetHistory(10).Count);
            Assert.Contains(manager.GetConfiguration().Assets, a => a.Name == "KeepMe");
            _ = main;
        });

    [AvaloniaFact]
    public async Task DashboardUpdatesLiveThroughMainWindowViewModelOnStateChangeAndUndo()
    {
        var previousLanguage = LocalizationManager.Instance.CurrentLanguage;
        var previousList = ViewModelLocator.AssetListViewModel;
        var previousGrid = ViewModelLocator.AddonGridViewModel;
        LocalizationManager.Instance.ChangeLanguage("en-US");
        try
        {
            using var manager = CreateManager(out var gmodPath, "100", "200");
            await manager.InitializeAsync();
            var running = false;
            manager.GmodRunningProvider = () => running;
            var pending = new PendingChangeManager(manager, manager.GetManagerPath());
            using var watcher = new GmodProcessWatcher();
            using var main = new MainWindowViewModel(manager, watcher, pending,
                undoDialogs: new ConfirmingDialogService(),
                initialSettings: new AppSettings { CollapseGmodDisabledAddons = true });
            await main.InitializeAsync();

            // Instantiate Dashboard once BEFORE any state mutations, then never call dashboard.Refresh() directly.
            var dashboard = Assert.IsType<DashboardViewModel>(main.AddonGridViewModel.DashboardViewModel);
            Assert.Equal(2, dashboard.TotalAddons);
            Assert.Equal(2, dashboard.EnabledAddons);
            Assert.Equal(0, dashboard.DisabledAddons);
            Assert.False(dashboard.HasRecentActivity);

            var store = new GmodAddonStateStore(gmodPath);
            store.WriteDisabledIds(["100"]);
            running = true;
            await manager.ApplyAssetStatesAsync(new Dictionary<string, AddonState>
            {
                [SystemAssetDefinitions.SubscribeId] = AddonState.Disabled
            });

            // Trigger the real MainWindowViewModel runtime refresh & undo-sync path.
            await main.RefreshActualStateFromRuntimeAsync();
            await WaitForAsync(() => dashboard.HasRecentActivity && dashboard.DisabledAddons == 2);

            Assert.Equal(0, dashboard.EnabledAddons);
            Assert.Equal(2, dashboard.DisabledAddons);
            Assert.Equal(L.Format("Dashboard.ActualStateCounts", 1, 1), dashboard.ActualStateSummary);
            Assert.True(dashboard.HasPendingChanges);
            Assert.Equal(L.Format("Status.PendingChanges", 1), dashboard.PendingChangesText);
            Assert.DoesNotContain("1 items", dashboard.PendingChangesText, StringComparison.OrdinalIgnoreCase);
            Assert.True(dashboard.HasRecentActivity);

            // Repeated unchanged runtime refreshes must not clear/rebuild RecentActivities.
            var activityMutations = 0;
            dashboard.RecentActivities.CollectionChanged += (_, _) => activityMutations++;
            await main.RefreshActualStateFromRuntimeAsync();
            Assert.Equal(0, activityMutations);

            // Language change must invalidate the activity description cache even when history is unchanged.
            await manager.CreateAssetAsync("LangCheck");
            await main.RefreshActualStateFromRuntimeAsync();
            Assert.Equal(L.Format("Dashboard.Activity.CreatedAsset", "LangCheck"), dashboard.RecentActivities[0].Description);
            LocalizationManager.Instance.ChangeLanguage("ja-JP");
            await main.RefreshActualStateFromRuntimeAsync();
            Assert.Equal(L.Format("Dashboard.Activity.CreatedAsset", "LangCheck"), dashboard.RecentActivities[0].Description);
            Assert.Contains("アセットを作成", dashboard.RecentActivities[0].Description);
            LocalizationManager.Instance.ChangeLanguage("en-US");
            await main.UndoLastActionAsync(); // Undo CreateAssetAsync("LangCheck")

            // Real Undo via MainWindowViewModel updates Dashboard live without manual dashboard.Refresh().
            await main.UndoLastActionAsync();
            await WaitForAsync(() => dashboard.EnabledAddons == 2 && !dashboard.HasRecentActivity);
            Assert.Equal(2, dashboard.EnabledAddons);
            Assert.Equal(0, dashboard.DisabledAddons);
            Assert.False(dashboard.HasRecentActivity);
        }
        finally
        {
            ViewModelLocator.AssetListViewModel = previousList;
            ViewModelLocator.AddonGridViewModel = previousGrid;
            LocalizationManager.Instance.ChangeLanguage(previousLanguage);
        }
    }

    [Fact]
    public async Task DashboardDistinguishesPlannedAndObservedCountsAndRefreshesLive()
    {
        var previousLanguage = LocalizationManager.Instance.CurrentLanguage;
        LocalizationManager.Instance.ChangeLanguage("en-US");
        try
        {
            using var manager = CreateManager(out var gmodPath, "100", "200");
            await manager.InitializeAsync();
            var running = false;
            manager.GmodRunningProvider = () => running;
            var pending = new PendingChangeManager(manager, manager.GetManagerPath());

            var store = new GmodAddonStateStore(gmodPath);
            store.WriteDisabledIds(["100", "200"]);
            var subscribe = manager.GetConfiguration().Assets.Single(a => a.Id == SystemAssetDefinitions.SubscribeId);
            subscribe.SetWholeState(AddonState.Disabled);
            await manager.SaveConfigurationImmediatelyAsync();

            var dashboard = new DashboardViewModel(manager);
            Assert.Equal(2, dashboard.TotalAddons);
            Assert.Equal(0, dashboard.EnabledAddons);
            Assert.Equal(2, dashboard.DisabledAddons);
            Assert.Equal(L.Format("Dashboard.ActualStateCounts", 0, 2), dashboard.ActualStateSummary);
            Assert.False(dashboard.HasPendingChanges);

            // While GMod is running, enabling Subscribe raises desired ON and queues pending,
            // while observed GMod actual state remains 0 enabled / 2 disabled.
            running = true;
            await manager.ApplyAssetStatesAsync(new Dictionary<string, AddonState>
            {
                [SystemAssetDefinitions.SubscribeId] = AddonState.Enabled
            });
            dashboard.Refresh();

            Assert.Equal(2, dashboard.EnabledAddons);
            Assert.Equal(0, dashboard.DisabledAddons);
            Assert.Equal(L.Format("Dashboard.ActualStateCounts", 0, 2), dashboard.ActualStateSummary);
            Assert.True(dashboard.HasPendingChanges);
            Assert.True(dashboard.HasRecentActivity);

            // Corrupt mount file must be reported as Unknown, never as OFF.
            File.WriteAllText(store.NoMountFilePath, "malformed");
            dashboard.UpdateStatistics();
            Assert.Equal(L.Get("Common.Unknown"), dashboard.ActualStateSummary);
        }
        finally
        {
            LocalizationManager.Instance.ChangeLanguage(previousLanguage);
        }
    }

    [Fact]
    public async Task DashboardSizeReportsUnknownPartialTrueZeroAndCompleteMetadataAccurately()
    {
        var previousLanguage = LocalizationManager.Instance.CurrentLanguage;
        LocalizationManager.Instance.ChangeLanguage("en-US");
        try
        {
            using var manager = CreateManager(out _, "100", "200");
            await manager.InitializeAsync();
            var metadata = manager.GetConfiguration().AddonMetadata;
            var dashboard = new DashboardViewModel(manager);

            // All unknown metadata (missing from metadata dictionary).
            metadata.Clear();
            dashboard.UpdateStatistics();
            Assert.Equal(L.Get("Common.Unknown"), dashboard.TotalSize);

            // Partial metadata: one known 2048 B, one missing.
            metadata["100"] = new WorkshopAddon { Id = "100", Size = 2048, IsAvailable = true, FolderPath = @"C:\dummy\100" };
            dashboard.UpdateStatistics();
            Assert.Equal(L.Format("Dashboard.PartialTotalSize", "2 KB", 1, 2), dashboard.TotalSize);

            // Complete metadata with one true zero-byte scanned addon and one 2048 B addon.
            metadata["200"] = new WorkshopAddon { Id = "200", Size = 0, IsAvailable = true, IsDownloadPending = false, FolderPath = @"C:\dummy\200" };
            dashboard.UpdateStatistics();
            Assert.Equal("2 KB", dashboard.TotalSize);

            // All true zero-byte scanned addons -> "0 B".
            metadata["100"].Size = 0;
            dashboard.UpdateStatistics();
            Assert.Equal("0 B", dashboard.TotalSize);

            // Pending download with Size == 0 is unknown, not 0 B.
            metadata["100"].IsDownloadPending = true;
            metadata["200"].IsAvailable = false;
            dashboard.UpdateStatistics();
            Assert.Equal(L.Get("Common.Unknown"), dashboard.TotalSize);
        }
        finally
        {
            LocalizationManager.Instance.ChangeLanguage(previousLanguage);
        }
    }

    [AvaloniaTheory]
    [InlineData("en-US")]
    [InlineData("ja-JP")]
    public Task StatusBarStatisticsMatchDashboardSizeSummaryAndDoNotClipAtWideViewport(string language) =>
        WithWindowAsync(async (window, main, manager) =>
        {
            var previousLanguage = LocalizationManager.Instance.CurrentLanguage;
            LocalizationManager.Instance.ChangeLanguage(language);
            try
            {
                await main.InitializeAsync();
                var metadata = manager.GetConfiguration().AddonMetadata;
                metadata.Clear();
                metadata["100"] = new WorkshopAddon
                {
                    Id = "100",
                    Size = 64L * 1024 * 1024,
                    IsAvailable = true,
                    FolderPath = @"C:\dummy\100"
                };

                await main.RefreshActualStateFromRuntimeAsync();
                var dashboard = Assert.IsType<DashboardViewModel>(main.AddonGridViewModel.DashboardViewModel);
                var expectedPartial = L.Format("Dashboard.PartialTotalSize", "64 MB", 1, 2);
                Assert.Contains(expectedPartial, main.AddonStatistics);
                Assert.Equal(expectedPartial, dashboard.TotalSize);

                window.Width = 1400;
                window.Height = 800;
                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(
                    window.UpdateLayout,
                    Avalonia.Threading.DispatcherPriority.Render);
                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(
                    window.UpdateLayout,
                    Avalonia.Threading.DispatcherPriority.Render);

                var statusDot = Assert.IsType<Border>(window.FindControl<Border>("GmodStatusIndicator"));
                var dotBrush = Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(statusDot.Background);
                Assert.Equal(Avalonia.Media.Color.Parse("#4CAF50"), dotBrush.Color);

                var statsText = Assert.IsType<TextBlock>(window.FindControl<TextBlock>("AddonStatisticsText"));
                Assert.Equal(0, Grid.GetRow(statsText));
                Assert.True(statsText.MaxWidth >= 800, $"Expected wide MaxWidth >= 800, got {statsText.MaxWidth}");
                Assert.False(statsText.TextLayout.TextLines.Any(line => line.HasCollapsed),
                    $"Status bar statistics clipped at 1400px ({language}, bounds={statsText.Bounds.Width:0.##}, max={statsText.MaxWidth:0.##}, layout={statsText.TextLayout.Width:0.##}): {statsText.Text}");

                window.Width = 640;
                window.Height = 480;
                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(
                    window.UpdateLayout,
                    Avalonia.Threading.DispatcherPriority.Render);
                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(
                    window.UpdateLayout,
                    Avalonia.Threading.DispatcherPriority.Render);

                Assert.Equal(1, Grid.GetRow(statsText));
                Assert.True(double.IsPositiveInfinity(statsText.MaxWidth));
                Assert.True(statsText.Margin.Top > 0 && statsText.Margin.Bottom > 0);
                Assert.False(statsText.TextLayout.TextLines.Any(line => line.HasCollapsed),
                    $"Status bar statistics clipped at 640px ({language}, bounds={statsText.Bounds.Width:0.##}, max={statsText.MaxWidth:0.##}, layout={statsText.TextLayout.Width:0.##}): {statsText.Text}");
            }
            finally
            {
                LocalizationManager.Instance.ChangeLanguage(previousLanguage);
            }
        });

    private AddonManager CreateManager(out string gmodPath, params string[] subscribedIds)
    {
        var workshop = Directory.CreateDirectory(Path.Combine(root, "steamapps", "workshop", "content", "4000"));
        gmodPath = Path.Combine(root, "steamapps", "common", "GarrysMod");
        Directory.CreateDirectory(Path.Combine(gmodPath, "garrysmod", "cfg"));
        var manifest = Path.Combine(root, "steamapps", "workshop", "appworkshop_4000.acf");
        var details = string.Join(Environment.NewLine, subscribedIds.Select(id =>
            $"    \"{id}\"\n    {{\n      \"subscribedby\" \"76561198000000000\"\n    }}"));
        var installed = string.Join(Environment.NewLine, subscribedIds.Select(id =>
            $"    \"{id}\"\n    {{\n      \"size\" \"1\"\n    }}"));
        File.WriteAllText(manifest,
            $"\"AppWorkshop\"\n{{\n  \"WorkshopItemDetails\"\n  {{\n{details}\n  }}\n  \"WorkshopItemsInstalled\"\n  {{\n{installed}\n  }}\n}}\n");
        return new AddonManager(new AddonManagerOptions
        {
            CustomWorkshopPath = workshop.FullName,
            CustomGmodInstallPath = gmodPath,
            CustomAppDataPath = Path.Combine(root, "profile"),
            CustomWorkshopCacheFilePaths = [manifest],
            DisableCacheScan = true,
            DisableMode = DisableMode.Soft
        });
    }

    private async Task WithWindowAsync(Func<MainWindow, MainWindowViewModel, AddonManager, Task> check)
    {
        using var manager = CreateManager(out _, "100", "200");
        await manager.InitializeAsync();
        using var watcher = new GmodProcessWatcher();
        var pending = new PendingChangeManager(manager, manager.GetManagerPath());
        var previousList = ViewModelLocator.AssetListViewModel;
        var previousGrid = ViewModelLocator.AddonGridViewModel;
        using var main = new MainWindowViewModel(manager, watcher, pending,
            initialSettings: new AppSettings { CollapseGmodDisabledAddons = true });
        using var window = new MainWindow { WindowState = WindowState.Normal, Width = 680, Height = 800 };
        window.Show();
        await WaitForAsync(() => window.IsLoaded);
        window.DataContext = main;
        try
        {
            await Task.Delay(250);
            await check(window, main, manager);
        }
        finally
        {
            window.Close();
            ViewModelLocator.AssetListViewModel = previousList;
            ViewModelLocator.AddonGridViewModel = previousGrid;
        }
    }

    private static async Task WaitForAsync(Func<bool> ready)
    {
        var timer = Stopwatch.StartNew();
        while (!ready() && timer.Elapsed < TimeSpan.FromSeconds(5))
        {
            await Task.Delay(20);
        }
        Assert.True(ready());
    }

    public void Dispose()
    {
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class ConfirmingDialogService : IDialogService
    {
        public Task ShowErrorAsync(string title, string message) => Task.CompletedTask;
        public Task ShowInfoAsync(string title, string message) => Task.CompletedTask;
        public Task ShowWarningAsync(string title, string message) => Task.CompletedTask;
        public Task ShowMessageAsync(string title, string message) => Task.CompletedTask;
        public Task<bool> ShowConfirmAsync(string title, string message) => Task.FromResult(true);
    }
}
