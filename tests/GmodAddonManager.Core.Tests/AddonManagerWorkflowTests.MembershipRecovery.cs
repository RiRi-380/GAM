using GmodAddonManager.Core.Models;
using GmodAddonManager.Core.Services;

namespace GmodAddonManager.Core.Tests;

public sealed partial class AddonManagerWorkflowTests
{
    [Theory]
    [InlineData("single")]
    [InlineData("bundle")]
    public async Task MembershipRecovery_ImportUndoReevaluatesOverlapAndPreservesManualOff(string kind)
    {
        await PrepareTaggedAssetAsync(AddonState.Excluded);
        using var manager = CreateScopedManager();
        await manager.InitializeAsync();
        var store = new GmodAddonStateStore(gmodRootPath);
        store.WriteDisabledIds(["100", "200", "999"]);
        await manager.RefreshGmodDisabledAddonsFromRuntimeAsync();

        // 100 was already excluded by Smart. Only 200 was manually off.
        var path = Path.Combine(rootPath, "overlap.gam");
        var membership = GamAssetDocumentMembership.Fixed(["100", "200"]);
        var service = new GamAssetFileService();
        if (kind == "bundle")
        {
            await service.WriteBundleAsync(path, new GamAssetBundleDocument(
                [new GamAssetBundleAsset("incoming", "Incoming", GamAssetDocumentState.Excluded, membership)], []));
        }
        else
        {
            await service.WriteAsync(path, new GamAssetDocument("Incoming", GamAssetDocumentState.Excluded, membership));
        }
        var preview = await manager.PreviewGamFileImportAsync(path);
        var impact = manager.PreviewGamImportRuntimeImpact(preview);
        Assert.True(impact.IsKnown);
        Assert.Empty(impact.Changes);
        var writes = ObserveRuntimeWrites(manager);
        await manager.ImportGamFileAsync(preview, singleAssetName: null, confirmedImpact: impact);
        WriteFunTag("100", present: false);
        Assert.True((await manager.ReconcileSmartAssetsAsync()).MembershipChanged);
        Assert.False(manager.GetFinalAddonStates()["100"]);
        Assert.Empty(writes);

        Assert.True(await manager.UndoLastActionAsync());
        Assert.True(manager.GetFinalAddonStates()["100"]);
        Assert.Equal(["200", "999"], store.GetDisabledIds().OrderBy(id => id));
        Assert.Equal(new KeyValuePair<string, bool>("100", true), Assert.Single(Assert.Single(writes)));
    }

    [Theory]
    [InlineData("smart", "direct")]
    [InlineData("smart", "startup")]
    [InlineData("undo", "inventory")]
    [InlineData("undo", "startup")]
    public async Task MembershipRecovery_UnreadableRuntimeRetriesOnlyUnappliedIds(string change, string route)
    {
        var manager = await SaveMembershipChangeWithInvalidStoreAsync(change);
        var store = new GmodAddonStateStore(gmodRootPath);
        store.WriteDisabledIds(["100", "200", "999"]);
        if (route == "startup")
            manager.Dispose();
        using var active = route == "startup" ? CreateScopedManager() : manager;
        var writes = ObserveRuntimeWrites(active);
        switch (route)
        {
            case "startup": await active.InitializeAsync(); break;
            case "inventory": await active.ScanWorkshopFolderAsync(); break;
            case "direct": Assert.False((await active.ReconcileSmartAssetsAsync()).MembershipChanged); break;
        }

        Assert.Equal(["200", "999"], store.GetDisabledIds().OrderBy(id => id));
        Assert.Equal(new KeyValuePair<string, bool>("100", true), Assert.Single(Assert.Single(writes)));
        Assert.False(active.GetConfiguration().PendingRuntimeApplyRequired);

        // A later manual OFF must survive a second refresh.
        store.WriteDisabledIds(["100", "200", "999"]);
        await active.ScanWorkshopFolderAsync();
        Assert.Single(writes);
        Assert.Contains("100", store.GetDisabledIds());
    }

