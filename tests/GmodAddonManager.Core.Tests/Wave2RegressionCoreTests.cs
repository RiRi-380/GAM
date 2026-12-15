using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GmodAddonManager.Core.Models;
using GmodAddonManager.Core.Services;
using Xunit;

namespace GmodAddonManager.Core.Tests;

public sealed class Wave2RegressionCoreTests : IDisposable
{
    private readonly string rootPath = Path.Combine(
        Path.GetTempPath(),
        "GAM_Wave2Core_" + Guid.NewGuid().ToString("N"));
    private readonly string workshopPath;
    private readonly string appDataPath;
    private readonly string gmodRootPath;
    private readonly string manifestPath;

    public Wave2RegressionCoreTests()
    {
        workshopPath = Path.Combine(rootPath, "steamapps", "workshop", "content", "4000");
        appDataPath = Path.Combine(rootPath, "appdata");
        gmodRootPath = Path.Combine(rootPath, "steamapps", "common", "GarrysMod");
        manifestPath = Path.Combine(rootPath, "steamapps", "workshop", "appworkshop_4000.acf");
        Directory.CreateDirectory(workshopPath);
        Directory.CreateDirectory(appDataPath);
        Directory.CreateDirectory(Path.Combine(gmodRootPath, "garrysmod", "cfg"));
        WorkshopManifestTestData.Write(rootPath, "100", "200");
    }

    [Fact]
    public async Task ApplyAssetDefaultStateAsync_RollsBackExactStateAndPreservesPriorUndoOnSaveFailure()
    {
        using var manager = CreateManager();
        await manager.InitializeAsync();

        var asset = await manager.CreateAssetAsync("MixedAsset");
        asset.AddAddon("100");
        asset.AddAddon("200");
        asset.State = AddonState.Disabled;
        await manager.SaveConfigurationImmediatelyAsync();

        // Establish a known prior Undo action so we verify it stays untouched on failure.
        manager.GetUndoManager().Clear();
        Assert.True(await manager.UpdateAssetMemoAsync(asset.Id, "prior memo"));
        var priorUndo = manager.GetUndoManager().PeekLastAction();
        Assert.NotNull(priorUndo);
        Assert.Equal(UndoActionType.AssetMemoChanged, priorUndo!.Type);

        // Seed explicit per-addon state entries in memory (e.g. legacy mixed overrides)
        // to ensure save failure restores the exact pre-call Asset state and dictionary.
        asset.AddonStates["100"] = AddonState.Enabled;
        asset.AddonStates["200"] = AddonState.Disabled;
        var configPath = Path.Combine(manager.GetManagerPath(), "config.json");
        var configBeforeFailure = await File.ReadAllTextAsync(configPath);

        // Fail cleanly before writing config.json so we prove the product itself keeps disk untouched.
        manager.BeforeConfigurationSaveForTestingAsync = () =>
            throw new IOException("Simulated pre-write configuration save failure");
        try
        {
            await Assert.ThrowsAsync<IOException>(() =>
                manager.ApplyAssetDefaultStateAsync(asset.Id, AddonState.Enabled));

            Assert.Equal(AddonState.Disabled, asset.State);
            Assert.False(asset.Enabled);
            Assert.Equal(2, asset.AddonStates.Count);
            Assert.Equal(AddonState.Enabled, asset.AddonStates["100"]);
            Assert.Equal(AddonState.Disabled, asset.AddonStates["200"]);
            Assert.Same(priorUndo, manager.GetUndoManager().PeekLastAction());
            Assert.Equal(configBeforeFailure, await File.ReadAllTextAsync(configPath));
        }
        finally
        {
            manager.BeforeConfigurationSaveForTestingAsync = null;
        }

        using var reloaded = CreateManager();
        await reloaded.InitializeAsync();
        var reloadedAsset = Assert.Single(
            reloaded.GetConfiguration().Assets,
            candidate => candidate.Id == asset.Id);
        Assert.Equal(AddonState.Disabled, reloadedAsset.State);
        Assert.Equal("prior memo", reloadedAsset.Memo);
    }

