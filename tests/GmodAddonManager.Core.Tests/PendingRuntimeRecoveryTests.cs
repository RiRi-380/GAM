using GmodAddonManager.Core.Models;
using GmodAddonManager.Core.Services;
using Newtonsoft.Json;

namespace GmodAddonManager.Core.Tests;

public sealed partial class AddonManagerWorkflowTests
{
    [Theory]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    public async Task PendingRecovery_NewSubscriptionCannotBypassTargetConfirmation(
        bool providerAttached, bool legacy, bool running)
    {
        var markerPath = Path.Combine(appDataPath, "pending.json");
        using (var first = CreateScopedManager())
        {
            await first.InitializeAsync();
            await first.ApplyAssetDefaultStateAsync(SystemAssetDefinitions.SubscribeId, AddonState.Disabled);
            var queue = providerAttached ? new PendingChangeManager(first, appDataPath) : null;
            first.GmodRunningProvider = () => true;
            WriteFunTag("300", present: true);
            WorkshopManifestTestData.Write(rootPath, "100", "200", "300");
            first.InvalidateWorkshopScanCache();
            await first.ScanWorkshopFolderAsync();
            var config = first.GetConfiguration();
            Assert.Contains("300", config.SubscriptionFirstSeenAtUtc.Keys);
            Assert.DoesNotContain("300", config.LastGamAppliedAddonStates.Keys);
            Assert.True(queue?.HasPendingChanges() ?? config.PendingRuntimeApplyRequired);
            if (legacy && providerAttached)
            {
                File.WriteAllText(markerPath, """{"changes":[{"action":"disable","addonId":"300"}]}""");
                File.Delete(markerPath + ".bak");
            }
            else if (legacy)
            {
                config.PendingRuntimeApplyStateStorePath = null;
                await first.SaveConfigurationImmediatelyAsync();
            }
        }

        var otherRoot = Path.Combine(rootPath, "OtherGame");
        var store = new GmodAddonStateStore(otherRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(store.NoMountFilePath)!);
        store.WriteDisabledIds(["999"]);
        var before = File.ReadAllBytes(store.NoMountFilePath);
        using var second = CreatePendingRuntimeManager(otherRoot);
        second.GmodRunningProvider = () => running;
        var writes = ObserveRuntimeWrites(second);
        await second.InitializeAsync();
        Assert.Empty(writes);
        Assert.Equal(!providerAttached, second.GetConfiguration().PendingRuntimeApplyRequired);
        var pending = new PendingChangeManager(second, appDataPath);
        await second.ScanForNewAddonsAsync();
        second.GmodRunningProvider = () => false;
        await second.ScanWorkshopFolderAsync();
        await pending.ApplyPendingChangesAsync();
        Assert.Empty(writes);
        Assert.Equal(before, File.ReadAllBytes(store.NoMountFilePath));
        Assert.Equal(PendingApplyFailureKind.TargetConfirmationRequired, pending.LastFailureKind);
        Assert.Equal(legacy ? null : noMountPath,
            JsonConvert.DeserializeObject<PendingChanges>(File.ReadAllText(markerPath))!.StateStorePath);
        await pending.RetryPendingChangesAsync();
        Assert.False(pending.HasPendingChanges());
        Assert.False(Assert.Single(writes)["300"]);
    }