    [Fact]
    public async Task MembershipRecovery_OverlappingFailuresMergeWithNewSubscriptionsOnce()
    {
        WorkshopManifestTestData.Write(rootPath, "100", "200", "300");
        using var manager = await SaveMembershipChangeWithInvalidStoreAsync("smart");
        var writes = ObserveRuntimeWrites(manager);
        WriteFunTag("200", present: true);
        Assert.True((await manager.ReconcileSmartAssetsAsync()).MembershipChanged);
        Assert.Empty(writes);
        Assert.False(manager.GetConfiguration().PendingRuntimeApplyRequired);
        WorkshopManifestTestData.Write(rootPath, "100", "200", "300", "400");
        var store = new GmodAddonStateStore(gmodRootPath);
        store.WriteDisabledIds(["100", "300", "400", "999"]);
        manager.InvalidateWorkshopScanCache();
        await manager.ScanForNewAddonsAsync();

        var applied = Assert.Single(writes);
        Assert.Equal(3, applied.Count);
        Assert.True(applied["100"]);
        Assert.False(applied["200"]);
        Assert.True(applied["400"]);
        Assert.Equal(["200", "300", "999"], store.GetDisabledIds().OrderBy(id => id));
    }

    [Fact]
    public async Task MembershipRecovery_SecondReadFailsBeforeJournalingAndStaysScoped()
    {
        await PrepareTaggedAssetAsync(AddonState.Excluded);
        using var manager = CreateScopedManager();
        await manager.InitializeAsync();
        var writes = ObserveRuntimeWrites(manager);
        WriteFunTag("100", present: false);
        manager.GmodRunningProvider = () =>
        {
            File.WriteAllText(noMountPath, "malformed");
            return false;
        };
        await manager.ReconcileSmartAssetsAsync();
        Assert.Empty(writes);
        Assert.Null(manager.GetConfiguration().PendingGamRuntimeWrite);
        Assert.False(manager.GetConfiguration().PendingRuntimeApplyRequired);

        manager.GmodRunningProvider = () => false;
        var store = new GmodAddonStateStore(gmodRootPath);
        store.WriteDisabledIds(["100", "200", "999"]);
        await manager.ReconcileSmartAssetsAsync();
        Assert.Equal(new KeyValuePair<string, bool>("100", true), Assert.Single(Assert.Single(writes)));
        Assert.Equal(["200", "999"], store.GetDisabledIds().OrderBy(id => id));
    }

    [Fact]
    public async Task MembershipRecovery_CancelledDeltaDoesNotPromoteAnotherRetryToFullApply()
    {
        using var manager = await SaveMembershipChangeWithInvalidStoreAsync("smart");
        WriteFunTag("200", present: true);
        await manager.ReconcileSmartAssetsAsync();
        manager.GmodRunningProvider = () => true;
        WriteFunTag("200", present: false);
        Assert.True((await manager.ReconcileSmartAssetsAsync()).MembershipChanged);
        Assert.False(manager.GetConfiguration().PendingRuntimeApplyRequired);

        manager.GmodRunningProvider = () => false;
        var store = new GmodAddonStateStore(gmodRootPath);
        store.WriteDisabledIds(["100", "200", "999"]);
        var writes = ObserveRuntimeWrites(manager);
        await manager.ReconcileSmartAssetsAsync();
        Assert.Equal(new KeyValuePair<string, bool>("100", true), Assert.Single(Assert.Single(writes)));
        Assert.Equal(["200", "999"], store.GetDisabledIds().OrderBy(id => id));
    }

    [Fact]
    public async Task MembershipRecovery_DoesNotFollowAChangedGamePath()
    {
        using (var first = await SaveMembershipChangeWithInvalidStoreAsync("undo"))
        {
            Assert.Equal(noMountPath, first.RuntimeStateStorePath);
        }
        var otherRoot = Path.Combine(rootPath, "OtherGmod");
        var store = new GmodAddonStateStore(otherRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(store.NoMountFilePath)!);
        store.WriteDisabledIds(["100", "200", "999"]);
        var before = File.ReadAllBytes(store.NoMountFilePath);
        using var other = CreatePendingRuntimeManager(otherRoot);
        var writes = ObserveRuntimeWrites(other);
        await other.InitializeAsync();
        await other.ScanWorkshopFolderAsync();
        Assert.Empty(writes);
        Assert.Equal(before, File.ReadAllBytes(store.NoMountFilePath));
        Assert.Equal("malformed", File.ReadAllText(noMountPath));
    }

