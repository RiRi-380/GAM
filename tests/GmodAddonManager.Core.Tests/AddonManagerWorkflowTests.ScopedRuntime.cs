using GmodAddonManager.Core.Models;
using GmodAddonManager.Core.Services;

namespace GmodAddonManager.Core.Tests;

public sealed partial class AddonManagerWorkflowTests
{
    [Theory]
    [InlineData(AddonState.Disabled, false)]
    [InlineData(AddonState.Disabled, true)]
    [InlineData(AddonState.Enabled, false)] // Subscribe already enables 100.
    public async Task ScopedRuntime_NeutralStartupSyncPreservesManualOff(
        AddonState smartState, bool running)
    {
        await PrepareTaggedAssetAsync(smartState);
        var store = new GmodAddonStateStore(gmodRootPath);
        store.WriteDisabledIds(["200", "999"]);
        var before = File.ReadAllBytes(noMountPath);
        WriteFunTag("100", present: false);

        using var manager = CreateScopedManager(running);
        var writes = ObserveRuntimeWrites(manager);
        await manager.InitializeAsync();

        Assert.Empty(manager.GetConfiguration().Assets.Single(asset => asset.IsSmart).Addons);
        Assert.Contains("200", manager.GetConfiguration().Assets.Single(
            asset => asset.Id == SystemAssetDefinitions.GmodDisabledId).Addons);
        Assert.Empty(writes);
        Assert.False(manager.GetConfiguration().PendingRuntimeApplyRequired);
        Assert.Equal(before, File.ReadAllBytes(noMountPath));
    }

    [Theory]
    [InlineData(AddonState.Disabled, false)]
    [InlineData(AddonState.Excluded, false)]
    [InlineData(AddonState.Excluded, true)]
    public async Task ScopedRuntime_StartupSyncDoesNotSupersedeInterruptedWrite(
        AddonState smartState, bool running)
    {
        await PrepareTaggedAssetAsync(smartState, withJournal: true);
        new GmodAddonStateStore(gmodRootPath).WriteDisabledIds(["100", "999"]);
        var before = File.ReadAllBytes(noMountPath);
        WriteFunTag("100", present: false);

        using var manager = CreateScopedManager(running);
        var writes = ObserveRuntimeWrites(manager);
        await manager.InitializeAsync();

        Assert.Empty(manager.GetConfiguration().Assets.Single(asset => asset.IsSmart).Addons);
        Assert.True(manager.GetConfiguration().PendingGamRuntimeWrite?.ConflictDetected);
        Assert.False(manager.GetConfiguration().PendingRuntimeApplyRequired);
        Assert.Empty(writes);
        Assert.Equal(before, File.ReadAllBytes(noMountPath));
    }

    [Theory]
    [InlineData("startup")]
    [InlineData("inventory")]
    [InlineData("new")]
    [InlineData("direct")]
    public async Task ScopedRuntime_RealSmartChangeAppliesOnlyChangedDesiredIds(string route)
    {
        await PrepareTaggedAssetAsync(AddonState.Excluded);
        using var manager = CreateScopedManager();
        if (route != "startup")
            await manager.InitializeAsync();

        new GmodAddonStateStore(gmodRootPath).WriteDisabledIds(["100", "200", "999"]);
        WriteFunTag("100", present: false);
        manager.InvalidateWorkshopScanCache();
        var writes = ObserveRuntimeWrites(manager);
        switch (route)
        {
            case "startup": await manager.InitializeAsync(); break;
            case "inventory": await manager.ScanWorkshopFolderAsync(); break;
            case "new": await manager.ScanForNewAddonsAsync(); break;
            case "direct": await manager.ReconcileSmartAssetsAsync(); break;
        }

        Assert.Empty(manager.GetConfiguration().Assets.Single(asset => asset.IsSmart).Addons);
        Assert.Equal(new KeyValuePair<string, bool>("100", true), Assert.Single(Assert.Single(writes)));
        Assert.True(manager.GetActualAddonEnabledState("100"));
        Assert.False(manager.GetActualAddonEnabledState("200"));
        Assert.Contains("999", new GmodAddonStateStore(gmodRootPath).GetDisabledIds());
    }

