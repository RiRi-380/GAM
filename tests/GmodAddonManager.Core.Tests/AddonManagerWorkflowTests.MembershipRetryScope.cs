using GmodAddonManager.Core.Models;
using GmodAddonManager.Core.Services;

namespace GmodAddonManager.Core.Tests;

public sealed partial class AddonManagerWorkflowTests
{
    private async Task SaveNewSubscriptionWithInvalidStoreAsync(AddonManager manager)
    {
        await manager.InitializeAsync();
        await manager.ApplyAssetDefaultStateAsync(SystemAssetDefinitions.SubscribeId, AddonState.Disabled);
        var writes = ObserveRuntimeWrites(manager);
        File.WriteAllText(noMountPath, "malformed");
        WriteFunTag("300", present: true);
        WorkshopManifestTestData.Write(rootPath, "100", "200", "300");
        manager.InvalidateWorkshopScanCache();
        await manager.ScanWorkshopFolderAsync();
        Assert.Empty(writes);
        Assert.Equal("malformed", File.ReadAllText(noMountPath));
        var persisted = ReadPendingRuntimeConfiguration();
        Assert.Contains("300", persisted.SubscriptionFirstSeenAtUtc.Keys);
        Assert.DoesNotContain("300", persisted.LastGamAppliedAddonStates.Keys);
        Assert.Equal(noMountPath, persisted.PathState.PendingNewSubscriptionPaths!["300"]);
        Assert.False(persisted.PendingRuntimeApplyRequired);
        Assert.Null(persisted.PendingGamRuntimeWrite);
    }