    [Theory]
    [InlineData("explicit")]
    [InlineData("observed")]
    [InlineData("conflict")]
    [InlineData("unsubscribe")]
    [InlineData("reverse")]
    public async Task MembershipRecovery_SupersededTargetsCannotReplay(string supersededBy)
    {
        using var manager = await SaveMembershipChangeWithInvalidStoreAsync("smart");
        var store = new GmodAddonStateStore(gmodRootPath);
        var writes = ObserveRuntimeWrites(manager);
        if (supersededBy == "reverse")
        {
            WriteFunTag("100", present: true);
            Assert.True((await manager.ReconcileSmartAssetsAsync()).MembershipChanged);
            Assert.Empty(writes);
        }
        else if (supersededBy == "explicit")
        {
            store.WriteDisabledIds(["100", "999"]);
            Assert.True(await manager.UpdateAddonStatesAsync());
            Assert.True(manager.GetActualAddonEnabledState("100"));
            writes.Clear();
        }
        else if (supersededBy == "observed")
        {
            store.WriteDisabledIds(["999"]);
            await manager.RefreshGmodDisabledAddonsFromRuntimeAsync();
            Assert.True(manager.GetActualAddonEnabledState("100"));
        }
        else if (supersededBy == "unsubscribe")
        {
            WorkshopManifestTestData.Write(rootPath, "200");
            manager.InvalidateWorkshopScanCache();
        }
        else
        {
            var journal = new GmodDisabledAddonReconciliationService().CreatePendingWrite(
                new Dictionary<string, bool> { ["100"] = true, ["200"] = true },
                new Dictionary<string, bool> { ["100"] = false, ["200"] = false },
                DateTime.UtcNow, noMountPath);
            manager.GetConfiguration().PendingGamRuntimeWrite = journal;
            store.WriteDisabledIds(["100", "999"]);
            await manager.ScanWorkshopFolderAsync();
            Assert.True(journal.ConflictDetected);
            Assert.True(await manager.FinalizeRuntimeAttributionConflictAsync(journal.OperationId));
        }

        store.WriteDisabledIds(["100", "200", "999"]);
        var before = File.ReadAllBytes(noMountPath);
        await manager.ScanWorkshopFolderAsync();
        Assert.Empty(writes);
        Assert.Equal(before, File.ReadAllBytes(noMountPath));
        Assert.False(manager.GetConfiguration().PendingRuntimeApplyRequired);
    }

    [Fact]
    public async Task MembershipRecovery_RetryWhileRunningDoesNotRequestAFullApply()
    {
        using var manager = await SaveMembershipChangeWithInvalidStoreAsync("undo");
        var store = new GmodAddonStateStore(gmodRootPath);
        store.WriteDisabledIds(["100", "200", "999"]);
        var writes = ObserveRuntimeWrites(manager);
        manager.GmodRunningProvider = () => true;
        await manager.ScanWorkshopFolderAsync();
        Assert.Empty(writes);
        Assert.False(manager.GetConfiguration().PendingRuntimeApplyRequired);
        manager.GmodRunningProvider = () => false;
        await manager.ScanWorkshopFolderAsync();
        Assert.Equal(new KeyValuePair<string, bool>("100", true), Assert.Single(Assert.Single(writes)));
        Assert.Equal(["200", "999"], store.GetDisabledIds().OrderBy(id => id));
    }

    private async Task<AddonManager> SaveMembershipChangeWithInvalidStoreAsync(string change)
    {
        if (change == "smart")
            await PrepareTaggedAssetAsync(AddonState.Excluded);
        var manager = CreateScopedManager();
        await manager.InitializeAsync();
        if (change == "undo")
        {
            var preview = await CreateScopedImportAsync(manager, "single", GamAssetDocumentState.Excluded);
            await manager.ImportGamFileAsync(preview, singleAssetName: null,
                confirmedImpact: manager.PreviewGamImportRuntimeImpact(preview));
        }
        Assert.False(manager.GetActualAddonEnabledState("100"));
        var writes = ObserveRuntimeWrites(manager);
        File.WriteAllText(noMountPath, "malformed");
        if (change == "smart")
        {
            WriteFunTag("100", present: false);
            Assert.True((await manager.ReconcileSmartAssetsAsync()).MembershipChanged);
        }
        else
        {
            Assert.True(await manager.UndoLastActionAsync());
        }

        Assert.True(manager.GetFinalAddonStates()["100"]);
        Assert.Empty(writes);
        Assert.Equal("malformed", File.ReadAllText(noMountPath));
        Assert.False(manager.GetConfiguration().PendingRuntimeApplyRequired);
        Assert.Null(manager.GetConfiguration().PendingGamRuntimeWrite);
        var persisted = Newtonsoft.Json.JsonConvert.DeserializeObject<Configuration>(
            File.ReadAllText(Path.Combine(appDataPath, "config.json")));
        var retry = Assert.IsType<PendingMembershipApply>(persisted?.PathState.PendingMembershipApply);
        Assert.Equal(noMountPath, retry.StateStorePath);
        Assert.Equal(new KeyValuePair<string, bool>("100", true), Assert.Single(retry.TargetStates));
        return manager;
    }
}