    [Theory]
    [InlineData(AddonState.Disabled, false, false)]
    [InlineData(AddonState.Excluded, false, true)]
    [InlineData(AddonState.Excluded, true, false)]
    public async Task ScopedRuntime_RunningWithUnreadableStateOnlyDefersUncontestedChanges(
        AddonState state, bool withJournal, bool expectPending)
    {
        await PrepareTaggedAssetAsync(state, withJournal);
        File.WriteAllText(noMountPath, "malformed");
        WriteFunTag("100", present: false);
        using var manager = CreateScopedManager(running: true);
        var writes = ObserveRuntimeWrites(manager);
        await manager.InitializeAsync();

        Assert.Empty(writes);
        Assert.Equal("malformed", File.ReadAllText(noMountPath));
        Assert.Equal(withJournal, manager.GetConfiguration().PendingGamRuntimeWrite != null);
        Assert.Equal(expectPending, manager.GetConfiguration().PendingRuntimeApplyRequired);
    }

    [Fact]
    public async Task ScopedRuntime_SmartAdditionRespectsNewlyObservedSystemExclusion()
    {
        WriteFunTag("100", present: false);
        using var manager = CreateScopedManager();
        await manager.InitializeAsync();
        var smart = await manager.CreateSmartAssetAsync("Auto",
            new AssetMembershipRule(AssetMembershipRuleKind.Tag, "Fun"));
        await manager.ApplyAssetDefaultStateAsync(smart.Id, AddonState.Excluded);
        await manager.ApplyAssetDefaultStateAsync(SystemAssetDefinitions.GmodDisabledId, AddonState.Excluded);
        new GmodAddonStateStore(gmodRootPath).WriteDisabledIds(["100", "999"]);
        var before = File.ReadAllBytes(noMountPath);
        WriteFunTag("100", present: true);
        var writes = ObserveRuntimeWrites(manager);

        await manager.ReconcileSmartAssetsAsync();

        Assert.Contains("100", smart.Addons);
        Assert.Contains("100", manager.GetConfiguration().Assets.Single(
            asset => asset.Id == SystemAssetDefinitions.GmodDisabledId).Addons);
        Assert.Empty(writes);
        Assert.Equal(before, File.ReadAllBytes(noMountPath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScopedRuntime_SmartCreationAndUndoOnlyChangeAffectedId(bool inGroup)
    {
        WriteFunTag("100", present: true);
        using var manager = CreateScopedManager();
        await manager.InitializeAsync();
        await manager.ApplyAssetDefaultStateAsync(SystemAssetDefinitions.SubscribeId, AddonState.Disabled);
        var group = await manager.CreateAssetGroupAsync("Group", []);
        await manager.ApplyAssetGroupStateAsync(group.Id, AddonState.Enabled);
        new GmodAddonStateStore(gmodRootPath).WriteDisabledIds(["100", "999"]);
        var rule = new AssetMembershipRule(AssetMembershipRuleKind.Tag, "Fun");
        var writes = ObserveRuntimeWrites(manager);

        var smart = inGroup
            ? await manager.CreateAssetInGroupAsync("Auto", group.Id, rule)
            : await manager.CreateSmartAssetAsync("Auto", rule);
        Assert.Contains("100", smart.Addons);
        Assert.Equal(new KeyValuePair<string, bool>("100", true), Assert.Single(Assert.Single(writes)));
        Assert.True(manager.GetActualAddonEnabledState("100"));
        writes.Clear();

        Assert.True(await manager.UndoLastActionAsync());
        Assert.Equal(new KeyValuePair<string, bool>("100", false), Assert.Single(Assert.Single(writes)));
        Assert.False(manager.GetActualAddonEnabledState("100"));
        Assert.True(manager.GetActualAddonEnabledState("200"));
    }

    [Fact]
    public async Task ScopedRuntime_SmartDeltaAndNewSubscriptionsApplyTheirUnionOnce()
    {
        await PrepareTaggedAssetAsync(AddonState.Excluded);
        using var manager = CreateScopedManager();
        await manager.InitializeAsync();
        new GmodAddonStateStore(gmodRootPath).WriteDisabledIds(["100", "200", "400", "999"]);
        WriteFunTag("100", present: false);
        WriteFunTag("300", present: true);
        WorkshopManifestTestData.Write(rootPath, "100", "200", "300", "400");
        manager.InvalidateWorkshopScanCache();
        var writes = ObserveRuntimeWrites(manager);
        await manager.ScanWorkshopFolderAsync();

        var applied = Assert.Single(writes);
        Assert.Equal(3, applied.Count);
        Assert.True(applied["100"]);
        Assert.False(applied["300"]);
        Assert.True(applied["400"]);
        Assert.Equal(["200", "300", "999"],
            new GmodAddonStateStore(gmodRootPath).GetDisabledIds().OrderBy(id => id));
    }

    [Theory]
    [InlineData("empty", false)]
    [InlineData("empty", true)]
    [InlineData("single", false)]
    [InlineData("bundle", false)]
    [InlineData("empty-group", false)]
    [InlineData("redundant", false)]
    public async Task ScopedRuntime_NeutralUndoPreservesManualOff(string kind, bool running)
    {
        using var manager = CreateScopedManager(running);
        await manager.InitializeAsync();
        new GmodAddonStateStore(gmodRootPath).WriteDisabledIds(["200", "999"]);
        await manager.RefreshGmodDisabledAddonsFromRuntimeAsync();
        var before = File.ReadAllBytes(noMountPath);
        var writes = ObserveRuntimeWrites(manager);
        if (kind == "empty")
        {
            await manager.CreateAssetAsync("Empty");
        }
        else
        {
            var preview = await CreateScopedImportAsync(manager, kind,
                kind == "redundant" ? GamAssetDocumentState.Enabled : GamAssetDocumentState.Disabled);
            var impact = manager.PreviewGamImportRuntimeImpact(preview);
            Assert.True(impact.IsKnown);
            Assert.Empty(impact.Changes);
            await manager.ImportGamFileAsync(preview, singleAssetName: null, confirmedImpact: impact);
        }

        Assert.Equal(before, File.ReadAllBytes(noMountPath));
        Assert.True(await manager.UndoLastActionAsync());
        Assert.Empty(writes);
        Assert.False(manager.GetConfiguration().PendingRuntimeApplyRequired);
        Assert.Equal(before, File.ReadAllBytes(noMountPath));
    }

    [Theory]
    [InlineData("single")]
    [InlineData("bundle")]
    public async Task ScopedRuntime_ZeroImpactExclusionUndoPreservesExistingOff(string kind)
    {
        using var manager = CreateScopedManager();
        await manager.InitializeAsync();
        new GmodAddonStateStore(gmodRootPath).WriteDisabledIds(["100", "999"]);
        var before = File.ReadAllBytes(noMountPath);
        var writes = ObserveRuntimeWrites(manager);
        var preview = await CreateScopedImportAsync(manager, kind, GamAssetDocumentState.Excluded);
        var impact = manager.PreviewGamImportRuntimeImpact(preview);
        Assert.True(impact.IsKnown);
        Assert.Empty(impact.Changes);
        await manager.ImportGamFileAsync(preview, singleAssetName: null, confirmedImpact: impact);
        Assert.False(manager.GetFinalAddonStates()["100"]);

        Assert.True(await manager.UndoLastActionAsync());
        Assert.True(manager.GetFinalAddonStates()["100"]);
        Assert.Empty(writes);
        Assert.Equal(before, File.ReadAllBytes(noMountPath));
    }

    [Theory]
    [InlineData("single")]
    [InlineData("bundle")]
    public async Task ScopedRuntime_ConfigOnlyImportUndoDoesNotApplyAfterRuntimeRecovers(string kind)
    {
        using var manager = CreateScopedManager();
        await manager.InitializeAsync();
        File.WriteAllText(noMountPath, "malformed");
        var preview = await CreateScopedImportAsync(manager, kind, GamAssetDocumentState.Excluded);
        var impact = manager.PreviewGamImportRuntimeImpact(preview);
        Assert.False(impact.IsKnown);
        await manager.ImportGamFileAsync(preview, singleAssetName: null, confirmedImpact: impact);
        new GmodAddonStateStore(gmodRootPath).WriteDisabledIds(["100", "999"]);
        var before = File.ReadAllBytes(noMountPath);
        var writes = ObserveRuntimeWrites(manager);

        Assert.True(await manager.UndoLastActionAsync());
        Assert.Empty(writes);
        Assert.Equal(before, File.ReadAllBytes(noMountPath));
        Assert.False(manager.GetConfiguration().PendingRuntimeApplyRequired);
    }

    [Theory]
    [InlineData("single")]
    [InlineData("bundle")]
    public async Task ScopedRuntime_ImportUndoIncludesSubscriptionThatBecameActiveLater(string kind)
    {
        WorkshopManifestTestData.Write(rootPath, "200");
        using var manager = CreateScopedManager();
        await manager.InitializeAsync();
        var preview = await CreateScopedImportAsync(manager, kind, GamAssetDocumentState.Excluded);
        var impact = manager.PreviewGamImportRuntimeImpact(preview);
        Assert.Empty(impact.Changes);
        await manager.ImportGamFileAsync(preview, singleAssetName: null, confirmedImpact: impact);
        WorkshopManifestTestData.Write(rootPath, "100", "200");
        await manager.ScanWorkshopFolderAsync();
        Assert.False(manager.GetActualAddonEnabledState("100"));

        var writes = ObserveRuntimeWrites(manager);
        Assert.True(await manager.UndoLastActionAsync());
        Assert.Equal(new KeyValuePair<string, bool>("100", true), Assert.Single(Assert.Single(writes)));
    }

    [Theory]
    [InlineData("single")]
    [InlineData("bundle")]
    public async Task ScopedRuntime_ImpactfulImportUndoRestoresOnlyItsDesiredDelta(string kind)
    {
        using var manager = CreateScopedManager();
        await manager.InitializeAsync();
        var preview = await CreateScopedImportAsync(manager, kind, GamAssetDocumentState.Excluded);
        var impact = manager.PreviewGamImportRuntimeImpact(preview);
        Assert.Single(impact.Changes);
        await manager.ImportGamFileAsync(preview, singleAssetName: null, confirmedImpact: impact);
        Assert.False(manager.GetActualAddonEnabledState("100"));

        new GmodAddonStateStore(gmodRootPath).WriteDisabledIds(["100", "200", "999"]);
        var writes = ObserveRuntimeWrites(manager);
        Assert.True(await manager.UndoLastActionAsync());
        Assert.Equal(new KeyValuePair<string, bool>("100", true), Assert.Single(Assert.Single(writes)));
        Assert.True(manager.GetActualAddonEnabledState("100"));
        Assert.False(manager.GetActualAddonEnabledState("200"));
    }

    private async Task<GamAssetFileImportPreview> CreateScopedImportAsync(
        AddonManager manager, string kind, GamAssetDocumentState state)
    {
        var path = Path.Combine(rootPath, "scope.gam");
        var membership = GamAssetDocumentMembership.Fixed(["100"]);
        var service = new GamAssetFileService();
        if (kind == "empty-group")
        {
            var group = await manager.CreateAssetGroupAsync("Empty", []);
            await manager.ExportGamSelectionAsync([], [group.Id], path, includeImages: false);
        }
        else if (kind == "bundle")
        {
            await service.WriteBundleAsync(path, new GamAssetBundleDocument(
                [new GamAssetBundleAsset("incoming", "Incoming", state, membership)], []));
        }
        else
        {
            await service.WriteAsync(path, new GamAssetDocument("Incoming", state, membership));
        }
        return await manager.PreviewGamFileImportAsync(path);
    }

    private async Task PrepareTaggedAssetAsync(AddonState state, bool withJournal = false)
    {
        WriteFunTag("100", present: true);
        using var manager = CreateScopedManager();
        await manager.InitializeAsync();
        var smart = await manager.CreateSmartAssetAsync("Auto",
            new AssetMembershipRule(AssetMembershipRuleKind.Tag, "Fun"));
        Assert.Contains("100", smart.Addons);
        await manager.ApplyAssetDefaultStateAsync(smart.Id, state);
        if (withJournal)
        {
            manager.GetConfiguration().PendingGamRuntimeWrite =
                new GmodDisabledAddonReconciliationService().CreatePendingWrite(
                    new Dictionary<string, bool> { ["100"] = false, ["200"] = false },
                    new Dictionary<string, bool> { ["100"] = true, ["200"] = true },
                    DateTime.UtcNow, noMountPath);
        }
        await manager.SaveConfigurationImmediatelyAsync();
    }

    private void WriteFunTag(string id, bool present)
    {
        var folder = Path.Combine(workshopPath, id);
        Directory.CreateDirectory(Path.Combine(folder, "lua"));
        File.WriteAllText(Path.Combine(folder, "lua", "payload.txt"), "payload");
        var metadata = Path.Combine(folder, "addon.json");
        File.WriteAllText(metadata, present
            ? """{"title":"Example","type":"model","tags":["Fun"]}"""
            : """{"title":"Example","type":"model","tags":[]}""");
        File.SetLastWriteTimeUtc(metadata, DateTime.UtcNow.AddSeconds(2));
    }

    private AddonManager CreateScopedManager(bool running = false) => new(new AddonManagerOptions
    {
        CustomWorkshopPath = workshopPath,
        CustomAppDataPath = appDataPath,
        CustomGmodInstallPath = gmodRootPath,
        CustomWorkshopCacheFilePaths = [workshopManifestPath],
        DisableCacheScan = true,
        DisableMode = DisableMode.Soft,
        ScanCacheTtl = TimeSpan.Zero
    })
    {
        GmodRunningProvider = () => running,
        StateMatchTimeout = TimeSpan.Zero
    };

    private static List<IReadOnlyDictionary<string, bool>> ObserveRuntimeWrites(AddonManager manager)
    {
        var writes = new List<IReadOnlyDictionary<string, bool>>();
        manager.RuntimeWriteObserver = writes.Add;
        return writes;
    }
}