    [Fact]
    public async Task UpdateAssetGroupDetailsAsync_IsAtomicOnValidationOrSaveFailureAndUndoesInOneStep()
    {
        using var manager = CreateManager();
        await manager.InitializeAsync();

        var assetInA = await manager.CreateAssetAsync("Asset A");
        var assetInB = await manager.CreateAssetAsync("Asset B");
        var looseAsset = await manager.CreateAssetAsync("Loose Asset");
        var groupA = await manager.CreateAssetGroupAsync("Group A", [assetInA.Id]);
        var groupB = await manager.CreateAssetGroupAsync("Group B", [assetInB.Id]);
        Assert.True(await manager.UpdateAssetGroupMemoAsync(groupA.Id, "initial memo"));
        manager.GetUndoManager().Clear();

        var configPath = Path.Combine(manager.GetManagerPath(), "config.json");
        var configSnapshot = await File.ReadAllTextAsync(configPath);

        // Case 1: Membership validation fails (assetInB already belongs to Group B).
        // Name and memo must NOT partially commit in memory, on disk, or in Undo.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            manager.UpdateAssetGroupDetailsAsync(
                groupA.Id,
                "Renamed A",
                "updated memo",
                [assetInA.Id, assetInB.Id],
                Array.Empty<string>()));

        Assert.Equal("Group A", groupA.Name);
        Assert.Equal("initial memo", groupA.Memo);
        Assert.Equal(groupA.Id, assetInA.ParentGroupId);
        Assert.Equal(groupB.Id, assetInB.ParentGroupId);
        Assert.False(manager.GetUndoManager().CanUndo);
        Assert.Equal(configSnapshot, await File.ReadAllTextAsync(configPath));

        // Case 2: Persistence failure rolls back name, memo, membership, and Undo atomically
        // without touching config.json on disk.
        manager.BeforeConfigurationSaveForTestingAsync = () =>
            throw new IOException("Simulated pre-write save failure");
        try
        {
            await Assert.ThrowsAsync<IOException>(() =>
                manager.UpdateAssetGroupDetailsAsync(
                    groupA.Id,
                    "Renamed A",
                    "updated memo",
                    [assetInA.Id, looseAsset.Id],
                    Array.Empty<string>()));

            Assert.Equal("Group A", groupA.Name);
            Assert.Equal("initial memo", groupA.Memo);
            Assert.Equal(groupA.Id, assetInA.ParentGroupId);
            Assert.Null(looseAsset.ParentGroupId);
            Assert.False(manager.GetUndoManager().CanUndo);
            Assert.Equal(configSnapshot, await File.ReadAllTextAsync(configPath));
        }
        finally
        {
            manager.BeforeConfigurationSaveForTestingAsync = null;
        }

        // Case 3: Successful atomic update commits all three in one Undo step and persists to disk.
        Assert.True(await manager.UpdateAssetGroupDetailsAsync(
            groupA.Id,
            "Renamed A",
            "updated memo",
            [assetInA.Id, looseAsset.Id],
            Array.Empty<string>()));

        Assert.Equal("Renamed A", groupA.Name);
        Assert.Equal("updated memo", groupA.Memo);
        Assert.Equal(groupA.Id, assetInA.ParentGroupId);
        Assert.Equal(groupA.Id, looseAsset.ParentGroupId);
        var lastUndo = manager.GetUndoManager().PeekLastAction();
        Assert.NotNull(lastUndo);
        Assert.Equal(UndoActionType.AssetGroupDetailsUpdated, lastUndo!.Type);

        using (var reloaded = CreateManager())
        {
            await reloaded.InitializeAsync();
            var reloadedGroup = Assert.Single(
                reloaded.GetConfiguration().AssetGroups,
                candidate => candidate.Id == groupA.Id);
            var reloadedLoose = Assert.Single(
                reloaded.GetConfiguration().Assets,
                candidate => candidate.Id == looseAsset.Id);
            Assert.Equal("Renamed A", reloadedGroup.Name);
            Assert.Equal("updated memo", reloadedGroup.Memo);
            Assert.Equal(groupA.Id, reloadedLoose.ParentGroupId);
        }

        // Single Undo reverts name, memo, and membership together.
        Assert.True(await manager.UndoLastActionAsync());
        Assert.Equal("Group A", groupA.Name);
        Assert.Equal("initial memo", groupA.Memo);
        Assert.Equal(groupA.Id, assetInA.ParentGroupId);
        Assert.Null(looseAsset.ParentGroupId);
        Assert.False(manager.GetUndoManager().CanUndo);
    }

    [Fact]
    public async Task UpdateAssetGroupDetailsAsync_ConsumesSinglePassIterablesOnceAndRestoresLegacyNullMemo()
    {
        using var manager = CreateManager();
        await manager.InitializeAsync();

        var assetX = await manager.CreateAssetAsync("Asset X");
        var assetY = await manager.CreateAssetAsync("Asset Y");
        var group = await manager.CreateAssetGroupAsync("SinglePass Group", [assetX.Id]);
        manager.GetUndoManager().Clear();

        // Membership-only update with a single-pass sequence that exhausts after first iteration.
        var singlePassMembershipOnly = new SinglePassEnumerable<string>([assetX.Id, assetY.Id]);
        Assert.True(await manager.UpdateAssetGroupDetailsAsync(
            group.Id,
            group.Name,
            group.Memo,
            singlePassMembershipOnly,
            new SinglePassEnumerable<string>(Array.Empty<string>())));

        Assert.Equal(group.Id, assetX.ParentGroupId);
        Assert.Equal(group.Id, assetY.ParentGroupId);
        Assert.Equal(1, singlePassMembershipOnly.EnumerationCount);

        // Multi-field update (name + memo + membership) with single-pass sequence & legacy null memo.
        group.Memo = null!;
        var singlePassCombined = new SinglePassEnumerable<string>([assetX.Id]);
        Assert.True(await manager.UpdateAssetGroupDetailsAsync(
            group.Id,
            "SinglePass Renamed",
            "combined memo",
            singlePassCombined,
            new SinglePassEnumerable<string>(Array.Empty<string>())));

        Assert.Equal("SinglePass Renamed", group.Name);
        Assert.Equal("combined memo", group.Memo);
        Assert.Equal(group.Id, assetX.ParentGroupId);
        Assert.Null(assetY.ParentGroupId);
        Assert.Equal(1, singlePassCombined.EnumerationCount);

        // Single Undo restores name, normalized empty memo, and removed member Y.
        Assert.True(await manager.UndoLastActionAsync());
        Assert.Equal("SinglePass Group", group.Name);
        Assert.Equal(string.Empty, group.Memo);
        Assert.Equal(group.Id, assetX.ParentGroupId);
        Assert.Equal(group.Id, assetY.ParentGroupId);
    }

    [Fact]
    public async Task UpdateAssetGroupDetailsAsync_SerializesConcurrentMutationsSoRollbackDoesNotClobberOtherGroup()
    {
        using var manager = CreateManager();
        await manager.InitializeAsync();

        var groupA = await manager.CreateAssetGroupAsync("Concurrent A", Array.Empty<string>());
        var groupB = await manager.CreateAssetGroupAsync("Concurrent B", Array.Empty<string>());
        manager.GetUndoManager().Clear();

        var saveAEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSaveA = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var saveCallCount = 0;

        manager.BeforeConfigurationSaveForTestingAsync = async () =>
        {
            var call = Interlocked.Increment(ref saveCallCount);
            if (call == 1)
            {
                saveAEntered.TrySetResult(true);
                await releaseSaveA.Task;
                throw new IOException("Simulated failure on Group A save");
            }
        };

        try
        {
            // Start Group A edit and pause it inside save.
            var taskA = manager.UpdateAssetGroupDetailsAsync(
                groupA.Id,
                "Should Rollback A",
                "rollback memo",
                Array.Empty<string>(),
                Array.Empty<string>());
            await saveAEntered.Task;

            // Launch Group B edit concurrently; it must wait behind assetStatesGate,
            // NOT mutate shared configuration before Group A rolls back.
            var taskB = manager.UpdateAssetGroupMemoAsync(groupB.Id, "must survive");
            await Task.Delay(50);
            Assert.False(taskB.IsCompleted);
            Assert.Equal(string.Empty, groupB.Memo);

            // Release Group A to fail and roll back; then Group B must proceed and persist cleanly.
            releaseSaveA.SetResult(true);
            await Assert.ThrowsAsync<IOException>(() => taskA);
            Assert.True(await taskB);

            Assert.Equal("Concurrent A", groupA.Name);
            Assert.Equal(string.Empty, groupA.Memo);
            Assert.Equal("must survive", groupB.Memo);
        }
        finally
        {
            manager.BeforeConfigurationSaveForTestingAsync = null;
        }

        using var reloaded = CreateManager();
        await reloaded.InitializeAsync();
        var reloadedA = Assert.Single(
            reloaded.GetConfiguration().AssetGroups,
            candidate => candidate.Id == groupA.Id);
        var reloadedB = Assert.Single(
            reloaded.GetConfiguration().AssetGroups,
            candidate => candidate.Id == groupB.Id);
        Assert.Equal("Concurrent A", reloadedA.Name);
        Assert.Equal(string.Empty, reloadedA.Memo);
        Assert.Equal("must survive", reloadedB.Memo);
    }

    private AddonManager CreateManager()
    {
        return new AddonManager(new AddonManagerOptions
        {
            CustomWorkshopPath = workshopPath,
            CustomAppDataPath = appDataPath,
            CustomGmodInstallPath = gmodRootPath,
            CustomWorkshopCacheFilePaths = [manifestPath],
            DisableCacheScan = true,
            DisableMode = DisableMode.Soft,
            ScanCacheTtl = TimeSpan.Zero
        })
        {
            StateMatchTimeout = TimeSpan.Zero
        };
    }

    public void Dispose()
    {
        if (Directory.Exists(rootPath))
        {
            Directory.Delete(rootPath, recursive: true);
        }
    }

    private sealed class SinglePassEnumerable<T>(IReadOnlyList<T> items) : IEnumerable<T>
    {
        public int EnumerationCount { get; private set; }

        public IEnumerator<T> GetEnumerator()
        {
            EnumerationCount++;
            if (EnumerationCount > 1)
            {
                yield break;
            }

            foreach (var item in items)
            {
                yield return item;
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