    [Fact]
    public async Task PendingRecovery_RecoveredJournalCannotReplaceLegacyMarker()
    {
        var intent = new GmodDisabledAddonReconciliationService().CreatePendingWrite(
            new Dictionary<string, bool> { ["100"] = false },
            new Dictionary<string, bool> { ["100"] = true },
            DateTime.UtcNow, noMountPath);
        using (var first = CreateScopedManager())
        {
            await first.InitializeAsync();
            AddAsset(first, "Exclude", AddonState.Excluded, "100");
            first.GetConfiguration().PendingGamRuntimeWrite = intent;
            await first.SaveConfigurationImmediatelyAsync();
        }
        File.WriteAllText(Path.Combine(appDataPath, "pending.json"),
            """{"changes":[{"action":"apply_states","addonId":"*"}]}""");
        using var restarted = CreateScopedManager();
        var writes = ObserveRuntimeWrites(restarted);
        await restarted.InitializeAsync();
        var pending = new PendingChangeManager(restarted, appDataPath);
        await restarted.RefreshGmodDisabledAddonsFromRuntimeAsync();
        await pending.ApplyPendingChangesAsync();
        Assert.Empty(writes);
        Assert.Equal(noMountPath, pending.UnconfirmedStateStorePath);
        Assert.Equal(intent.OperationId, ReadPendingRuntimeConfiguration().PendingGamRuntimeWrite?.OperationId);
        await pending.RetryPendingChangesAsync();
        Assert.False(Assert.Single(writes)["100"]);
        Assert.Null(ReadPendingRuntimeConfiguration().PendingGamRuntimeWrite);
    }

    [Fact]
    public async Task PendingRecovery_SmartDeltaCannotBypassLegacyMarker()
    {
        await PrepareTaggedAssetAsync(AddonState.Excluded);
        var before = File.ReadAllBytes(noMountPath);
        File.WriteAllText(Path.Combine(appDataPath, "pending.json.bak"),
            """{"changes":[{"action":"apply_states","addonId":"*"}]}""");
        WriteFunTag("100", present: false);
        using var restarted = CreateScopedManager();
        var writes = ObserveRuntimeWrites(restarted);
        await restarted.InitializeAsync();
        Assert.Empty(restarted.GetConfiguration().Assets.Single(asset => asset.IsSmart).Addons);
        Assert.Empty(writes);
        Assert.Equal(before, File.ReadAllBytes(noMountPath));
        Assert.Equal(noMountPath, new PendingChangeManager(restarted, appDataPath).UnconfirmedStateStorePath);
    }

