using GmodAddonManager.Core.Models;
using GmodAddonManager.Core.Services;

namespace GmodAddonManager.Core.Tests;

public sealed partial class AddonManagerWorkflowTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReapplyingAnUnchangedSetNeverQueuesAFullWriteDuringPlay(bool manualOff)
    {
        using var manager = await CreateInitializedManager();
        var pending = new PendingChangeManager(manager, manager.GetManagerPath());
        var set = await manager.SaveSwitchSetAsync("Scene");
        manager.GmodRunningProvider = () => true;
        var store = new GmodAddonStateStore(gmodRootPath);
        if (manualOff) store.WriteDisabledIds(["100", "999"]);
        var preview = manager.PreviewSwitchSetRuntime(set.Id);
        Assert.Equal(!manualOff, await manager.TryApplySwitchSetAsync(set.Id, preview));
        Assert.False(pending.HasPendingChanges());
        store.WriteDisabledIds(["100", "200", "999"]);
        manager.GmodRunningProvider = () => false;
        await pending.ApplyPendingChangesAsync();
        Assert.Contains("200", store.GetDisabledIds());
    }

    [Fact]
    public async Task FailedConfirmedReapplyNeverBecomesAFullApplyAfterRestart()
    {
        var store = new GmodAddonStateStore(gmodRootPath);
        using (var manager = CreateScopedManager())
        {
            await manager.InitializeAsync();
            var set = await manager.SaveSwitchSetAsync("One-off");
            store.WriteDisabledIds(["100", "999"]);
            var impact = manager.PreviewSwitchSetRuntime(set.Id);
            var field = typeof(AddonManager).GetField("gmodAddonStateStore",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var internalStore = (GmodAddonStateStore)field.GetValue(manager)!;
            internalStore.BeforeMergeCommitForTesting = () => throw new IOException("before replace");
            Assert.False(await manager.TryApplySwitchSetAsync(set.Id, impact));
            Assert.True(manager.GetConfiguration().PendingGamRuntimeWrite?.IsOneTimeApply);
            Assert.True(ReadPendingRuntimeConfiguration().PendingGamRuntimeWrite?.IsOneTimeApply);
        }
        store.WriteDisabledIds(["100", "200", "999"]);
        using var restart = CreateScopedManager();
        await restart.InitializeAsync();
        var pending = new PendingChangeManager(restart, appDataPath);
        await pending.ApplyPendingChangesAsync();
        Assert.False(pending.HasPendingChanges());
        Assert.Null(restart.GetConfiguration().PendingGamRuntimeWrite);
        Assert.Equal(["100", "200", "999"], store.GetDisabledIds().Order());
    }

    [Fact]
    public async Task SwitchSetWithNoAssetChangesPreviewsManualOverridesAndRejectsStaleApproval()
    {
        using var manager = await CreateInitializedManager();
        var set = await manager.SaveSwitchSetAsync("Filming");
        var store = new GmodAddonStateStore(gmodRootPath);
        store.WriteDisabledIds(["100", "999"]);
        var preview = manager.PreviewSwitchSetRuntime(set.Id);
        Assert.True(preview.IsKnown);
        Assert.True(Assert.Single(preview.Changes).Value);
        Assert.True(preview.Changes.ContainsKey("100"));
        store.WriteDisabledIds(["200", "999"]);
        Assert.False(await manager.TryApplySwitchSetAsync(set.Id, preview));
        Assert.Contains("200", store.GetDisabledIds());
        Assert.True(await manager.TryApplySwitchSetAsync(set.Id, manager.PreviewSwitchSetRuntime(set.Id)));
        Assert.Equal(["999"], store.GetDisabledIds());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GamPreviewUsesCurrentSubscriptionsAndDoesNotGuessWhenUnavailable(bool bundle)
    {
        using var manager = await CreateInitializedManager();
        var fixedAsset = AddAsset(manager, "Travel", AddonState.Disabled, "100", "200", "300");
        var path = Path.Combine(rootPath, "Travel.gam");
        if (bundle)
        {
            var group = await manager.CreateAssetGroupAsync("Group", [fixedAsset.Id]);
            await manager.ExportGamSelectionAsync([], [group.Id], path, includeImages: false);
        }
        else
        {
            await manager.ExportAssetToGamFileAsync(fixedAsset.Id, path, includeImage: false);
        }

        var baseline = manager.GetConfiguration().KnownSubscribedAddonIds.ToArray();
        var runtime = File.ReadAllBytes(noMountPath);
        var initial = await manager.PreviewGamFileImportAsync(path);
        Assert.Equal(["300"], initial.MissingSubscriptionAddonIds);
        WorkshopManifestTestData.Write(rootPath, "200", "300");
        var current = await manager.PreviewGamFileImportAsync(path);
        Assert.True(current.SubscriptionStatusKnown);
        Assert.Equal(["100"], current.MissingSubscriptionAddonIds);
        File.Move(workshopManifestPath, workshopManifestPath + ".offline");
        var unavailable = await manager.PreviewGamFileImportAsync(path);
        Assert.False(unavailable.SubscriptionStatusKnown);
        Assert.Empty(unavailable.MissingSubscriptionAddonIds);
        Assert.Equal(baseline, manager.GetConfiguration().KnownSubscribedAddonIds);
        Assert.Equal(runtime, File.ReadAllBytes(noMountPath));
    }

    [Fact]
    public async Task AllOffCannotReleaseAnEnabledGmodSourceWhenClearingSubscribeExclusion()
    {
        using var manager = await CreateInitializedManager();
        var store = new GmodAddonStateStore(gmodRootPath);
        store.WriteDisabledIds(["100", "999"]);
        await manager.RefreshGmodDisabledAddonsFromRuntimeAsync();
        var system = manager.GetConfiguration().Assets.Single(a => a.Id == SystemAssetDefinitions.GmodDisabledId);
        Assert.Contains("100", system.Addons);
        await manager.ApplyAssetDefaultStateAsync(system.Id, AddonState.Enabled);
        await manager.ApplyAssetDefaultStateAsync(SystemAssetDefinitions.SubscribeId, AddonState.Excluded);

        var preview = manager.PreviewAllOff();
        Assert.Equal(0, preview.On);
        Assert.True(await manager.TrySetAllOffAsync(preview));
        Assert.Equal(AddonState.Disabled, system.State);
        Assert.Contains("100", store.GetDisabledIds());
        Assert.Contains("200", store.GetDisabledIds());
        Assert.Contains("999", store.GetDisabledIds());
        Assert.True(await manager.UndoLastActionAsync());
        Assert.Equal(AddonState.Enabled, system.State);
        Assert.Equal(AddonState.Excluded, manager.GetConfiguration().Assets.Single(a =>
            a.Id == SystemAssetDefinitions.SubscribeId).State);
        Assert.Contains("100", store.GetDisabledIds());
    }
}
