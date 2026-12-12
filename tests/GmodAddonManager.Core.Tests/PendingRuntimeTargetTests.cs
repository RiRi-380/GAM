using GmodAddonManager.Core.Models;
using GmodAddonManager.Core.Services;

namespace GmodAddonManager.Core.Tests;

public sealed partial class AddonManagerWorkflowTests
{
    private AddonManager CreatePendingRuntimeManager(string gameRoot) => new(new AddonManagerOptions
    {
        CustomWorkshopPath = workshopPath,
        CustomAppDataPath = appDataPath,
        CustomGmodInstallPath = gameRoot,
        CustomWorkshopCacheFilePaths = [workshopManifestPath],
        DisableCacheScan = true,
        DisableMode = DisableMode.Soft,
        ScanCacheTtl = TimeSpan.Zero
    }) { StateMatchTimeout = TimeSpan.Zero, GmodRunningProvider = () => false };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PendingRuntime_FullSuccessDoesNotReplayAfterManualChange(bool retryViaQueue)
    {
        using var manager = await CreateInitializedManager();
        manager.GmodRunningProvider = () => false;
        var pending = new PendingChangeManager(manager, appDataPath);
        var other = await manager.CreateAssetAsync("Empty");
        var store = new GmodAddonStateStore(gmodRootPath);
        File.WriteAllText(noMountPath, "invalid addonnomount");
        await manager.ApplyAssetDefaultStateAsync(SystemAssetDefinitions.SubscribeId, AddonState.Disabled);
        Assert.True(pending.HasPendingChanges());

        store.WriteDisabledIds(["999"]);
        if (retryViaQueue)
            await pending.ApplyPendingChangesAsync();
        else
            await manager.ApplyAssetDefaultStateAsync(other.Id,
                other.State == AddonState.Enabled ? AddonState.Disabled : AddonState.Enabled);

        Assert.Contains("100", store.GetDisabledIds());
        Assert.Contains("200", store.GetDisabledIds());
        Assert.False(pending.HasPendingChanges());
        store.WriteDisabledIds(["200", "999"]);
        var manualState = File.ReadAllBytes(noMountPath);
        await manager.RefreshGmodDisabledAddonsFromRuntimeAsync();
        var reloaded = new PendingChangeManager(manager, appDataPath);
        await reloaded.ApplyPendingChangesAsync();
        Assert.False(reloaded.HasPendingChanges());
        Assert.Equal(manualState, File.ReadAllBytes(noMountPath));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PendingRuntime_AnotherInstallNeverReceivesAutomaticRetry(bool providerAttached)
    {
        using (var first = await CreateInitializedManager())
        {
            first.GmodRunningProvider = () => true;
            if (providerAttached)
                _ = new PendingChangeManager(first, appDataPath);
            await first.ApplyAssetDefaultStateAsync(SystemAssetDefinitions.SubscribeId, AddonState.Disabled);
        }

        var secondRoot = Path.Combine(rootPath, "OtherGame");
        var store = new GmodAddonStateStore(secondRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(store.NoMountFilePath)!);
        store.WriteDisabledIds(["999"]);
        var original = File.ReadAllBytes(noMountPath);
        var before = File.ReadAllBytes(store.NoMountFilePath);
        using var second = CreatePendingRuntimeManager(secondRoot);
        var writes = 0;
        second.RuntimeWriteObserver = _ => writes++;
        await second.InitializeAsync();
        var pending = new PendingChangeManager(second, appDataPath);
        Assert.True(pending.HasPendingChanges());
        await pending.ApplyPendingChangesAsync();
        Assert.Equal(0, writes);
        Assert.Equal(before, File.ReadAllBytes(store.NoMountFilePath));
        Assert.True(pending.HasPendingChanges());
        Assert.Equal(PendingApplyFailureKind.TargetConfirmationRequired, pending.LastFailureKind);
        Assert.Equal(store.NoMountFilePath, pending.UnconfirmedStateStorePath);

        var reloaded = new PendingChangeManager(second, appDataPath);
        await reloaded.ApplyPendingChangesAsync();
        second.GmodRunningProvider = () => true;
        await reloaded.RetryPendingChangesAsync();
        Assert.Equal(0, writes);
        Assert.Equal(store.NoMountFilePath, reloaded.UnconfirmedStateStorePath);
        second.GmodRunningProvider = () => false;
        await reloaded.RetryPendingChangesAsync();
        Assert.Equal(1, writes);
        Assert.Null(reloaded.LastFailureKind);
        Assert.False(reloaded.HasPendingChanges());
        Assert.Contains("100", store.GetDisabledIds());
        Assert.Contains("200", store.GetDisabledIds());
        Assert.Contains("999", store.GetDisabledIds());
        Assert.Equal(original, File.ReadAllBytes(noMountPath));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PendingRuntime_LegacyPendingIntentRequiresTargetConfirmation(bool deferred)
    {
        using var manager = await CreateInitializedManager();
        manager.GmodRunningProvider = () => false;
        if (deferred)
            manager.GetConfiguration().PendingRuntimeApplyRequired = true;
        else
            File.WriteAllText(Path.Combine(appDataPath, "pending.json"),
                """{"changes":[{"action":"disable","addonId":"100"},{"action":"apply_states","addonId":"*"}]}""");

        var pending = new PendingChangeManager(manager, appDataPath);
        Assert.Equal("apply_states", Assert.Single(pending.GetPendingChanges()).Action);
        var writes = 0;
        manager.RuntimeWriteObserver = _ => writes++;
        await pending.ApplyPendingChangesAsync();
        Assert.Equal(0, writes);
        Assert.Equal(noMountPath, pending.UnconfirmedStateStorePath);
        await pending.RetryPendingChangesAsync();
        Assert.Equal(1, writes);
        Assert.False(pending.HasPendingChanges());
        Assert.DoesNotContain("100", new GmodAddonStateStore(gmodRootPath).GetDisabledIds());
    }

    [Fact]
    public async Task PendingRuntime_OnlyTheOriginalDestinationCanAutomaticallyCompleteTheMarker()
    {
        using (var first = await CreateInitializedManager())
        {
            first.GmodRunningProvider = () => true;
            _ = new PendingChangeManager(first, appDataPath);
            await first.ApplyAssetDefaultStateAsync(SystemAssetDefinitions.SubscribeId, AddonState.Disabled);
        }

        var otherRoot = Path.Combine(rootPath, "SecondGame");
        Directory.CreateDirectory(Path.Combine(otherRoot, "garrysmod", "cfg"));
        new GmodAddonStateStore(otherRoot).WriteDisabledIds(["999"]);
        using (var other = CreatePendingRuntimeManager(otherRoot))
        {
            await other.InitializeAsync();
            var pending = new PendingChangeManager(other, appDataPath);
            Assert.True(await other.UpdateAddonStatesAsync());
            Assert.True(pending.HasPendingChanges());
        }

        using var original = await CreateInitializedManager();
        original.GmodRunningProvider = () => false;
        var restored = new PendingChangeManager(original, appDataPath);
        Assert.Null(restored.UnconfirmedStateStorePath);
        Assert.True(restored.HasPendingChanges());
        await restored.ApplyPendingChangesAsync();
        Assert.False(restored.HasPendingChanges());
        Assert.Contains("100", new GmodAddonStateStore(gmodRootPath).GetDisabledIds());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PendingRuntime_ReplacementDuringFullWriteSurvives(bool pendingRetry)
    {
        using var manager = await CreateInitializedManager();
        manager.GmodRunningProvider = () => false;
        var pending = new PendingChangeManager(manager, appDataPath);
        pending.QueueApplyStates();
        var previous = Assert.Single(pending.GetPendingChanges());
        manager.RuntimeWriteObserver = _ => pending.QueueApplyStates();
        if (pendingRetry)
            await pending.ApplyPendingChangesAsync();
        else
            Assert.True(await manager.UpdateAddonStatesAsync());
        Assert.NotSame(previous, Assert.Single(pending.GetPendingChanges()));
        Assert.True(new PendingChangeManager(manager, appDataPath).HasPendingChanges());
    }

    [Fact]
    public async Task PendingRuntime_ReplacementDuringGameCheckSurvives()
    {
        using var manager = await CreateInitializedManager();
        var pending = new PendingChangeManager(manager, appDataPath);
        pending.QueueApplyStates();
        var checks = 0;
        manager.GmodRunningProvider = () =>
        {
            if (++checks == 1)
                pending.QueueApplyStates();
            return false;
        };
        Assert.True(await manager.UpdateAddonStatesAsync());
        Assert.True(pending.HasPendingChanges());
    }

    [Fact]
    public async Task PendingRuntime_CompletedWhileWaitingCannotReplay()
    {
        using var manager = await CreateInitializedManager();
        manager.GmodRunningProvider = () => false;
        var pending = new PendingChangeManager(manager, appDataPath);
        pending.QueueApplyStates();
        var writes = 0;
        manager.RuntimeWriteObserver = _ => writes++;
        var store = new GmodAddonStateStore(gmodRootPath);
        pending.BeforeRuntimeApplyAsync = async () =>
        {
            Assert.True(await manager.UpdateAddonStatesAsync());
            store.WriteDisabledIds(["100", "999"]);
        };
        await pending.ApplyPendingChangesAsync();
        Assert.Equal(1, writes);
        Assert.Contains("100", store.GetDisabledIds());
        Assert.False(pending.HasPendingChanges());
        Assert.Null(pending.LastFailureKind);
    }

    [Fact]
    public async Task PendingRuntime_FullSuccessBeforeProviderArrivalClearsDeferredIntent()
    {
        using var manager = await CreateInitializedManager();
        manager.GmodRunningProvider = () => true;
        Assert.False(await manager.UpdateAddonStatesAsync());
        Assert.Equal(noMountPath, manager.GetConfiguration().PendingRuntimeApplyStateStorePath);
        manager.GmodRunningProvider = () => false;
        Assert.True(await manager.UpdateAddonStatesAsync());
        Assert.False(manager.GetConfiguration().PendingRuntimeApplyRequired);
        Assert.Null(manager.GetConfiguration().PendingRuntimeApplyStateStorePath);
        Assert.False(new PendingChangeManager(manager, appDataPath).HasPendingChanges());
    }

    [Theory]
    [InlineData("pending.json")]
    [InlineData("pending.json.bak")]
    public async Task PendingRuntime_CleanupFailureIsVisibleAndDoesNotAutoReplay(string name)
    {
        using var manager = await CreateInitializedManager();
        manager.GmodRunningProvider = () => false;
        var pending = new PendingChangeManager(manager, appDataPath);
        pending.QueueApplyStates();
        var writes = 0;
        manager.RuntimeWriteObserver = _ => writes++;
        using (File.Open(Path.Combine(appDataPath, name), FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.True(await manager.UpdateAddonStatesAsync());
        Assert.Equal(PendingApplyFailureKind.PendingStorageFailed, pending.LastFailureKind);
        Assert.True(pending.HasPendingChanges());
        await pending.ApplyPendingChangesAsync();
        Assert.Equal(1, writes);
        var reloaded = new PendingChangeManager(manager, appDataPath);
        await reloaded.ApplyPendingChangesAsync();
        Assert.Equal(1, writes);
        Assert.Equal(noMountPath, reloaded.UnconfirmedStateStorePath);
        await reloaded.RetryPendingChangesAsync();
        Assert.Equal(2, writes);
        Assert.False(reloaded.HasPendingChanges());
        Assert.Null(reloaded.LastFailureKind);
    }

    [Fact]
    public async Task PendingRuntime_CompletedRecoveredWriteCannotQueueAgainOnProviderArrival()
    {
        using var manager = await CreateInitializedManager();
        manager.GmodRunningProvider = () => false;
        AddAsset(manager, "Exclude", AddonState.Excluded, "100");
        manager.GetConfiguration().PendingGamRuntimeWrite =
            new GmodDisabledAddonReconciliationService().CreatePendingWrite(
                new Dictionary<string, bool> { ["100"] = false },
                new Dictionary<string, bool> { ["100"] = true },
                DateTime.UtcNow, noMountPath);
        await manager.SaveConfigurationImmediatelyAsync();
        Assert.True(await manager.UpdateAddonStatesAsync());
        Assert.Contains("100", new GmodAddonStateStore(gmodRootPath).GetDisabledIds());
        Assert.Null(manager.GetConfiguration().PendingGamRuntimeWrite);
        var pending = new PendingChangeManager(manager, appDataPath);
        Assert.False(pending.HasPendingChanges());
    }

    [Fact]
    public async Task PendingRuntime_PartialSuccessDoesNotConsumeFullMarker()
    {
        using var manager = await CreateInitializedManager();
        manager.GmodRunningProvider = () => false;
        var pending = new PendingChangeManager(manager, appDataPath);
        pending.QueueApplyStates();
        var previous = Assert.Single(pending.GetPendingChanges());
        AddAsset(manager, "Excluded", AddonState.Excluded, "100");
        var impact = new GamImportRuntimeImpact(true, new Dictionary<string, bool> { ["100"] = false });
        var result = await manager.UpdateAddonStatesWithResultAsync(
            allowConflictSupersede: true, approvedImportImpact: impact);
        Assert.True(result.Succeeded);
        Assert.Same(previous, Assert.Single(pending.GetPendingChanges()));
    }
}
