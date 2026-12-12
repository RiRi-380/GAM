using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using GmodAddonManager.Core.Models;
using GmodAddonManager.Core.Services;
using GmodAddonManager.UI.Models;
using GmodAddonManager.UI.Services;
using GmodAddonManager.UI.ViewModels;
using GmodAddonManager.UI.Views;
using Newtonsoft.Json;

namespace GmodAddonManager.UI.Tests;

public sealed class AddonOrganizationTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), $"gam-organization-{Guid.NewGuid():N}");

    [AvaloniaTheory]
    [InlineData("ja-JP", 640)]
    [InlineData("ja-JP", 1468)]
    [InlineData("en-US", 640)]
    [InlineData("en-US", 1468)]
    public Task AddonGridLabelsFitAfterLayout(string language, int width) =>
        WithWindowAsync(async (window, main, _) =>
        {
            window.Width = width;
            foreach (var selected in new[] { false, true })
            {
                main.AddonGridViewModel.IsSelectionMode = selected;
                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(window.UpdateLayout,
                    Avalonia.Threading.DispatcherPriority.Render);
                var grid = window.GetVisualDescendants().OfType<AddonGridView>().Single();
                foreach (var key in new[] { "AddonGrid.Header", "AddonGrid.SelectionMode" })
                {
                    var label = Assert.Single(grid.GetVisualDescendants().OfType<TextBlock>(),
                        text => text.IsEffectivelyVisible && text.Text == L.Get(key));
                    Assert.True(label.Bounds.Width >= label.TextLayout.Width,
                        $"{key} requires {label.TextLayout.Width} but was arranged at {label.Bounds.Width}.");
                }
            }
        }, language: language);

    [AvaloniaTheory]
    [InlineData("ja-JP", 640)]
    [InlineData("en-US", 640)]
    [InlineData("en-US", 1280)]
    public Task ToolsMenuExposesSavedSetupsAndTroubleshootingWithoutOverlappingSearch(string language, int width) =>
        WithWindowAsync(async (window, main, _) =>
        {
            window.Width = width;
            window.UpdateLayout();
            var button = window.FindControl<Button>("ToolsMenuButton")!;
            var search = window.FindControl<TextBox>("SearchTextBox")!;
            var allOff = window.GetVisualDescendants().OfType<Button>().Single(b => b.Command == main.AllOffCommand);
            Assert.Equal(L.Get("MainWindow.AllOff"), allOff.Content);
            var searchX = search.TranslatePoint(default, window)!.Value.X;
            Assert.True(allOff.TranslatePoint(default, window)!.Value.X + allOff.Bounds.Width < searchX);
            Assert.True(searchX + search.Bounds.Width <= window.ClientSize.Width);
            Assert.True(search.Bounds.Width >= 120);
            await ClickAsync(window, button);
            var menu = Assert.IsType<MenuFlyout>(button.Flyout);
            await WaitForAsync(() => menu.IsOpen);
            var items = menu.Items.OfType<MenuItem>().ToArray();
            Assert.Equal(2, items.Length);
            Assert.Same(main.OpenEnvironmentCommand, items[0].Command);
            Assert.Same(main.OpenTrialsCommand, items[1].Command);
            Assert.All(items, item => Assert.True(item.IsEffectivelyEnabled));
            Assert.Equal(L.Get("Environment.Title"), Avalonia.Automation.AutomationProperties.GetName(items[0]));
            Assert.Equal(L.Get("Trials.Title"), Avalonia.Automation.AutomationProperties.GetName(items[1]));
            menu.Hide();
        }, language: language);

    [AvaloniaFact]
    public Task ClearResetsTheActualSearchBoxAndDoesNotReplayPendingInput() =>
        WithWindowAsync(async (window, main, _) =>
        {
            var grid = main.AddonGridViewModel;
            var search = Assert.IsType<TextBox>(window.FindControl<TextBox>("SearchTextBox"));
            search.Text = "Alpha";
            await WaitForAsync(() => grid.FilteredAddons.Count == 1);
            var clear = window.GetVisualDescendants().OfType<Button>()
                .Single(button => button.Command == grid.ClearFiltersCommand);
            await ClickAsync(window, clear);
            Assert.Equal(string.Empty, search.Text);
            Assert.Equal(2, grid.FilteredAddons.Count);
            Assert.False(grid.HasActiveFilters);

            search.Text = "Alpha";
            await WaitForAsync(() => grid.FilteredAddons.Count == 1);
            search.Text = "Bravo";
            await ClickAsync(window, clear);
            await Task.Delay(400);
            Assert.Equal(string.Empty, search.Text);
            Assert.Equal(string.Empty, grid.FilterText);
            Assert.Equal(2, grid.FilteredAddons.Count);
            Assert.False(grid.HasActiveFilters);
        });

    [AvaloniaFact]
    public Task FavoriteTogglesOnceByMouseAndKeyboardAndPersistsEvenForACopiedRow() =>
        WithWindowAsync(async (window, main, manager) =>
        {
            var grid = main.AddonGridViewModel;
            var addon = grid.AllAddons[0];
            var star = await OpenFavoriteAsync(window, grid, addon);
            var executions = 0;
            using var spy = addon.ToggleFavoriteCommand.Subscribe(_ => executions++);
            Assert.False(star.IsChecked);
            await ClickAsync(window, star);
            await WaitForAsync(() => executions == 1);
            Assert.True(star.IsChecked);
            var icon = star.GetVisualDescendants().OfType<PathIcon>().Single();
            Assert.Equal(Colors.Gold, Assert.IsAssignableFrom<ISolidColorBrush>(icon.Foreground).Color);
            Assert.True(addon.IsFavorite);
            Assert.True(manager.GetConfiguration().AddonMetadata[addon.AddonId].IsFavorite);
            Assert.True(ReadFavorite(manager, addon.AddonId));

            await WaitForAsync(() => star.IsEffectivelyEnabled);
            star.Focus(NavigationMethod.Tab);
            Assert.True(star.IsFocused);
            window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.Space, RawInputModifiers.None);
            await WaitForAsync(() => executions == 2);
            Assert.False(star.IsChecked);
            Assert.NotEqual(Colors.Gold, Assert.IsAssignableFrom<ISolidColorBrush>(icon.Foreground).Color);
            Assert.False(addon.IsFavorite);
            Assert.False(ReadFavorite(manager, addon.AddonId));
        });

    [AvaloniaFact]
    public Task FavoriteShowsInitialAndRefreshedMetadata() =>
        WithWindowAsync(async (window, main, manager) =>
        {
            var grid = main.AddonGridViewModel;
            var addon = grid.AllAddons[1];
            Assert.True(addon.IsFavorite);
            var star = await OpenFavoriteAsync(window, grid, addon);
            Assert.True(star.IsChecked);
            var metadata = manager.GetConfiguration().AddonMetadata[addon.AddonId];
            metadata.IsFavorite = false;
            addon.UpdateFromWorkshopAddon(metadata);
            Assert.False(star.IsChecked);
        });

    private static async Task<ToggleButton> OpenFavoriteAsync(
        Window window, AddonGridViewModel grid, AddonItemViewModel addon)
    {
        grid.SelectedAddon = addon;
        // Let the panel finish its 300 ms slide before issuing physical mouse input.
        await Task.Delay(400);
        return window.GetVisualDescendants().OfType<ToggleButton>()
            .Single(button => button.Command == addon.ToggleFavoriteCommand);
    }

    private static bool ReadFavorite(AddonManager manager, string id)
    {
        var data = File.ReadAllText(Path.Combine(manager.GetManagerPath(), "config.json"));
        return JsonConvert.DeserializeObject<Configuration>(data)!.AddonMetadata[id].IsFavorite;
    }

    [AvaloniaFact]
    public async Task FavoriteSurvivesReopeningTheProfileAndRebuildingRetainedRows()
    {
        await WithWindowAsync(async (window, main, manager) =>
        {
            var grid = main.AddonGridViewModel;
            var addon = grid.AllAddons[0];
            var star = await OpenFavoriteAsync(window, grid, addon);
            var saved = false;
            using var spy = addon.ToggleFavoriteCommand.Subscribe(_ => saved = true);
            await ClickAsync(window, star);
            await WaitForAsync(() => saved);
        });

        using var reopened = CreateManager();
        await reopened.InitializeAsync();
        Assert.True(reopened.GetConfiguration().AddonMetadata["test-addon-a"].IsFavorite);
        // Profile migration strips nonnumeric asset members. Recreate just the
        // synthetic membership after reload, keeping the saved metadata intact.
        reopened.GetConfiguration().Assets.Add(new Asset("Retained")
        {
            Addons = ["test-addon-a"], RetainMissingReferences = true
        });
        using var watcher = new GmodProcessWatcher();
        var pending = new PendingChangeManager(reopened, reopened.GetManagerPath());
        using var rebuilt = new AddonGridViewModel(reopened, pending, watcher, Path.Combine(root, "sort.json"));
        await rebuilt.LoadAddonsAsync();
        var restored = Assert.Single(rebuilt.AllAddons);
        Assert.Equal("test-addon-a", restored.AddonId);
        Assert.False(restored.HasWorkshopId);
        Assert.True(restored.IsMissing);
        Assert.True(restored.IsFavorite);
    }

    [AvaloniaTheory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    public async Task FailedSaveRestoresTheStarAndThePersistedModelAndReportsOnce(int index, bool original)
    {
        var errors = new RecordingErrorHandler();
        await WithWindowAsync(async (window, main, manager) =>
        {
            var grid = main.AddonGridViewModel;
            var addon = grid.AllAddons[index];
            var star = await OpenFavoriteAsync(window, grid, addon);
            var executions = 0;
            using var spy = addon.ToggleFavoriteCommand.Subscribe(_ => executions++);
            await manager.SaveConfigurationImmediatelyAsync();
            Assert.Equal(original, ReadFavorite(manager, addon.AddonId));
            var path = Path.Combine(manager.GetManagerPath(), "config.json");
            File.Move(path, path + ".original");
            Directory.CreateDirectory(path);
            try
            {
                await ClickAsync(window, star);
                await WaitForAsync(() => executions > 0 && star.IsEffectivelyEnabled);
                Assert.Equal(1, executions);
                Assert.Equal(original, star.IsChecked);
                Assert.Equal(original, addon.IsFavorite);
                Assert.Equal(original, addon.SortSource.IsFavorite);
                Assert.Equal(original, manager.GetConfiguration().AddonMetadata[addon.AddonId].IsFavorite);
                Assert.Equal("Failed to save configuration", Assert.Single(errors.Contexts));
            }
            finally
            {
                Directory.Delete(path);
                File.Move(path + ".original", path);
            }
        }, errorHandler: errors);
    }

    [AvaloniaFact]
    public async Task MissingMetadataReportsOnceBeforeSaveAndRestoresTheStar()
    {
        var errors = new RecordingErrorHandler();
        await WithWindowAsync(async (window, main, manager) =>
        {
            var grid = main.AddonGridViewModel;
            var addon = grid.AllAddons[0];
            var star = await OpenFavoriteAsync(window, grid, addon);
            Assert.True(manager.GetConfiguration().AddonMetadata.Remove(addon.AddonId));
            var completed = false;
            using var spy = addon.ToggleFavoriteCommand.Subscribe(_ => completed = true);
            await ClickAsync(window, star);
            await WaitForAsync(() => completed);
            Assert.False(star.IsChecked);
            Assert.False(addon.IsFavorite);
            Assert.False(addon.SortSource.IsFavorite);
            Assert.Equal("AddonItemViewModel.ToggleFavoriteAsync", Assert.Single(errors.Contexts));
        }, errorHandler: errors);
    }

    private sealed class RecordingErrorHandler() : UIErrorHandler(new DialogService())
    {
        public List<string> Contexts { get; } = [];
        public override void HandleError(Exception ex, string context, ErrorSeverity severity = ErrorSeverity.Error) =>
            Contexts.Add(context);
        public override void HandleInfo(string message, string context) { }
        public override void HandleWarning(string message, string context) { }
    }

    [AvaloniaFact]
    public Task ActivationAndMembershipRefreshKeepSubscribeCountsFiltersAndOpenDetailsTogether() =>
        WithWindowAsync(async (window, main, manager) =>
        {
            LocalizationManager.Instance.ChangeLanguage("en-US");
            var grid = main.AddonGridViewModel;
            var subscribe = main.AssetListViewModel.GetAssetById(SystemAssetDefinitions.SubscribeId)!;
            Assert.Same(subscribe, grid.CurrentAsset);
            Assert.True(grid.ShowOnlyAssetAddons);
            var inventory = grid.AllAddons;
            var alpha = inventory[0];
            var bravo = inventory[1];
            var retained = new AddonItemViewModel(
                new WorkshopAddon { Id = "test-retained", IsAvailable = false }, manager);
            Assert.False(retained.HasWorkshopId);
            var launches = 0;
            using var spy = retained.OpenWorkshopCommand.Subscribe(_ => launches++);
            inventory.Add(retained);
            grid.SelectedAddon = alpha;

            bool HasSubscribeLink() => window.GetVisualDescendants().OfType<Button>().Any(button =>
                button.DataContext is AddonAssetMembership row && row.AssetId == subscribe.Id);

            PresentSubscriptions(grid, manager, alpha.AddonId, bravo.AddonId, retained.AddonId, "test-no-payload");
            Assert.Equal(2, grid.FilteredAddonsCount);
            Assert.DoesNotContain(retained, grid.FilteredAddons);
            Assert.Equal("(Available 2 / Subscribed 4)", grid.AddonCountDisplay);
            Assert.Equal(4, subscribe.AddonCount);
            Assert.Equal(L.Format("AddonGrid.UnorganizedOnly", 2), grid.UnorganizedFilterText);
            await WaitForAsync(HasSubscribeLink);

            grid.ShowUnorganizedOnly = true;
            PresentSubscriptions(grid, manager, bravo.AddonId);
            Assert.Same(bravo, Assert.Single(grid.FilteredAddons));
            Assert.Equal("(Available 1 / Subscribed 1)", grid.AddonCountDisplay);
            Assert.Equal(1, subscribe.AddonCount);
            Assert.Equal(L.Format("AddonGrid.UnorganizedOnly", 1), grid.UnorganizedFilterText);
            Assert.Same(alpha, grid.SelectedAddon);
            Assert.Empty(alpha.AssetMemberships);
            await WaitForAsync(() => !HasSubscribeLink());
            grid.ShowUnorganizedOnly = false;
            Assert.Same(bravo, Assert.Single(grid.FilteredAddons));
            grid.SelectedAddon = bravo;
            await WaitForAsync(HasSubscribeLink);

            // The isolated profile's real Workshop manifest is empty on activation.
            await main.RefreshActualStateFromRuntimeAsync();
            Assert.Same(inventory, grid.AllAddons);
            Assert.Empty(grid.FilteredAddons);
            Assert.Empty(bravo.AssetMemberships);
            await WaitForAsync(() => !HasSubscribeLink());
            Assert.Equal("(Available 0 / Subscribed 0)", grid.AddonCountDisplay);
            Assert.Equal(0, subscribe.AddonCount);
            Assert.Equal(L.Format("AddonGrid.UnorganizedOnly", 0), grid.UnorganizedFilterText);

            grid.SelectedAddon = alpha;
            PresentSubscriptions(grid, manager, alpha.AddonId);
            Assert.Same(alpha, Assert.Single(grid.FilteredAddons));
            Assert.Equal("(Available 1 / Subscribed 1)", grid.AddonCountDisplay);
            Assert.Equal(1, subscribe.AddonCount);
            await WaitForAsync(HasSubscribeLink);
            Assert.Equal(0, launches);
        }, initializeInventory: true);

    [AvaloniaTheory]
    [InlineData("ja-JP")]
    [InlineData("en-US")]
    public Task UnorganizedIntersectsOtherFiltersAndTracksCommittedManualMembershipOnly(string language) =>
        WithWindowAsync(async (window, main, manager) =>
        {
            var grid = main.AddonGridViewModel;
            var alpha = grid.AllAddons[0];
            var bravo = grid.AllAddons[1];
            var assets = manager.GetConfiguration().Assets;
            var manual = new Asset("Fixed") { Addons = [bravo.AddonId], State = AddonState.Disabled };
            assets.Add(manual);
            assets.Add(new Asset("Smart")
            {
                MembershipRule = new AssetMembershipRule(AssetMembershipRuleKind.Tag, "fun"),
                Addons = [alpha.AddonId]
            });
            assets.Single(asset => asset.Id == SystemAssetDefinitions.GmodDisabledId).Addons.Add(alpha.AddonId);
            var local = new AddonItemViewModel(
                new WorkshopAddon { Id = "local_test", IsLocal = true, Title = "Local" }, manager);
            var missing = new AddonItemViewModel(
                new WorkshopAddon { Id = "test-missing", IsAvailable = false, Title = "Missing" }, manager);
            var launches = 0;
            using var localSpy = local.OpenWorkshopCommand.Subscribe(_ => launches++);
            using var missingSpy = missing.OpenWorkshopCommand.Subscribe(_ => launches++);
            Assert.False(local.HasWorkshopId);
            Assert.False(missing.HasWorkshopId);
            grid.AllAddons.Add(local);
            grid.AllAddons.Add(missing);
            PresentSubscriptions(grid, manager, alpha.AddonId, bravo.AddonId);
            Assert.Empty(local.AssetMemberships);
            Assert.Empty(missing.AssetMemberships);
            var checkbox = window.GetVisualDescendants().OfType<CheckBox>()
                .Single(control => control.Name == "UnorganizedOnlyCheckBox");
            Assert.Equal(L.Format("AddonGrid.UnorganizedOnly", 1), checkbox.Content);
            await ClickAsync(window, checkbox);
            Assert.True(grid.ShowUnorganizedOnly);
            Assert.Same(alpha, Assert.Single(grid.FilteredAddons));
            Assert.Equal(L.Format("AddonGrid.ActiveFilterCount", 1), grid.ActiveFilterText);
            grid.AddonFilterIndex = 2;
            Assert.Empty(grid.FilteredAddons);
            Assert.Equal(L.Format("AddonGrid.UnorganizedOnly", 0), checkbox.Content);
            Assert.Equal(L.Format("AddonGrid.ActiveFilterCount", 2), grid.ActiveFilterText);
            grid.AddonFilterIndex = 0;
            grid.BeginMembershipChange(manual.Id);
            manual.Addons.Add(alpha.AddonId);
            grid.AddonFilterIndex = 1;
            Assert.Same(alpha, Assert.Single(grid.FilteredAddons));
            PresentSubscriptions(grid, manager, alpha.AddonId, bravo.AddonId);
            Assert.Empty(grid.FilteredAddons);
            manual.State = AddonState.Excluded;
            manual.Addons.Remove(bravo.AddonId);
            PresentSubscriptions(grid, manager, alpha.AddonId, bravo.AddonId);
            Assert.Same(bravo, Assert.Single(grid.FilteredAddons));
            var clear = window.GetVisualDescendants().OfType<Button>()
                .Single(button => button.Command == grid.ClearFiltersCommand);
            await ClickAsync(window, clear);
            Assert.False(checkbox.IsChecked);
            Assert.False(grid.HasActiveFilters);
            Assert.Equal(4, grid.FilteredAddons.Count);
            Assert.Equal(0, launches);
        }, language: language);

    [AvaloniaTheory]
    [InlineData("ja-JP", "GMod: 有効", "除外")]
    [InlineData("en-US", "GMod: Enabled", "Excluded")]
    public Task DetailShowsActualAndConflictingSourcesAndOpensNestedAndCollapsedAssets(
        string language, string badge, string excludedLabel) =>
        WithWindowAsync(async (window, main, manager) =>
        {
            var grid = main.AddonGridViewModel;
            var list = main.AssetListViewModel;
            var addon = grid.AllAddons[0];
            var config = manager.GetConfiguration();
            var group = new AssetGroup("Nested");
            config.AssetGroups.Add(group);
            var active = new Asset("Current") { Addons = [addon.AddonId] };
            var excluded = new Asset("Blocked " + new string('X', 48))
            {
                Addons = [addon.AddonId], State = AddonState.Excluded, ParentGroupId = group.Id
            };
            config.Assets.AddRange([active, excluded]);
            config.Assets.Single(a => a.Id == SystemAssetDefinitions.GmodDisabledId).Addons.Add(addon.AddonId);
            list.LoadAssets();
            list.SelectedAsset = list.GetAssetById(active.Id);
            Assert.Equal(active.Id, grid.CurrentAsset?.Id);
            PresentSubscriptions(grid, manager, addon.AddonId);
            Assert.True(addon.ActualEnabled);
            Assert.Equal(badge, addon.ActualStateBadgeText);
            Assert.False(addon.DesiredEnabled);
            Assert.Contains(excluded.Name, addon.StateReasonText);
            Assert.Contains(addon.AssetMemberships, row => row.AssetId == active.Id && row.State == AddonState.Enabled);
            Assert.Contains(addon.AssetMemberships, row => row.AssetId == SystemAssetDefinitions.SubscribeId);
            Assert.Contains(addon.AssetMemberships, row => row.State == AddonState.Disabled);
            Assert.Equal(excluded.Id, addon.AssetMemberships[0].AssetId);
            await WaitForAsync(() => window.GetVisualDescendants().OfType<TextBlock>()
                .Any(text => text.DataContext == addon && text.Text == addon.ActualStateBadgeText));
            var card = window.GetVisualDescendants().OfType<Border>()
                .Single(border => border.DataContext == addon && border.Classes.Contains("addonCard"));
            Assert.True(card.Focus(NavigationMethod.Tab));
            window.KeyPress(Key.F10, RawInputModifiers.Shift, PhysicalKey.F10, string.Empty);
            window.KeyRelease(Key.F10, RawInputModifiers.Shift, PhysicalKey.F10, string.Empty);
            Assert.Same(addon, grid.SelectedAddon);
            await WaitForAsync(() => window.GetVisualDescendants().OfType<Button>()
                .Any(button => button.Name == "CloseDetailsButton" && button.IsFocused));
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Assert.Null(grid.SelectedAddon);
            Assert.True(card.IsFocused);
            window.KeyPressQwerty(PhysicalKey.ContextMenu, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.ContextMenu, RawInputModifiers.None);
            Assert.Same(addon, grid.SelectedAddon);
            await Task.Delay(400);
            Button FindLink(string id)
            {
                Assert.Contains(addon.AssetMemberships, row => row.AssetId == id);
                var button = Assert.Single(window.GetVisualDescendants().OfType<Button>(),
                    button => button.DataContext is AddonAssetMembership row && row.AssetId == id);
                Assert.Same(grid.OpenMembershipCommand, button.Command);
                Assert.Equal(id, button.CommandParameter);
                return button;
            }
            var link = FindLink(excluded.Id);
            Assert.Contains(window.GetVisualDescendants().OfType<Button>(),
                button => button.Name == "CloseDetailsButton" && button.IsFocused);
            void Tab(RawInputModifiers modifiers = RawInputModifiers.None)
            {
                window.KeyPressQwerty(PhysicalKey.Tab, modifiers);
                window.KeyReleaseQwerty(PhysicalKey.Tab, modifiers);
            }
            for (var step = 0; step < 5 && !link.IsFocused; step++) Tab();
            Assert.True(link.IsFocused);
            Tab();
            Assert.True(FindLink(addon.AssetMemberships[1].AssetId).IsFocused);
            Tab(RawInputModifiers.Shift);
            Assert.True(link.IsFocused);
            Assert.Contains(link.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == excludedLabel);
            Assert.Contains(link.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == excluded.Name);
            Assert.InRange(link.Bounds.Width, 1, 400);
            await ClickAsync(window, link);
            Assert.Null(grid.SelectedAddon);
            Assert.Equal(group.Id, list.CurrentGroupId);
            Assert.Equal(excluded.Id, grid.CurrentAsset?.Id);
            Assert.Same(addon, Assert.Single(grid.FilteredAddons));
            Assert.True(list.IsGmodDisabledCollapsed);
            PresentSubscriptions(grid, manager, addon.AddonId);
            grid.SelectedAddon = addon;
            await Task.Delay(400);
            var systemLink = FindLink(SystemAssetDefinitions.GmodDisabledId);
            systemLink.Focus(NavigationMethod.Tab);
            Assert.True(systemLink.IsFocused);
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Assert.Null(grid.SelectedAddon);
            Assert.True(list.IsAtRoot);
            Assert.False(list.IsGmodDisabledCollapsed);
            Assert.Contains(list.Entries, entry => entry.Id == SystemAssetDefinitions.GmodDisabledId);
            Assert.Equal(SystemAssetDefinitions.GmodDisabledId, grid.CurrentAsset?.Id);
        }, initializeInventory: true, language: language);

    private static void PresentSubscriptions(AddonGridViewModel grid, AddonManager manager, params string[] ids)
    {
        // Feed the real resolver with synthetic IDs, so no card has a launchable Workshop URL.
        var subscribed = ids.ToHashSet(StringComparer.Ordinal);
        var resolver = new AssetStateResolver();
        var resolved = ids.ToDictionary(id => id, id =>
            resolver.Resolve(id, manager.GetConfiguration().Assets, subscribed), StringComparer.Ordinal);
        var actual = ids.ToDictionary(id => id, _ => true, StringComparer.Ordinal);
        grid.RefreshAfterMembershipChange(new AddonGridViewModel.RuntimeStatePresentation(resolved, actual, false), ids);
    }

    private AddonManager CreateManager(UIErrorHandler? errorHandler = null)
    {
        var workshop = Directory.CreateDirectory(Path.Combine(root, "workshop", "content", "4000"));
        var gmod = Path.Combine(root, "gmod");
        Directory.CreateDirectory(Path.Combine(gmod, "garrysmod", "cfg"));
        var manifest = Path.Combine(root, "appworkshop_4000.acf");
        File.WriteAllText(manifest, """ "AppWorkshop" { "WorkshopItemDetails" {} "WorkshopItemsInstalled" {} } """);
        return new AddonManager(new AddonManagerOptions
        {
            ErrorHandler = errorHandler,
            CustomWorkshopPath = workshop.FullName,
            CustomGmodInstallPath = gmod,
            CustomAppDataPath = Path.Combine(root, "profile"),
            CustomWorkshopCacheFilePaths = [manifest],
            DisableCacheScan = true,
            DisableMode = DisableMode.Soft
        });
    }

    private async Task WithWindowAsync(Func<MainWindow, MainWindowViewModel, AddonManager, Task> check,
        bool initializeInventory = false, UIErrorHandler? errorHandler = null, string? language = null)
    {
        using var manager = CreateManager(errorHandler);
        await manager.InitializeAsync();
        using var watcher = new GmodProcessWatcher();
        var pending = new PendingChangeManager(manager, manager.GetManagerPath());
        var previousList = ViewModelLocator.AssetListViewModel;
        var previousGrid = ViewModelLocator.AddonGridViewModel;
        var previousLanguage = LocalizationManager.Instance.CurrentLanguage;
        if (language != null) LocalizationManager.Instance.ChangeLanguage(language);
        using var main = new MainWindowViewModel(manager, watcher, pending,
            initialSettings: new AppSettings { CollapseGmodDisabledAddons = true });
        if (initializeInventory) await main.InitializeAsync();
        var grid = main.AddonGridViewModel;
        var alpha = new WorkshopAddon { Id = "test-addon-a", Title = "Alpha" };
        var bravo = new WorkshopAddon { Id = "test-addon-b", Title = "Bravo", IsFavorite = true };
        manager.GetConfiguration().AddonMetadata[alpha.Id] = alpha;
        manager.GetConfiguration().AddonMetadata[bravo.Id] = bravo;
        // Retained Workshop references can be displayed through a copy of the persisted metadata.
        grid.AllAddons.Add(new AddonItemViewModel(new WorkshopAddon { Id = alpha.Id, Title = alpha.Title }, manager));
        grid.AllAddons.Add(new AddonItemViewModel(bravo, manager));
        var launches = 0;
        using var first = grid.AllAddons[0].OpenWorkshopCommand.Subscribe(_ => launches++);
        using var second = grid.AllAddons[1].OpenWorkshopCommand.Subscribe(_ => launches++);
        Assert.All(grid.AllAddons, addon => Assert.False(addon.HasWorkshopId));
        grid.ApplyFilter();
        using var window = new MainWindow { WindowState = WindowState.Normal, Width = 680, Height = 800 };
        // Attach after opening to skip the real startup scan and update check.
        window.Show();
        // Exercise subscription to a view model attached after the visual tree is ready.
        await WaitForAsync(() => window.IsLoaded);
        window.DataContext = main;
        var previousHandler = ViewModelLocator.ErrorHandler;
        ViewModelLocator.ErrorHandler = errorHandler;
        try
        {
            await Task.Delay(350);
            await check(window, main, manager);
            Assert.Equal(0, launches);
        }
        finally
        {
            window.Close();
            ViewModelLocator.ErrorHandler = previousHandler;
            ViewModelLocator.AssetListViewModel = previousList;
            ViewModelLocator.AddonGridViewModel = previousGrid;
            LocalizationManager.Instance.ChangeLanguage(previousLanguage);
        }
    }

    private static async Task ClickAsync(Window window, Button button)
    {
        Point point = default;
        await WaitForAsync(() =>
        {
            point = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
            return button.IsEffectivelyVisible && window.InputHitTest(point) is Visual hit &&
                   (hit == button || hit.GetVisualAncestors().Contains(button));
        });
        window.MouseDown(point, MouseButton.Left, RawInputModifiers.LeftMouseButton);
        window.MouseUp(point, MouseButton.Left, RawInputModifiers.None);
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