    [Theory]
    [InlineData(false, PendingApplyFailureKind.InvalidRuntimeState)]
    [InlineData(true, PendingApplyFailureKind.RuntimeWriteFailed)]
    public async Task PendingRecovery_InvalidFirstObservationPreservesJournalDespiteImmediateRepair(
        bool locked, PendingApplyFailureKind expectedFailure)
    {
        var store = new GmodAddonStateStore(gmodRootPath);
        var repaired = false;
        FileStream? fileLock = null;
        using var manager = new AddonManager(new AddonManagerOptions
        {
            CustomWorkshopPath = workshopPath,
            CustomAppDataPath = appDataPath,
            CustomGmodInstallPath = gmodRootPath,
            CustomWorkshopCacheFilePaths = [workshopManifestPath],
            DisableCacheScan = true,
            DisableMode = DisableMode.Soft,
            ErrorHandler = new RuntimeWarningHandler(() =>
            {
                fileLock?.Dispose();
                store.WriteDisabledIds(["100", "999"]);
                repaired = true;
            })
        }) { GmodRunningProvider = () => false, StateMatchTimeout = TimeSpan.Zero };
        await manager.InitializeAsync();
        var pending = new PendingChangeManager(manager, appDataPath);
        pending.QueueApplyStates();
        var intent = new GmodDisabledAddonReconciliationService().CreatePendingWrite(
            new Dictionary<string, bool> { ["100"] = false, ["200"] = false },
            new Dictionary<string, bool> { ["100"] = true, ["200"] = true },
            DateTime.UtcNow, noMountPath);
        manager.GetConfiguration().PendingGamRuntimeWrite = intent;
        await manager.SaveConfigurationImmediatelyAsync();
        if (locked)
            fileLock = File.Open(noMountPath, FileMode.Open, FileAccess.Read, FileShare.None);
        else
            File.WriteAllText(noMountPath, "malformed");
        var writes = ObserveRuntimeWrites(manager);
        using (fileLock)
            await pending.ApplyPendingChangesAsync();
        Assert.True(repaired);
        Assert.Empty(writes);
        Assert.Equal(expectedFailure, pending.LastFailureKind);
        Assert.True(pending.HasPendingChanges());
        Assert.Same(intent, manager.GetConfiguration().PendingGamRuntimeWrite);
        Assert.Equal(intent.OperationId, ReadPendingRuntimeConfiguration().PendingGamRuntimeWrite?.OperationId);
        await pending.ApplyPendingChangesAsync();
        Assert.Equal(PendingApplyFailureKind.ConflictingGameChanges, pending.LastFailureKind);
        Assert.Empty(writes);
        Assert.Equal(["100", "999"], store.GetDisabledIds().OrderBy(id => id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PendingRecovery_DirectFullRetryRetiresOnlyOriginalFallback(bool enqueueLater)
    {
        using (var manager = CreateScopedManager())
        {
            await manager.InitializeAsync();
            var pending = new PendingChangeManager(manager, appDataPath);
            pending.QueueApplyStates();
            await DeferWithLockedBackupAsync(manager, AddonState.Disabled);
            Assert.True(pending.HasPendingChanges());
            Assert.True(ReadPendingRuntimeConfiguration().PendingRuntimeApplyRequired);
            if (enqueueLater)
                pending.BeforeRuntimeApplyAsync = () => DeferWithLockedBackupAsync(manager, AddonState.Enabled);
            var writes = ObserveRuntimeWrites(manager);
            var observedFallbacks = new List<bool>();
            pending.ChangeApplied += (_, _) =>
                observedFallbacks.Add(ReadPendingRuntimeConfiguration().PendingRuntimeApplyRequired);
            await pending.ApplyPendingChangesAsync();
            Assert.Equal(enqueueLater, Assert.Single(writes)["100"]);
            Assert.Equal(enqueueLater, Assert.Single(observedFallbacks));
            Assert.False(pending.HasPendingChanges());
            Assert.Equal(enqueueLater, manager.GetConfiguration().PendingRuntimeApplyRequired);
            Assert.Equal(enqueueLater ? noMountPath : null,
                ReadPendingRuntimeConfiguration().PendingRuntimeApplyStateStorePath);
        }

        new GmodAddonStateStore(gmodRootPath).WriteDisabledIds(["200", "999"]);
        var before = File.ReadAllBytes(noMountPath);
        using var restarted = CreateScopedManager();
        var restartWrites = ObserveRuntimeWrites(restarted);
        await restarted.InitializeAsync();
        var restored = new PendingChangeManager(restarted, appDataPath);
        Assert.Equal(enqueueLater, restored.HasPendingChanges());
        await restored.ApplyPendingChangesAsync();
        Assert.Equal(enqueueLater ? 1 : 0, restartWrites.Count);
        if (!enqueueLater)
            Assert.Equal(before, File.ReadAllBytes(noMountPath));
    }

    [Fact]
    public async Task PendingRecovery_ConflictedAutomaticApplyCannotResurrectFromFallback()
    {
        var store = new GmodAddonStateStore(gmodRootPath);
        using (var manager = CreateScopedManager())
        {
            await manager.InitializeAsync();
            var queue = new PendingChangeManager(manager, appDataPath);
            queue.QueueApplyStates();
            await DeferWithLockedBackupAsync(manager, AddonState.Disabled);
            Assert.True(manager.GetConfiguration().PendingRuntimeApplyRequired);
            manager.GetConfiguration().PendingGamRuntimeWrite =
                new GmodDisabledAddonReconciliationService().CreatePendingWrite(
                    new Dictionary<string, bool> { ["100"] = false, ["200"] = false },
                    new Dictionary<string, bool> { ["100"] = true, ["200"] = true }, DateTime.UtcNow, noMountPath);
            await manager.SaveConfigurationImmediatelyAsync();
            store.WriteDisabledIds(["100", "999"]);
            await queue.ApplyPendingChangesAsync();
            Assert.Equal(PendingApplyFailureKind.ConflictingGameChanges, queue.LastFailureKind);
            Assert.False(queue.HasPendingChanges());
            Assert.False(ReadPendingRuntimeConfiguration().PendingRuntimeApplyRequired);
        }
        using var restart = CreateScopedManager();
        await restart.InitializeAsync();
        var reloaded = new PendingChangeManager(restart, appDataPath);
        await reloaded.ApplyPendingChangesAsync();
        Assert.False(reloaded.HasPendingChanges());
        Assert.Equal(["100", "999"], store.GetDisabledIds().Order());
    }

    [Fact]
    public async Task PendingRecovery_FullRetryCannotClearChangedFallbackTarget()
    {
        using var manager = CreateScopedManager();
        await manager.InitializeAsync();
        var pending = new PendingChangeManager(manager, appDataPath);
        pending.QueueApplyStates();
        await DeferWithLockedBackupAsync(manager, AddonState.Disabled);
        var otherTarget = new GmodAddonStateStore(Path.Combine(rootPath, "OtherGame")).NoMountFilePath;
        manager.RuntimeWriteObserver = _ =>
            manager.GetConfiguration().PendingRuntimeApplyStateStorePath = otherTarget;
        await pending.ApplyPendingChangesAsync();
        Assert.False(pending.HasPendingChanges());
        var configuration = ReadPendingRuntimeConfiguration();
        Assert.True(configuration.PendingRuntimeApplyRequired);
        Assert.Equal(otherTarget, configuration.PendingRuntimeApplyStateStorePath);
    }

    [Fact]
    public async Task PendingRecovery_PartialSuccessKeepsBothFullApplyIntents()
    {
        using var manager = CreateScopedManager();
        await manager.InitializeAsync();
        var pending = new PendingChangeManager(manager, appDataPath);
        pending.QueueApplyStates();
        var marker = Assert.Single(pending.GetPendingChanges());
        await DeferWithLockedBackupAsync(manager, AddonState.Disabled);
        new GmodAddonStateStore(gmodRootPath).WriteDisabledIds(["200", "999"]);
        var impact = new GamImportRuntimeImpact(true, new Dictionary<string, bool> { ["100"] = false });
        var writes = ObserveRuntimeWrites(manager);
        var result = await manager.UpdateAddonStatesWithResultAsync(
            allowConflictSupersede: true, approvedImportImpact: impact);
        Assert.True(result.Succeeded);
        Assert.Equal("100", Assert.Single(Assert.Single(writes)).Key);
        Assert.Same(marker, Assert.Single(pending.GetPendingChanges()));
        Assert.True(ReadPendingRuntimeConfiguration().PendingRuntimeApplyRequired);
    }

    private async Task DeferWithLockedBackupAsync(AddonManager manager, AddonState state)
    {
        manager.GmodRunningProvider = () => true;
        using (File.Open(Path.Combine(appDataPath, "pending.json.bak"), FileMode.Open, FileAccess.Read, FileShare.None))
            await manager.ApplyAssetDefaultStateAsync(SystemAssetDefinitions.SubscribeId, state);
        manager.GmodRunningProvider = () => false;
    }

    private Configuration ReadPendingRuntimeConfiguration() =>
        JsonConvert.DeserializeObject<Configuration>(File.ReadAllText(Path.Combine(appDataPath, "config.json")))!;

    private sealed class RuntimeWarningHandler(Action repair) : IErrorHandler
    {
        public void HandleWarning(string message, string context)
        {
            if (context == "UpdateAddonStates" && message.Contains("addonnomount.txt", StringComparison.Ordinal))
                repair();
        }

        public void HandleInfo(string message, string context) { }
        public void HandleError(Exception ex, string context, ErrorSeverity severity = ErrorSeverity.Error) { }
    }
}