    [Theory]
    [InlineData("smart")]
    [InlineData("undo")]
    [InlineData("subscription")]
    public async Task MembershipRetryScope_InterruptedReplaceRetainsOnlyItsOriginalIds(string change)
    {
        var subscription = change == "subscription";
        var store = new GmodAddonStateStore(gmodRootPath);
        using (var manager = subscription
            ? CreateScopedManager() : await SaveMembershipChangeWithInvalidStoreAsync(change))
        {
            if (subscription) await SaveNewSubscriptionWithInvalidStoreAsync(manager);
            var pending = new PendingChangeManager(manager, appDataPath);
            var field = typeof(AddonManager).GetField("gmodAddonStateStore",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var internalStore = (GmodAddonStateStore)field.GetValue(manager)!;
            bool interrupted = false;
            internalStore.BeforeMergeCommitForTesting = () =>
            {
                interrupted = true;
                throw new IOException("interrupted before file replace");
            };
            store.WriteDisabledIds(subscription ? ["999"] : ["100", "200", "999"]);
            if (subscription) await manager.ScanWorkshopFolderAsync();
            else await manager.ReconcileSmartAssetsAsync();
            Assert.True(interrupted);
            Assert.False(pending.HasPendingChanges());
            var config = ReadPendingRuntimeConfiguration();
            Assert.True(config.PendingGamRuntimeWrite?.IsOneTimeApply);
            if (!subscription) Assert.NotNull(config.PathState.PendingMembershipApply);
        }
        using var recovered = CreateScopedManager();
        var writes = ObserveRuntimeWrites(recovered);
        await recovered.InitializeAsync();
        var queue = new PendingChangeManager(recovered, appDataPath);
        await recovered.ScanWorkshopFolderAsync();
        Assert.False(queue.HasPendingChanges());
        Assert.Equal(new KeyValuePair<string, bool>(subscription ? "300" : "100", !subscription),
            Assert.Single(Assert.Single(writes)));
        Assert.Equal(subscription ? new[] { "300", "999" } : ["200", "999"], store.GetDisabledIds().Order());
        Assert.Null(ReadPendingRuntimeConfiguration().PathState.PendingMembershipApply);
        Assert.Null(ReadPendingRuntimeConfiguration().PathState.PendingNewSubscriptionPaths);
    }

    [Fact]
    public async Task MembershipRetryScope_NewSubscriptionWaitsForOriginalInstall()
    {
        using (var first = CreateScopedManager())
            await SaveNewSubscriptionWithInvalidStoreAsync(first);

        var otherRoot = Path.Combine(rootPath, "OtherGame");
        var otherStore = new GmodAddonStateStore(otherRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(otherStore.NoMountFilePath)!);
        otherStore.WriteDisabledIds(["999"]);
        var before = File.ReadAllBytes(otherStore.NoMountFilePath);
        using (var other = CreatePendingRuntimeManager(otherRoot))
        {
            var writes = ObserveRuntimeWrites(other);
            await other.InitializeAsync();
            await other.ScanForNewAddonsAsync();
            await other.ScanWorkshopFolderAsync();
            Assert.Empty(writes);
            Assert.Equal(before, File.ReadAllBytes(otherStore.NoMountFilePath));
            Assert.False(other.GetConfiguration().PendingRuntimeApplyRequired);
        }

        var original = new GmodAddonStateStore(gmodRootPath);
        original.WriteDisabledIds(["999"]);
        using var restarted = CreateScopedManager();
        var retries = ObserveRuntimeWrites(restarted);
        await restarted.InitializeAsync();
        await restarted.ScanWorkshopFolderAsync();
        Assert.Equal(new KeyValuePair<string, bool>("300", false), Assert.Single(Assert.Single(retries)));
        Assert.Equal(["300", "999"], original.GetDisabledIds().OrderBy(id => id));
        Assert.Equal(before, File.ReadAllBytes(otherStore.NoMountFilePath));
        Assert.Null(ReadPendingRuntimeConfiguration().PathState.PendingNewSubscriptionPaths);
    }

    [Theory]
    [InlineData("smart", "200")]
    [InlineData("undo", "200")]
    [InlineData("smart", "100")]
    public async Task MembershipRetryScope_SingleWriteSupersedesOnlyItsOwnId(string change, string appliedId)
    {
        var store = new GmodAddonStateStore(gmodRootPath);
        using (var manager = await SaveMembershipChangeWithInvalidStoreAsync(change))
        {
            store.WriteDisabledIds(["100", "999"]);
            var writes = ObserveRuntimeWrites(manager);
            manager.DisableAddon(appliedId);
            Assert.Equal(new KeyValuePair<string, bool>(appliedId, false), Assert.Single(Assert.Single(writes)));
        }

        using var restarted = CreateScopedManager();
        var retries = ObserveRuntimeWrites(restarted);
        await restarted.InitializeAsync();
        if (appliedId == "100")
            Assert.Empty(retries);
        else
            Assert.Equal(new KeyValuePair<string, bool>("100", true), Assert.Single(Assert.Single(retries)));
        Assert.Equal([appliedId, "999"], store.GetDisabledIds().OrderBy(id => id));
        Assert.Null(ReadPendingRuntimeConfiguration().PathState.PendingMembershipApply);
    }

    [Fact]
    public async Task MembershipRetryScope_ChangingAppliedBaselineCannotReactivateSubscriptionHistory()
    {
        using (var first = CreateScopedManager())
        {
            await SaveNewSubscriptionWithInvalidStoreAsync(first);
            new GmodAddonStateStore(gmodRootPath).WriteDisabledIds(["999"]);
            await first.ScanWorkshopFolderAsync();
            Assert.False(first.GetActualAddonEnabledState("300"));
        }

        var otherRoot = Path.Combine(rootPath, "OtherGame");
        var otherStore = new GmodAddonStateStore(otherRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(otherStore.NoMountFilePath)!);
        otherStore.WriteDisabledIds(["999"]);
        using var other = CreatePendingRuntimeManager(otherRoot);
        await other.InitializeAsync();
        other.DisableAddon("200");
        Assert.Contains("300", other.GetConfiguration().SubscriptionFirstSeenAtUtc.Keys);
        Assert.DoesNotContain("300", other.GetConfiguration().LastGamAppliedAddonStates.Keys);
        var writes = ObserveRuntimeWrites(other);
        await other.ScanWorkshopFolderAsync();
        Assert.Empty(writes);
        Assert.Equal(["200", "999"], otherStore.GetDisabledIds().OrderBy(id => id));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task MembershipRetryScope_NewSubscriptionRetryNeverEnqueuesFullApply(int runningFromCheck)
    {
        using var manager = CreateScopedManager();
        await SaveNewSubscriptionWithInvalidStoreAsync(manager);
        var store = new GmodAddonStateStore(gmodRootPath);
        store.WriteDisabledIds(["999"]);
        var before = File.ReadAllBytes(noMountPath);
        var writes = ObserveRuntimeWrites(manager);
        var queue = new PendingChangeManager(manager, appDataPath);
        var checks = 0;
        manager.GmodRunningProvider = () => ++checks >= runningFromCheck;
        await manager.ScanForNewAddonsAsync();
        Assert.True(checks >= runningFromCheck);
        Assert.Empty(writes);
        Assert.Equal(before, File.ReadAllBytes(noMountPath));
        Assert.False(queue.HasPendingChanges());
        Assert.False(ReadPendingRuntimeConfiguration().PendingRuntimeApplyRequired);

        manager.GmodRunningProvider = () => false;
        await manager.ScanWorkshopFolderAsync();
        Assert.Equal(new KeyValuePair<string, bool>("300", false), Assert.Single(Assert.Single(writes)));
        Assert.Equal(["300", "999"], store.GetDisabledIds().OrderBy(id => id));
    }

    [Fact]
    public async Task MembershipRetryScope_FirstApplyIsRetiredByUnsubscribe()
    {
        using var manager = CreateScopedManager();
        await SaveNewSubscriptionWithInvalidStoreAsync(manager);
        WorkshopManifestTestData.Write(rootPath, "100", "200");
        manager.InvalidateWorkshopScanCache();
        await manager.ScanForNewAddonsAsync();
        Assert.Null(ReadPendingRuntimeConfiguration().PathState.PendingNewSubscriptionPaths);
        Assert.Equal("malformed", File.ReadAllText(noMountPath));
    }

    [Fact]
    public async Task MembershipRetryScope_SingleWritePrunesOneOfTwoOutstandingIds()
    {
        using var manager = await SaveMembershipChangeWithInvalidStoreAsync("smart");
        WriteFunTag("200", present: true);
        await manager.ReconcileSmartAssetsAsync();
        Assert.Equal(2, ReadPendingRuntimeConfiguration().PathState.PendingMembershipApply!.TargetStates.Count);

        var store = new GmodAddonStateStore(gmodRootPath);
        store.WriteDisabledIds(["100", "999"]);
        manager.EnableAddon("200");
        Assert.Equal(new KeyValuePair<string, bool>("100", true),
            Assert.Single(ReadPendingRuntimeConfiguration().PathState.PendingMembershipApply!.TargetStates));
        var writes = ObserveRuntimeWrites(manager);
        await manager.ScanWorkshopFolderAsync();
        Assert.Equal(new KeyValuePair<string, bool>("100", true), Assert.Single(Assert.Single(writes)));
        Assert.Equal(["999"], store.GetDisabledIds());
    }

    [Fact]
    public async Task MembershipRetryScope_GameStartsAtWriteBoundaryKeepsOnlyFailedDelta()
    {
        using var manager = await SaveMembershipChangeWithInvalidStoreAsync("smart");
        var store = new GmodAddonStateStore(gmodRootPath);
        store.WriteDisabledIds(["100", "200", "999"]);
        var before = File.ReadAllBytes(noMountPath);
        var writes = ObserveRuntimeWrites(manager);
        var checks = 0;
        manager.GmodRunningProvider = () => ++checks >= 2;
        await manager.ReconcileSmartAssetsAsync();
        Assert.True(checks >= 2);
        Assert.Empty(writes);
        Assert.Equal(before, File.ReadAllBytes(noMountPath));
        var persisted = ReadPendingRuntimeConfiguration();
        Assert.False(persisted.PendingRuntimeApplyRequired);
        Assert.Null(persisted.PendingGamRuntimeWrite);
        Assert.Equal(new KeyValuePair<string, bool>("100", true),
            Assert.Single(persisted.PathState.PendingMembershipApply!.TargetStates));

        manager.GmodRunningProvider = () => false;
        await manager.ReconcileSmartAssetsAsync();
        Assert.Equal(new KeyValuePair<string, bool>("100", true), Assert.Single(Assert.Single(writes)));
        Assert.Equal(["200", "999"], store.GetDisabledIds().OrderBy(id => id));
    }
}
