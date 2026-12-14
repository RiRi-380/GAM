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
}
