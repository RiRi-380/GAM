using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.VisualTree;
using GmodAddonManager.Core.Models;
using GmodAddonManager.Core.Services;
using GmodAddonManager.UI.Services;
using GmodAddonManager.UI.Views;

namespace GmodAddonManager.UI.Tests;

public sealed class EnvironmentDialogTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "gam-environment-" + Guid.NewGuid().ToString("N"));

    private async Task<AddonManager> CreateManager()
    {
        var manifest = Path.Combine(root, "appworkshop_4000.acf");
        var workshop = Path.Combine(root, "workshop");
        var gmod = Path.Combine(root, "gmod");
        Directory.CreateDirectory(workshop);
        Directory.CreateDirectory(Path.Combine(gmod, "garrysmod", "cfg"));
        File.WriteAllText(manifest, """
            "AppWorkshop" {
                "WorkshopItemDetails" { "100" { "subscribedby" "1" } "200" { "subscribedby" "1" } }
                "WorkshopItemsInstalled" { "100" { "size" "1" } "200" { "size" "1" } }
            }
            """);
        new GmodAddonStateStore(gmod).WriteDisabledIds(["200", "999"]);
        var manager = new AddonManager(new AddonManagerOptions
        {
            CustomWorkshopCacheFilePaths = [manifest], CustomWorkshopPath = workshop,
            CustomGmodInstallPath = gmod, CustomAppDataPath = Path.Combine(root, "profile"),
            DisableCacheScan = true, DisableMode = DisableMode.Soft
        });
        await manager.InitializeAsync();
        return manager;
    }

    [AvaloniaTheory]
    [InlineData("ja-JP")]
    [InlineData("en-US")]
    public async Task RecoveryUsesLocalNamesAndCopiesOnlyJournalIdsEvenWhileGameRuns(string language)
    {
        using var manager = await CreateManager();
        manager.GmodRunningProvider = () => false;
        var store = new GmodAddonStateStore(manager.GmodInstallPath!);
        store.WriteDisabledIds(["999"]);
        await manager.ApplyTrialAsync(["100", "200"], ["200", "100"]);
        manager.GetAllAddons()["100"] = new WorkshopAddon("100", "") { Title = "Map 123" };
        manager.GetAllAddons()["200"] = new WorkshopAddon("200", "") { Title = "Workshop-200" };
        var manifest = Path.Combine(root, "appworkshop_4000.acf");
        File.WriteAllText(manifest, File.ReadAllText(manifest).Replace(
            "\"200\" { \"subscribedby\"", "\"200\" { \"title\" \"Cached name\" \"subscribedby\"", StringComparison.Ordinal));
        var before = File.ReadAllBytes(store.NoMountFilePath);
        var journal = Path.Combine(manager.GetManagerPath(), "addon-trial.json");
        var record = File.ReadAllBytes(journal);
        manager.GmodRunningProvider = () => true;
        var previousLanguage = LocalizationManager.Instance.CurrentLanguage;
        LocalizationManager.Instance.ChangeLanguage(language);
        var dialog = new AddonTrialsDialog(manager) { Width = 550, Height = 460 };
        try
        {
            dialog.Show();
            await Ready(dialog);
            Assert.Equal(["100    ·    Map 123", "200    ·    Cached name"],
                dialog.FindControl<ListBox>("Addons")!.Items.Cast<string>());
            var guidance = dialog.FindControl<TextBlock>("Instruction")!.Text!;
            Assert.Contains(language == "ja-JP" ? "手動" : "manual changes", guidance, StringComparison.Ordinal);
            Assert.Contains(language == "ja-JP" ? "保留" : "recover later", guidance, StringComparison.Ordinal);
            var warning = dialog.FindControl<TextBlock>("KeepWarning")!.Text!;
            Assert.Contains(language == "ja-JP" ? "この画面" : "this screen", warning, StringComparison.Ordinal);
            Assert.Contains(language == "ja-JP" ? "アセット" : "asset change", warning, StringComparison.Ordinal);
            Assert.False(dialog.FindControl<TextBlock>("Caveat")!.IsVisible);
            Assert.False(dialog.FindControl<Button>("Keep")!.IsEffectivelyEnabled);
            Assert.False(dialog.FindControl<Button>("Stop")!.IsEffectivelyEnabled);
            Assert.True(dialog.FindControl<Button>("Defer")!.IsEffectivelyEnabled);
            var clipboard = Assert.IsAssignableFrom<IClipboard>(dialog.Clipboard);
            // Avalonia.Base wraps the platform clipboard. Fail closed before clicking
            // unless its backing implementation is the headless in-memory stub.
            var fields = clipboard.GetType().GetFields(BindingFlags.Instance | BindingFlags.NonPublic);
            var backend = Assert.Single(fields, field => field.FieldType.Name == "IClipboardImpl");
            Assert.Same(typeof(AvaloniaHeadlessPlatformOptions).Assembly, backend.GetValue(clipboard)!.GetType().Assembly);
            await ClickAsync(dialog, "CopyIds");
            await Ready(dialog);
            Assert.Equal($"100{Environment.NewLine}200", await clipboard.TryGetTextAsync());
            Assert.Equal(L.Get("Trials.Copied"), dialog.FindControl<Button>("CopyIds")!.Content);
            dialog.Close();
            Assert.False(dialog.IsVisible);
            Assert.True(manager.HasActiveTrial);
            Assert.Equal(record, File.ReadAllBytes(journal));
            Assert.Equal(before, File.ReadAllBytes(store.NoMountFilePath));
        }
        finally
        {
            dialog.Close();
            LocalizationManager.Instance.ChangeLanguage(previousLanguage);
        }
    }

    [AvaloniaFact]
    public async Task RecoveryTitleBarDefersAndOnlyExplicitRestoreReenablesTrialAddons()
    {
        using var manager = await CreateManager();
        manager.GmodRunningProvider = () => false;
        var store = new GmodAddonStateStore(manager.GmodInstallPath!);
        await manager.ApplyTrialAsync(["100"], ["100"]);
        manager.GetAllAddons()["100"] = new WorkshopAddon("100", "") { Title = "Workshop-100" };
        var before = File.ReadAllBytes(store.NoMountFilePath);
        var dialog = new AddonTrialsDialog(manager);
        dialog.Show();
        try
        {
            await Ready(dialog);
            Assert.Equal("100", Assert.Single(dialog.FindControl<ListBox>("Addons")!.Items));
            dialog.Close();
            Assert.False(dialog.IsVisible);
            Assert.True(manager.HasActiveTrial);
            Assert.Equal(before, File.ReadAllBytes(store.NoMountFilePath));
            dialog = new AddonTrialsDialog(manager);
            dialog.Show();
            await Ready(dialog);
            Assert.Contains("accent", dialog.FindControl<Button>("Stop")!.Classes);
            await ClickAsync(dialog, "Stop");
            for (int i = 0; i < 100 && dialog.IsVisible; i++) await Task.Delay(20);
            Assert.False(dialog.IsVisible);
            Assert.False(manager.HasActiveTrial);
            Assert.Equal(["200", "999"], store.GetDisabledIds().Order());
        }
        finally { dialog.Close(); }
    }

    [AvaloniaFact]
    public async Task UnreadableRecoveryRecordCannotOfferToCopyIdsOrImplyVerifiedRestore()
    {
        using var manager = await CreateManager();
        manager.GmodRunningProvider = () => false;
        await manager.ApplyTrialAsync(["100"], ["100"]);
        var journal = Path.Combine(manager.GetManagerPath(), "addon-trial.json");
        File.WriteAllText(journal, "{broken");
        var dialog = new AddonTrialsDialog(manager);
        dialog.Show();
        try
        {
            await Ready(dialog);
            Assert.Empty(dialog.FindControl<ListBox>("Addons")!.Items);
            Assert.False(dialog.FindControl<Button>("CopyIds")!.IsVisible);
            Assert.DoesNotContain("accent", dialog.FindControl<Button>("Stop")!.Classes);
            Assert.Equal(L.Get("Trials.RecoveryUnknown"), dialog.FindControl<TextBlock>("Scope")!.Text);
            await ClickAsync(dialog, "Defer");
            Assert.True(manager.HasActiveTrial);
            Assert.Equal("{broken", File.ReadAllText(journal));
        }
        finally { dialog.Close(); }
    }

    [AvaloniaFact]
    public async Task RecoveryOffersAnExplicitChoiceToKeepManualChangesWithoutRestoring()
    {
        using var manager = await CreateManager();
        manager.GmodRunningProvider = () => false;
        var store = new GmodAddonStateStore(manager.GmodInstallPath!);
        await manager.ApplyTrialAsync(["100"], ["100"]);
        var journal = Path.Combine(manager.GetManagerPath(), "addon-trial.json");
        var record = File.ReadAllBytes(journal);
        var before = File.ReadAllBytes(store.NoMountFilePath);
        var dialog = new AddonTrialsDialog(manager);
        dialog.Show();
        try
        {
            await Ready(dialog);
            Assert.Equal("100", Assert.Single(dialog.FindControl<ListBox>("Addons")!.Items));
            await ClickAsync(dialog, "Keep");
            await Ready(dialog);
            Assert.True(dialog.FindControl<TextBlock>("KeepWarning")!.IsEffectivelyVisible);
            Assert.False(dialog.FindControl<Button>("Stop")!.IsEffectivelyEnabled);
            await ClickAsync(dialog, "CancelKeep");
            await Ready(dialog);
            Assert.True(manager.HasActiveTrial);
            Assert.Equal(record, File.ReadAllBytes(journal));
            Assert.True(dialog.FindControl<Button>("Stop")!.IsEffectivelyEnabled);
            await ClickAsync(dialog, "Keep");
            await Ready(dialog);
            await ClickAsync(dialog, "ConfirmKeep");
            for (int i = 0; i < 100 && dialog.IsVisible; i++) await Task.Delay(20);
            Assert.False(dialog.IsVisible);
            Assert.False(manager.HasActiveTrial);
            Assert.Equal(before, File.ReadAllBytes(store.NoMountFilePath));
            Assert.Equal(record, File.ReadAllBytes(Assert.Single(
                Directory.GetFiles(manager.GetManagerPath(), "addon-trial.json.*.archived"))));
        }
        finally { dialog.Close(); }
    }

    [AvaloniaFact]
    public async Task FinalAnswerRejectsChangedTrialConditionsAndAllowsLeavingRecovery()
    {
        using var manager = await CreateManager();
        manager.GmodRunningProvider = () => false;
        var store = new GmodAddonStateStore(manager.GmodInstallPath!);
        store.WriteDisabledIds(["999"]);
        manager.GetAllAddons()["100"] = new WorkshopAddon("100", "") { Title = "Original name" };
        var dialog = new AddonTrialsDialog(manager);
        dialog.Show();
        try
        {
            await Ready(dialog);
            Assert.True(dialog.FindControl<TextBlock>("Caveat")!.IsVisible);
            Assert.False(dialog.FindControl<Button>("CopyIds")!.IsVisible);
            await ClickAsync(dialog, "Start");
            await Ready(dialog);
            manager.GetAllAddons().Remove("100");
            store.WriteDisabledIds(["999"]);
            await ClickAsync(dialog, "Resolved");
            await Ready(dialog);
            Assert.True(manager.HasActiveTrial);
            Assert.False(dialog.FindControl<Button>("BackStep")!.IsVisible);
            Assert.Equal("100    ·    Original name", Assert.Single(dialog.FindControl<ListBox>("Addons")!.Items));
            Assert.True(dialog.FindControl<Button>("CopyIds")!.IsVisible);
            Assert.False(dialog.FindControl<TextBlock>("Caveat")!.IsVisible);
            await ClickAsync(dialog, "Defer");
            Assert.False(dialog.IsVisible);
            Assert.True(manager.HasActiveTrial);
            await manager.RestoreTrialAsync();
            Assert.False(manager.HasActiveTrial);
        }
        finally { dialog.Close(); }
    }

    [AvaloniaFact]
    public async Task TrialButtonsProtectRunningGameAndRestoreOnCompletionBackAndClose()
    {
        using var manager = await CreateManager();
        bool running = false;
        manager.GmodRunningProvider = () => running;
        var store = new GmodAddonStateStore(manager.GmodInstallPath!);
        store.WriteDisabledIds(["999"]);
        await manager.RefreshGmodDisabledAddonsFromRuntimeAsync();
        var dialog = new AddonTrialsDialog(manager);
        dialog.Show();
        try
        {
            await Ready(dialog);
            await ClickAsync(dialog, "Start");
            await Ready(dialog);
            Assert.True(manager.HasActiveTrial);
            Assert.Equal(["100", "999"], store.GetDisabledIds().Order());
            running = true;
            await Task.Delay(1200);
            Assert.False(dialog.FindControl<Button>("Resolved")!.IsEffectivelyEnabled);
            dialog.Close();
            Assert.True(dialog.IsVisible);
            Assert.True(manager.HasActiveTrial);
            running = false;
            await Task.Delay(1200);
            await ClickAsync(dialog, "Resolved");
            await Ready(dialog);
            Assert.False(manager.HasActiveTrial);
            Assert.Equal(["999"], store.GetDisabledIds());
            Assert.Equal("100", Assert.Single(dialog.FindControl<ListBox>("Addons")!.Items));
            await ClickAsync(dialog, "BackStep");
            await Ready(dialog);
            Assert.True(manager.HasActiveTrial);
            await ClickAsync(dialog, "Stop");
            for (int i = 0; i < 100 && dialog.IsVisible; i++) await Task.Delay(20);
            Assert.False(dialog.IsVisible);
            Assert.False(manager.HasActiveTrial);
            Assert.Equal(["999"], store.GetDisabledIds());
            Assert.Empty(manager.GetConfiguration().Assets.Single(a =>
                a.Id == SystemAssetDefinitions.GmodDisabledId).Addons);
        }
        finally { running = false; dialog.Close(); }
    }

    [AvaloniaFact]
    public async Task HistorySurvivesReopenAndComparesFileChangesWithoutApplying()
    {
        using var manager = await CreateManager();
        var store = new GmodAddonStateStore(manager.GmodInstallPath!);
        var dialog = new EnvironmentDialog(manager) { Width = 600, Height = 500 };
        dialog.Show();
        try
        {
            await Ready(dialog);
            var rows = dialog.FindControl<ListBox>("Results")!;
            Assert.Single(rows.Items);
            dialog.FindControl<TextBox>("RecordName")!.Text = "Hallway";
            await Task.Delay(50);
            await ClickAsync(dialog, "SaveRecord");
            await Ready(dialog);
            var history = new EnvironmentHistory(manager.GetManagerPath());
            var record = Assert.Single(history.List(out var damaged));
            Assert.Equal(0, damaged);
            Assert.Equal("Hallway", record.Name);
            Assert.Equal(["100"], record.Enabled.Keys);
        }
        finally { dialog.Close(); }

        store.WriteDisabledIds(["100", "999"]);
        var bytes = File.ReadAllBytes(store.NoMountFilePath);
        dialog = new EnvironmentDialog(manager);
        dialog.Show();
        try
        {
            await Ready(dialog);
            var result = dialog.FindControl<ListBox>("Results")!.Items.Cast<EnvironmentRow>().ToArray();
            Assert.Contains(result, row => row.Id == "100" && row.Kind == EnvironmentDifference.Disabled);
            Assert.Contains(result, row => row.Id == "200" && row.Kind == EnvironmentDifference.Extra);
            await ClickAsync(dialog, "Extract");
            await Ready(dialog);
            var copy = Assert.Single(manager.GetConfiguration().Assets, asset => !asset.IsSystem);
            Assert.Equal("Hallway", copy.Name);
            Assert.Equal(AddonState.Disabled, copy.State);
            Assert.Equal(["100"], copy.Addons);
            Assert.Equal(bytes, File.ReadAllBytes(store.NoMountFilePath));
            Assert.True(await manager.UndoLastActionAsync());
            Assert.Equal(bytes, File.ReadAllBytes(store.NoMountFilePath));
            await ClickAsync(dialog, "DeleteRecord");
            await Ready(dialog);
            await ClickAsync(dialog, "ConfirmDelete");
            await Ready(dialog);
            Assert.Empty(new EnvironmentHistory(manager.GetManagerPath()).List(out _));
            Assert.Equal(bytes, File.ReadAllBytes(store.NoMountFilePath));
        }
        finally { dialog.Close(); }
    }

    [AvaloniaFact]
    public async Task LocalRestoreShowsBothDirectionsAndSupportsReturningToTheSavedBackup()
    {
        using var manager = await CreateManager();
        var history = new EnvironmentHistory(manager.GetManagerPath());
        var first = history.Save("Scene", manager.ReadAddonEnvironment());
        Assert.Equal(["200"], first.Disabled);
        var store = new GmodAddonStateStore(manager.GmodInstallPath!);
        store.WriteDisabledIds(["100", "999"]);
        var dialog = new EnvironmentDialog(manager);
        dialog.Show();
        try
        {
            await Ready(dialog);
            await ClickAsync(dialog, "RequestRestore");
            await Ready(dialog);
            var rows = dialog.FindControl<ListBox>("Results")!.Items.Cast<EnvironmentRow>().ToArray();
            Assert.Contains(rows, row => row.Id == "100" && row.Kind == EnvironmentDifference.RestoreOn);
            Assert.Contains(rows, row => row.Id == "200" && row.Kind == EnvironmentDifference.RestoreOff);
            await ClickAsync(dialog, "CancelRestore");
            await Ready(dialog);
            Assert.Single(history.List(out _));
            Assert.Equal(["100", "999"], store.GetDisabledIds().Order());
            await ClickAsync(dialog, "RequestRestore");
            await Ready(dialog);
            await ClickAsync(dialog, "ConfirmRestore");
            await Ready(dialog);
            Assert.True(dialog.RuntimeChanged);
            Assert.Equal(["200", "999"], store.GetDisabledIds().Order());
            var backup = Assert.Single(history.List(out _), r => r.Id != first.Id);
            Assert.Equal(["100"], backup.Disabled);
            Assert.Equal(["200"], backup.Enabled.Keys);
        }
        finally { dialog.Close(); }
        dialog = new EnvironmentDialog(manager);
        dialog.Show();
        try
        {
            await Ready(dialog);
            await ClickAsync(dialog, "RequestRestore");
            await Ready(dialog);
            await ClickAsync(dialog, "ConfirmRestore");
            await Ready(dialog);
            Assert.Equal(["100", "999"], store.GetDisabledIds().Order());
        }
        finally { dialog.Close(); }
    }

    [AvaloniaFact]
    public async Task RestoreCopiesOnlyMissingEnabledSubscriptionsAndKeepsTheirRecordedDates()
    {
        using var manager = await CreateManager();
        var manifest = Path.Combine(root, "appworkshop_4000.acf");
        File.WriteAllText(manifest, """
            "AppWorkshop" {
                "WorkshopItemDetails" { "100" { "subscribedby" "1" } "200" { "subscribedby" "1" } "300" { "subscribedby" "1" } }
                "WorkshopItemsInstalled" { "100" { "size" "1" } "200" { "size" "1" } "300" { "size" "1" } }
            }
            """);
        var date = new DateTime(2026, 10, 3, 8, 24, 0, DateTimeKind.Utc);
        manager.GetConfiguration().AddonMetadata["100"] = new WorkshopAddon { Id = "100", WorkshopUpdatedAtUtc = date };
        var record = new EnvironmentHistory(manager.GetManagerPath()).Save("Scene", manager.ReadAddonEnvironment());
        Assert.Equal(date, record.Enabled["100"]);
        Assert.Equal(["200"], record.Disabled);

        File.WriteAllText(manifest, """
            "AppWorkshop" {
                "WorkshopItemDetails" { "300" { "subscribedby" "1" } }
                "WorkshopItemsInstalled" { "300" { "size" "1" } }
            }
            """);
        new GmodAddonStateStore(manager.GmodInstallPath!).WriteDisabledIds(["300", "999"]);
        var dialog = new EnvironmentDialog(manager);
        dialog.Show();
        try
        {
            await Ready(dialog);
            EnvironmentRow Missing() => Assert.Single(dialog.FindControl<ListBox>("Results")!.Items
                .Cast<EnvironmentRow>(), row => row.Kind == EnvironmentDifference.NotSubscribed);
            var before = Missing();
            Assert.Equal("100", before.Id);
            Assert.Contains(date.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.CurrentCulture), before.Detail);
            var export = dialog.FindControl<Button>("ExportComparison")!;
            Assert.Contains(dialog.FindControl<Border>("RecordPanel")!, export.GetVisualAncestors());
            await ClickAsync(dialog, "RequestRestore");
            await Ready(dialog);
            Assert.True(dialog.FindControl<Button>("ConfirmRestore")!.IsEffectivelyVisible);
            Assert.False(export.IsEffectivelyVisible);
            Assert.Equal(before, Missing());
            await ClickAsync(dialog, "CopyMissing");
            await Ready(dialog);
            Assert.Equal("100", await dialog.Clipboard!.TryGetTextAsync());
        }
        finally { dialog.Close(); }
    }

    [AvaloniaFact]
    public async Task MissingCurrentStateDoesNotReportZeroDifferences()
    {
        using var manager = await CreateManager();
        new EnvironmentHistory(manager.GetManagerPath()).Save("Scene", manager.ReadAddonEnvironment());
        var dialog = new EnvironmentDialog(manager);
        dialog.Show();
        try
        {
            await Ready(dialog);
            Assert.Single(dialog.FindControl<ListBox>("Results")!.Items);
            var path = Path.Combine(root, "appworkshop_4000.acf");
            File.Move(path, path + ".offline");
            await ClickAsync(dialog, "RefreshButton");
            await Ready(dialog);
            Assert.Empty(dialog.FindControl<ListBox>("Results")!.Items);
            Assert.False(dialog.FindControl<ComboBox>("Filter")!.IsVisible);
            Assert.DoesNotContain("0", dialog.FindControl<TextBlock>("Status")!.Text!);
            File.Move(path + ".offline", path);
            await ClickAsync(dialog, "RefreshButton");
            await Ready(dialog);
            Assert.Single(dialog.FindControl<ListBox>("Results")!.Items);
            Assert.True(dialog.FindControl<ComboBox>("Filter")!.IsVisible);
        }
        finally { dialog.Close(); }
    }

    [AvaloniaFact]
    public async Task OneDamagedHistoryFileCannotHideOtherRecordsOrLoadPathsFromNames()
    {
        using var manager = await CreateManager();
        var history = new EnvironmentHistory(manager.GetManagerPath());
        var saved = history.Save("../scene", manager.ReadAddonEnvironment());
        var folder = Path.Combine(manager.GetManagerPath(), "environment-history");
        File.WriteAllText(Path.Combine(folder, Guid.NewGuid().ToString("N") + ".json"), "{bad");
        var record = Assert.Single(history.List(out var damaged));
        Assert.Equal(1, damaged);
        Assert.Equal(saved.Id, record.Id);
        Assert.Equal("../scene", record.Name);
        Assert.False(File.Exists(Path.Combine(manager.GetManagerPath(), "scene.json")));
    }

    [AvaloniaFact]
    public async Task FriendComparisonSharesOnlyEnabledIdsAndDatesAndLeavesTheProfileUntouched()
    {
        using var manager = await CreateManager();
        var folder = manager.GetManagerPath();
        var store = new GmodAddonStateStore(manager.GmodInstallPath!);
        var addon = new WorkshopAddon("100", "local-private-folder") { Title = "private-title" };
        manager.GetConfiguration().AddonMetadata["100"] = addon;
        var current = manager.ReadAddonEnvironment();
        var file = Path.Combine(root, "friend.gamset");
        await EnvironmentExchange.WriteAsync(file, current);
        var json = File.ReadAllText(file);
        Assert.DoesNotContain("private", json, StringComparison.Ordinal);
        Assert.DoesNotContain("200", json, StringComparison.Ordinal);
        Assert.DoesNotContain("999", json, StringComparison.Ordinal);
        Assert.Equal(["100"], EnvironmentExchange.Read(file).Keys);
        store.WriteDisabledIds(["100", "999"]);
        var original = File.ReadAllBytes(store.NoMountFilePath);
        var dialog = new EnvironmentDialog(manager);
        dialog.Show();
        try
        {
            await Ready(dialog);
            await dialog.CompareFileAsync(file);
            var rows = dialog.FindControl<ListBox>("Results")!.Items.Cast<EnvironmentRow>().ToArray();
            Assert.Contains(rows, row => row.Id == "100" && row.Kind == EnvironmentDifference.Disabled);
            Assert.Contains(rows, row => row.Id == "200" && row.Kind == EnvironmentDifference.Extra);
            Assert.False(dialog.FindControl<Button>("DeleteRecord")!.IsEnabled);
            Assert.False(dialog.FindControl<Button>("Extract")!.IsEnabled);
            Assert.False(dialog.FindControl<Button>("RequestRestore")!.IsVisible);
            Assert.Empty(new EnvironmentHistory(folder).List(out _));
            Assert.Equal(original, File.ReadAllBytes(store.NoMountFilePath));
        }
        finally { dialog.Close(); }
        Assert.True(File.Exists(file));
    }

    [Theory]
    [InlineData("""{"format":"GAM.EnabledWorkshopIds","version":2,"enabled":{"1":null}}""")]
    [InlineData("""{"format":"GAM.EnabledWorkshopIds","version":1,"enabled":{"0":null}}""")]
    [InlineData("""{"format":"GAM.EnabledWorkshopIds","version":1,"enabled":{"local_345":null}}""")]
    [InlineData("""{"format":"GAM.EnabledWorkshopIds","version":1,"enabled":{"0012":null}}""")]
    public void FriendFilesRejectInvalidData(string json)
    {
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "invalid.gamset");
        File.WriteAllText(path, json);
        Assert.Throws<InvalidDataException>(() => EnvironmentExchange.Read(path));
    }

    internal static async Task Ready(Window dialog)
    {
        await Task.Delay(80);
        for (var i = 0; i < 200 && !dialog.FindControl<Grid>("LayoutRoot")!.IsEnabled; i++)
            await Task.Delay(20);
        Assert.True(dialog.FindControl<Grid>("LayoutRoot")!.IsEnabled);
        dialog.UpdateLayout();
    }

    internal static async Task ClickAsync(Window dialog, string name)
    {
        var button = dialog.FindControl<Button>(name)!;
        var timeout = System.Diagnostics.Stopwatch.StartNew();
        Point point;
        while (true)
        {
            // The layout can complete one frame before the compositor updates its hit-test tree.
            dialog.UpdateLayout();
            point = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), dialog)!.Value;
            var hit = dialog.InputHitTest(point) as Visual;
            if (button.IsEffectivelyVisible && button.IsEffectivelyEnabled &&
                (hit == button || hit?.GetVisualAncestors().Contains(button) == true)) break;
            Assert.True(timeout.Elapsed < TimeSpan.FromSeconds(5),
                $"{name} at {point} in {dialog.Bounds}, hit {hit} ({button.Bounds})");
            await Task.Delay(20);
        }
        dialog.MouseDown(point, MouseButton.Left, RawInputModifiers.LeftMouseButton);
        dialog.MouseUp(point, MouseButton.Left, RawInputModifiers.None);
    }

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, true);
    }
}
