using System.Reflection;
using GmodAddonManager.Core.Models;
using GmodAddonManager.Core.Services;
using Newtonsoft.Json.Linq;

namespace GmodAddonManager.Core.Tests;

public sealed partial class AddonManagerWorkflowTests
{
    private string TrialJournalPath => Path.Combine(appDataPath, "addon-trial.json");

    [Fact]
    public async Task TrialRecoveryGuardsUserActionsBeforeSavingOrQueuingAndPreservesUndo()
    {
        using var manager = await CreateInitializedManager();
        var pending = new PendingChangeManager(manager, appDataPath);
        var asset = await manager.CreateAssetAsync("Before");
        var action = manager.GetUndoManager().PeekLastAction();
        Assert.NotNull(action);
        await manager.ApplyTrialAsync(["100", "200"], ["100"]);
        var before = File.ReadAllBytes(Path.Combine(appDataPath, "config.json"));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            manager.AddAddonsToAssetBatchAsync(asset.Id, ["100"]));
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.UndoLastActionAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.SetAllOffAsync());
        Assert.Empty(asset.Addons);
        Assert.False(pending.HasPendingChanges());
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(appDataPath, "config.json")));
        await manager.RestoreTrialAsync();
        Assert.Same(action, manager.GetUndoManager().PeekLastAction());
    }

    [Fact]
    public async Task AmbiguousTrialTransitionDoesNotClaimManualOffOnStartup()
    {
        using (var first = await CreateInitializedManager())
        {
            first.RuntimeWriteObserver = _ => throw new IOException("interrupted");
            await Assert.ThrowsAsync<IOException>(() => first.ApplyTrialAsync(["100", "200"], ["100"]));
        }
        var store = new GmodAddonStateStore(gmodRootPath);
        store.WriteDisabledIds(["100", "888", "999"]);
        using var recovered = await CreateInitializedManager();
        Assert.True(recovered.HasActiveTrial);
        Assert.Equal(["100", "888", "999"], store.GetDisabledIds().Order());
        store.WriteDisabledIds(["100", "999"]);
        await recovered.RestoreTrialAsync();
        Assert.False(recovered.HasActiveTrial);
        Assert.Equal(["999"], store.GetDisabledIds());
    }

    [Fact]
    public async Task ManualOffMatchingTheOldTrialRoundIsNeverAutomaticallyReversed()
    {
        WorkshopManifestTestData.Write(rootPath, "100", "200", "300", "400");
        string[] enabled = ["100", "200", "300", "400"];
        using (var manager = await CreateInitializedManager())
        {
            await manager.ApplyTrialAsync(enabled, ["100", "200"]);
            manager.RuntimeWriteObserver = _ => throw new IOException("aborted after replace");
            await Assert.ThrowsAsync<IOException>(() => manager.ApplyTrialAsync(enabled, ["100"]));
        }
        var store = new GmodAddonStateStore(gmodRootPath);
        store.WriteDisabledIds(["100", "200", "999"]);
        var manual = File.ReadAllBytes(noMountPath);
        using var restart = await CreateInitializedManager();
        Assert.True(restart.HasActiveTrial);
        await restart.RefreshGmodDisabledAddonsFromRuntimeAsync();
        Assert.Equal(manual, File.ReadAllBytes(noMountPath));
        await restart.KeepCurrentTrialSettingsAsync();
        Assert.False(restart.HasActiveTrial);
        Assert.Equal(manual, File.ReadAllBytes(noMountPath));
        Assert.Single(Directory.GetFiles(appDataPath, "addon-trial.json.*.archived"));
    }

    [Fact]
    public async Task TrialRoundsOwnOnlyTheCurrentDeltaAndLeaveDesiredStateUndoAndAttributionAlone()
    {
        WorkshopManifestTestData.Write(rootPath, "100", "200", "300", "400");
        var store = new GmodAddonStateStore(gmodRootPath);
        store.WriteDisabledIds(["300", "999"]);
        using var manager = await CreateInitializedManager();
        var config = manager.GetConfiguration();
        AddAsset(manager, "Desired OFF, actually ON", AddonState.Excluded, "400");
        await manager.SaveConfigurationImmediatelyAsync();
        var configPath = Path.Combine(appDataPath, "config.json");
        var before = File.ReadAllBytes(configPath);
        var original = manager.ReadAddonEnvironment().Enabled.Keys.ToArray();
        var writes = new List<IReadOnlyDictionary<string, bool>>();
        manager.RuntimeWriteObserver = writes.Add;
        var pending = new PendingChangeManager(manager, appDataPath);

        await manager.ApplyTrialAsync(original, ["100", "200"]);
        Assert.True(manager.HasActiveTrial);
        Assert.Equal(["100", "200", "300", "999"], store.ReadSnapshot().DisabledIds);
        Assert.Equal(["300", "999"], JObject.Parse(File.ReadAllText(TrialJournalPath))["OriginalDisabled"]!.Values<string>());
        Assert.False(await manager.RefreshGmodDisabledAddonsFromRuntimeAsync());
        Assert.False(await manager.UpdateAddonStatesAsync());
        Assert.False(pending.HasPendingChanges());
        Assert.Equal(before, File.ReadAllBytes(configPath));

        await manager.ApplyTrialAsync(original, ["200"]);
        Assert.Equal(["200", "300", "999"], store.ReadSnapshot().DisabledIds);
        Assert.Equal(new KeyValuePair<string, bool>("100", true), Assert.Single(writes[1]));
        await manager.ApplyTrialAsync(original, ["400"]);
        Assert.Equal(["300", "400", "999"], store.ReadSnapshot().DisabledIds);

        // The player edited an earlier round's ID, re-enabled an original OFF
        // and added a non-subscribed ID. Only 400 belongs to the final round.
        store.WriteDisabledIds(["100", "400", "888", "999"]);
        Assert.False(await manager.RefreshGmodDisabledAddonsFromRuntimeAsync());
        await manager.RestoreTrialAsync();
        await manager.RestoreTrialAsync();
        Assert.False(manager.HasActiveTrial);
        Assert.False(File.Exists(TrialJournalPath));
        Assert.Equal(["100", "888", "999"], store.ReadSnapshot().DisabledIds);
        Assert.Equal(new KeyValuePair<string, bool>("400", true), Assert.Single(writes[3]));
        Assert.Equal(4, writes.Count);
        Assert.False(manager.GetUndoManager().CanUndo);
        Assert.Equal(before, File.ReadAllBytes(configPath));

        Assert.True(await manager.RefreshGmodDisabledAddonsFromRuntimeAsync());
        Assert.Equal(["100"], config.Assets.Single(a => a.Id == SystemAssetDefinitions.GmodDisabledId).Addons);
        Assert.Null(config.PendingGamRuntimeWrite);
    }

    [Fact]
    public async Task TrialRejectsInvalidIdsStaleSnapshotsAndNonAuthoritativeState()
    {
        using var manager = await CreateInitializedManager();
        var before = File.ReadAllBytes(noMountPath);
        string[] ids = ["100", "200"];
        foreach (var invalid in new[] { "0100", "0", "bad", "999", "18446744073709551616" })
            await Assert.ThrowsAsync<ArgumentException>(() => manager.ApplyTrialAsync(ids, [invalid]));
        await Assert.ThrowsAsync<ArgumentException>(() => manager.ApplyTrialAsync(["100", "100"], ["100"]));
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.ApplyTrialAsync(["100"], ["100"]));

        WorkshopManifestTestData.Write(rootPath, "100");
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.ApplyTrialAsync(ids, ["100"]));
        File.Move(workshopManifestPath, workshopManifestPath + ".offline");
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.ApplyTrialAsync(ids, ["100"]));
        Assert.Equal(before, File.ReadAllBytes(noMountPath));

        WorkshopManifestTestData.Write(rootPath, ids);
        File.WriteAllText(noMountPath, "malformed");
        await Assert.ThrowsAsync<InvalidDataException>(() => manager.ApplyTrialAsync(ids, ["100"]));
        Assert.Equal("malformed", File.ReadAllText(noMountPath));
        Assert.False(manager.HasActiveTrial);
        Assert.False(File.Exists(TrialJournalPath));
    }

    [Fact]
    public async Task TrialRefusesRunningGamePendingChangesAndConflictsAtEveryStep()
    {
        using var manager = await CreateInitializedManager();
        var config = manager.GetConfiguration();
        string[] ids = ["100", "200"];
        var before = File.ReadAllBytes(noMountPath);
        Task Start() => manager.ApplyTrialAsync(ids, ["100"]);
        manager.GmodRunningProvider = () => true;
        Assert.True(manager.TrialGameRunning);
        await Assert.ThrowsAsync<InvalidOperationException>(Start);
        manager.GmodRunningProvider = () => null;
        await Assert.ThrowsAsync<InvalidOperationException>(Start);
        manager.GmodRunningProvider = () => false;
        manager.PendingChangeCountProvider = () => 1;
        await Assert.ThrowsAsync<InvalidOperationException>(Start);
        manager.PendingChangeCountProvider = () => 0;
        manager.PendingApplyInProgressProvider = () => true;
        await Assert.ThrowsAsync<InvalidOperationException>(Start);
        manager.PendingApplyInProgressProvider = () => false;
        config.PendingRuntimeApplyRequired = true;
        await Assert.ThrowsAsync<InvalidOperationException>(Start);
        config.PendingRuntimeApplyRequired = false;
        config.PendingGamRuntimeWrite = new PendingGamRuntimeWrite();
        await Assert.ThrowsAsync<InvalidOperationException>(Start);
        config.PendingGamRuntimeWrite.ConflictDetected = true;
        await Assert.ThrowsAsync<InvalidOperationException>(Start);
        config.PendingGamRuntimeWrite = null;
        Assert.False(manager.HasActiveTrial);
        Assert.Equal(before, File.ReadAllBytes(noMountPath));

        await Start();
        var trial = File.ReadAllBytes(noMountPath);
        manager.GmodRunningProvider = () => true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.ApplyTrialAsync(ids, ["200"]));
        await Assert.ThrowsAsync<InvalidOperationException>(manager.RestoreTrialAsync);
        manager.GmodRunningProvider = () => false;
        Assert.False(await manager.RefreshGmodDisabledAddonsFromRuntimeAsync());
        config.PendingRuntimeApplyRequired = true;
        await Assert.ThrowsAsync<InvalidOperationException>(manager.RestoreTrialAsync);
        config.PendingRuntimeApplyRequired = false;
        Assert.True(manager.HasActiveTrial);
        Assert.Equal(trial, File.ReadAllBytes(noMountPath));
        await manager.RestoreTrialAsync();
        Assert.False(manager.HasActiveTrial);
    }

    [Theory]
    [InlineData("game")]
    [InlineData("mount")]
    [InlineData("subscriptions")]
    [InlineData("pending")]
    public async Task TrialRechecksSafetyUnderTheMountWriteLock(string change)
    {
        using var manager = await CreateInitializedManager();
        var store = (GmodAddonStateStore)typeof(AddonManager).GetField("gmodAddonStateStore",
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(manager)!;
        var running = false;
        var intentFound = false;
        manager.GmodRunningProvider = () => running;
        store.BeforeMergeCommitForTesting = () =>
        {
            store.BeforeMergeCommitForTesting = null;
            intentFound = File.Exists(TrialJournalPath);
            running = change == "game";
            if (change == "subscriptions")
                WorkshopManifestTestData.Write(rootPath, "200");
            if (change == "pending")
                manager.PendingChangeCountProvider = () => 1;
            if (change == "mount")
                File.WriteAllText(noMountPath, "\"addonnomount\" { \"1\" \"100\" \"2\" \"888\" }");
        };
        await Assert.ThrowsAsync<IOException>(() => manager.ApplyTrialAsync(["100", "200"], ["100"]));
        Assert.True(intentFound);
        Assert.False(manager.HasActiveTrial);
        Assert.False(File.Exists(TrialJournalPath));
        Assert.Equal(change == "mount" ? new[] { "100", "888" } : ["999"], store.ReadSnapshot().DisabledIds);
    }

    [Fact]
    public async Task TrialRequiresDurableIntentBeforeAnyMountWrite()
    {
        using var manager = await CreateInitializedManager();
        var before = File.ReadAllBytes(noMountPath);
        Directory.CreateDirectory(TrialJournalPath);
        await Assert.ThrowsAnyAsync<IOException>(() => manager.ApplyTrialAsync(["100", "200"], ["100"]));
        Assert.Equal(before, File.ReadAllBytes(noMountPath));
        Assert.Empty(Directory.EnumerateFiles(appDataPath, "addon-trial.json.*.tmp"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TrialRecoveryRecognizesBothSidesOfInterruptedRoundSwitch(bool applied)
    {
        using (var manager = await CreateInitializedManager())
        {
            await manager.ApplyTrialAsync(["100", "200"], ["100"]);
            var previous = File.ReadAllBytes(noMountPath);
            manager.RuntimeWriteObserver = _ => throw new IOException("Interrupted before journal finalization");
            await Assert.ThrowsAsync<IOException>(() => manager.ApplyTrialAsync(["100", "200"], ["200"]));
            if (!applied)
                File.WriteAllBytes(noMountPath, previous);
        }

        using var recovered = await CreateInitializedManager();
        Assert.True(recovered.HasActiveTrial);
        Assert.Equal(["100", "200"], recovered.GetTrialRecoveryIds());
        var actual = new GmodAddonStateStore(gmodRootPath).ReadSnapshot().DisabledIds;
        Assert.Equal([applied ? "200" : "100", "999"], actual);
        await recovered.RestoreTrialAsync();
        Assert.False(recovered.HasActiveTrial);
        Assert.Equal(["999"], new GmodAddonStateStore(gmodRootPath).ReadSnapshot().DisabledIds);
        Assert.Empty(recovered.GetConfiguration().Assets.Single(a => a.Id == SystemAssetDefinitions.GmodDisabledId).Addons);
        Assert.False(File.Exists(TrialJournalPath));
    }

    [Fact]
    public async Task TrialCannotAdvanceWhenAnActiveIdIsUnsubscribedOrExternallyReEnabled()
    {
        using var manager = await CreateInitializedManager();
        string[] ids = ["100", "200"];
        await manager.ApplyTrialAsync(ids, ["100"]);
        Task Advance() => manager.ApplyTrialAsync(ids, ["200"]);

        WorkshopManifestTestData.Write(rootPath, "200");
        await Assert.ThrowsAsync<InvalidOperationException>(Advance);
        WorkshopManifestTestData.Write(rootPath, ids);
        var store = new GmodAddonStateStore(gmodRootPath);
        store.WriteDisabledIds(["999"]);
        await Assert.ThrowsAsync<InvalidOperationException>(Advance);
        await manager.RestoreTrialAsync();
        Assert.Equal(["999"], store.ReadSnapshot().DisabledIds);
        Assert.False(manager.HasActiveTrial);
    }

    [Fact]
    public async Task TrialRejectsEditsDuringTheLastGameCheck()
    {
        using var manager = await CreateInitializedManager();
        var store = new GmodAddonStateStore(gmodRootPath);
        manager.GmodRunningProvider = () =>
        {
            if (File.Exists(TrialJournalPath))
                File.WriteAllText(noMountPath, "\"addonnomount\" { \"1\" \"888\" }");
            return false;
        };

        await Assert.ThrowsAsync<IOException>(() => manager.ApplyTrialAsync(["100", "200"], ["100"]));
        Assert.Equal(["888"], store.ReadSnapshot().DisabledIds);
        Assert.False(manager.HasActiveTrial);
    }

    [Fact]
    public async Task TrialRecoveryIsIdempotentAfterInterruptionOfBothRoundSwitchAndRestore()
    {
        using (var manager = await CreateInitializedManager())
        {
            await manager.ApplyTrialAsync(["100", "200"], ["100"]);
            manager.RuntimeWriteObserver = _ => throw new IOException("Interrupted before finalization");
            await Assert.ThrowsAsync<IOException>(() => manager.ApplyTrialAsync(["100", "200"], ["200"]));
            await Assert.ThrowsAsync<IOException>(manager.RestoreTrialAsync);
            Assert.Equal(["999"], new GmodAddonStateStore(gmodRootPath).ReadSnapshot().DisabledIds);
        }

        using var recovered = await CreateInitializedManager();
        Assert.False(recovered.HasActiveTrial);
        Assert.False(File.Exists(TrialJournalPath));
        Assert.Equal(["999"], new GmodAddonStateStore(gmodRootPath).ReadSnapshot().DisabledIds);
    }

    [Fact]
    public async Task TrialRecoveryDuringGameWaitsForExitAndKeepsUnrelatedEdits()
    {
        using (var manager = await CreateInitializedManager())
            await manager.ApplyTrialAsync(["100", "200"], ["100"]);

        var running = true;
        using var recovered = NewTrialManager(gmodRootPath);
        recovered.GmodRunningProvider = () => running;
        await recovered.InitializeAsync();
        var store = new GmodAddonStateStore(gmodRootPath);
        Assert.True(recovered.HasActiveTrial);
        Assert.Equal(["100", "999"], store.ReadSnapshot().DisabledIds);
        var fixedAsset = recovered.GetConfiguration().Assets.Single(a => a.Id == SystemAssetDefinitions.GmodDisabledId);
        Assert.Empty(fixedAsset.Addons);

        store.WriteDisabledIds(["100", "200", "888", "999"]);
        running = false;
        Assert.True(await recovered.RefreshGmodDisabledAddonsFromRuntimeAsync());
        Assert.False(recovered.HasActiveTrial);
        Assert.Equal(["200", "888", "999"], store.ReadSnapshot().DisabledIds);
        Assert.Equal(["200"], fixedAsset.Addons);
    }

    [Fact]
    public async Task TrialRecoveryNeverFollowsAChangedGamePath()
    {
        using (var manager = await CreateInitializedManager())
            await manager.ApplyTrialAsync(["100", "200"], ["100"]);

        var otherRoot = Path.Combine(rootPath, "Other");
        var otherStore = new GmodAddonStateStore(otherRoot);
        otherStore.WriteDisabledIds(["100", "777"]);
        using (var other = NewTrialManager(otherRoot))
        {
            await other.InitializeAsync();
            Assert.True(other.HasActiveTrial);
            await Assert.ThrowsAsync<InvalidOperationException>(other.RestoreTrialAsync);
            Assert.Equal(["100", "777"], otherStore.ReadSnapshot().DisabledIds);
            Assert.Equal(["100", "999"], new GmodAddonStateStore(gmodRootPath).ReadSnapshot().DisabledIds);
        }

        using var recovered = await CreateInitializedManager();
        Assert.False(recovered.HasActiveTrial);
        Assert.Equal(["999"], new GmodAddonStateStore(gmodRootPath).ReadSnapshot().DisabledIds);
    }

    [Theory]
    [InlineData("pending.json")]
    [InlineData("pending.json.bak")]
    [InlineData("addon-trial.json")]
    [InlineData("mount")]
    [InlineData("missing")]
    [InlineData("subscriptions")]
    public async Task TrialRecoveryKeepsJournalAndBaselineUntilSafe(string block)
    {
        using (var manager = await CreateInitializedManager())
            await manager.ApplyTrialAsync(["100", "200"], ["100"]);

        var path = block switch
        {
            "mount" or "missing" => noMountPath,
            "subscriptions" => workshopManifestPath,
            _ => Path.Combine(appDataPath, block)
        };
        var original = File.Exists(path) ? File.ReadAllBytes(path) : null;
        if (block is "subscriptions" or "missing")
            File.Delete(path);
        else
            File.WriteAllText(path, block.StartsWith("pending", StringComparison.Ordinal)
                ? """{"changes":[{"action":"ApplyStates"}]}""" : "malformed");

        var before = File.Exists(noMountPath) ? File.ReadAllBytes(noMountPath) : null;
        using var recovered = await CreateInitializedManager();
        Assert.True(recovered.HasActiveTrial);
        Assert.False(await recovered.RefreshGmodDisabledAddonsFromRuntimeAsync());
        Assert.Equal(before, File.Exists(noMountPath) ? File.ReadAllBytes(noMountPath) : null);
        Assert.True(recovered.GetConfiguration().LastObservedGmodAddonStates["100"]);
        Assert.Empty(recovered.GetConfiguration().Assets.Single(a => a.Id == SystemAssetDefinitions.GmodDisabledId).Addons);

        if (original == null)
            File.Delete(path);
        else
            File.WriteAllBytes(path, original);
        await recovered.RefreshGmodDisabledAddonsFromRuntimeAsync();
        Assert.False(recovered.HasActiveTrial);
        Assert.Equal(["999"], new GmodAddonStateStore(gmodRootPath).ReadSnapshot().DisabledIds);
    }

    [Fact]
    public async Task TrialStartIsRejectedWhileBatchStateGateIsHeld()
    {
        using var manager = await CreateInitializedManager();
        var asset = AddAsset(manager, "BatchTarget", AddonState.Disabled, "100");
        await manager.SaveConfigurationImmediatelyAsync();
        var saveGate = (SemaphoreSlim)typeof(AddonManager)
            .GetField("_configurationSaveGate", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(manager)!;
        var mountBefore = File.ReadAllBytes(noMountPath);

        await saveGate.WaitAsync();
        Task batchTask;
        try
        {
            batchTask = manager.ApplyAssetStatesAsync(new Dictionary<string, AddonState>
            {
                [asset.Id] = AddonState.Enabled
            });
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                manager.ApplyTrialAsync(["100", "200"], ["100"]));
            Assert.False(manager.HasActiveTrial);
            Assert.False(File.Exists(TrialJournalPath));
            Assert.Equal(mountBefore, File.ReadAllBytes(noMountPath));
        }
        finally
        {
            saveGate.Release();
        }

        await batchTask.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(AddonState.Enabled, asset.GetWholeState());

        await manager.ApplyTrialAsync(["100", "200"], ["100"]);
        Assert.True(manager.HasActiveTrial);
        await manager.RestoreTrialAsync();
        Assert.False(manager.HasActiveTrial);
    }

    [Fact]
    public async Task QueuedBatchGroupAndUndoRecheckTrialGuardAfterAcquiringStateGate()
    {
        using var manager = await CreateInitializedManager();
        var asset = await manager.CreateAssetAsync("Target");
        asset.AddAddon("100");
        var group = await manager.CreateAssetGroupAsync("Group", [asset.Id]);
        await manager.SaveConfigurationImmediatelyAsync();
        var lastUndo = manager.GetUndoManager().PeekLastAction();
        Assert.NotNull(lastUndo);
        var configBefore = File.ReadAllBytes(Path.Combine(appDataPath, "config.json"));
        var mountBefore = File.ReadAllBytes(noMountPath);

        var statesGate = (SemaphoreSlim)typeof(AddonManager)
            .GetField("assetStatesGate", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(manager)!;
        var trialField = typeof(AddonManager)
            .GetField("trialActive", BindingFlags.Instance | BindingFlags.NonPublic)!;

        await statesGate.WaitAsync();
        Task batchTask;
        Task<bool> groupTask;
        Task<bool> undoTask;
        try
        {
            batchTask = manager.ApplyAssetStatesAsync(new Dictionary<string, AddonState>
            {
                [asset.Id] = AddonState.Excluded
            });
            groupTask = manager.TryApplyAssetGroupStateAsync(group.Id, AddonState.Excluded, expected: null);
            undoTask = manager.UndoLastActionAsync();
            trialField.SetValue(manager, true);
        }
        finally
        {
            statesGate.Release();
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() => batchTask.WaitAsync(TimeSpan.FromSeconds(10)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => groupTask.WaitAsync(TimeSpan.FromSeconds(10)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => undoTask.WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.Equal(AddonState.Enabled, asset.GetWholeState());
        Assert.Same(lastUndo, manager.GetUndoManager().PeekLastAction());
        Assert.Equal(configBefore, File.ReadAllBytes(Path.Combine(appDataPath, "config.json")));
        Assert.Equal(mountBefore, File.ReadAllBytes(noMountPath));

        trialField.SetValue(manager, false);
        await manager.ApplyAssetStatesAsync(new Dictionary<string, AddonState>
        {
            [asset.Id] = AddonState.Excluded
        });
        Assert.Equal(AddonState.Excluded, asset.GetWholeState());
    }

    private AddonManager NewTrialManager(string installPath) => new(new AddonManagerOptions
    {
        CustomWorkshopPath = workshopPath,
        CustomAppDataPath = appDataPath,
        CustomGmodInstallPath = installPath,
        CustomWorkshopCacheFilePaths = [workshopManifestPath],
        DisableCacheScan = true,
        DisableMode = DisableMode.Soft,
        ScanCacheTtl = TimeSpan.Zero
    });
}
