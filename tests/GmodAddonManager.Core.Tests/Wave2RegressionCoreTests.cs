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
    private static readonly TimeSpan TestWaitTimeout = TimeSpan.FromSeconds(10);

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
        var configBytesBeforeFailure = await File.ReadAllBytesAsync(configPath);

        // Fail cleanly before writing config.json so we prove the product keeps disk bytes identical.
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
            Assert.Equal(configBytesBeforeFailure, await File.ReadAllBytesAsync(configPath));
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
        var configBytesSnapshot = await File.ReadAllBytesAsync(configPath);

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
        Assert.Equal(configBytesSnapshot, await File.ReadAllBytesAsync(configPath));

        // Case 2: Persistence failure rolls back name, memo, membership, and Undo atomically
        // while keeping config.json byte-for-byte unchanged on disk.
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
            Assert.Equal(configBytesSnapshot, await File.ReadAllBytesAsync(configPath));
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
        await manager.SetMaxNestedGroupDepthAsync(2);

        var assetX = await manager.CreateAssetAsync("Asset X");
        var assetY = await manager.CreateAssetAsync("Asset Y");
        var group = await manager.CreateAssetGroupAsync("SinglePass Group", [assetX.Id]);
        var siblingGroup = await manager.CreateAssetGroupAsync("Child Candidate", Array.Empty<string>());
        manager.GetUndoManager().Clear();

        // Membership-only update with non-empty single-pass sequences for BOTH assets and child groups.
        var singlePassAssets = new SinglePassEnumerable<string>([assetX.Id, assetY.Id]);
        var singlePassChildGroups = new SinglePassEnumerable<string>([siblingGroup.Id]);
        Assert.True(await manager.UpdateAssetGroupDetailsAsync(
            group.Id,
            group.Name,
            group.Memo,
            singlePassAssets,
            singlePassChildGroups));

        Assert.Equal(group.Id, assetX.ParentGroupId);
        Assert.Equal(group.Id, assetY.ParentGroupId);
        Assert.Equal(group.Id, siblingGroup.ParentGroupId);
        Assert.Equal(1, singlePassAssets.EnumerationCount);
        Assert.Equal(1, singlePassChildGroups.EnumerationCount);

        // Multi-field update (name + memo + asset/child-group membership) with single-pass sequences & legacy null memo.
        group.Memo = null!;
        var singlePassCombinedAssets = new SinglePassEnumerable<string>([assetX.Id]);
        var singlePassCombinedChildren = new SinglePassEnumerable<string>([siblingGroup.Id]);
        Assert.True(await manager.UpdateAssetGroupDetailsAsync(
            group.Id,
            "SinglePass Renamed",
            "combined memo",
            singlePassCombinedAssets,
            singlePassCombinedChildren));

        Assert.Equal("SinglePass Renamed", group.Name);
        Assert.Equal("combined memo", group.Memo);
        Assert.Equal(group.Id, assetX.ParentGroupId);
        Assert.Null(assetY.ParentGroupId);
        Assert.Equal(group.Id, siblingGroup.ParentGroupId);
        Assert.Equal(1, singlePassCombinedAssets.EnumerationCount);
        Assert.Equal(1, singlePassCombinedChildren.EnumerationCount);

        // Single Undo restores name, normalized empty memo, and removed member Y while keeping siblingGroup nested.
        Assert.True(await manager.UndoLastActionAsync());
        Assert.Equal("SinglePass Group", group.Name);
        Assert.Equal(string.Empty, group.Memo);
        Assert.Equal(group.Id, assetX.ParentGroupId);
        Assert.Equal(group.Id, assetY.ParentGroupId);
        Assert.Equal(group.Id, siblingGroup.ParentGroupId);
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
        var observedOrder = new List<string>();

        manager.BeforeConfigurationSaveForTestingAsync = async () =>
        {
            var call = Interlocked.Increment(ref saveCallCount);
            if (call == 1)
            {
                lock (observedOrder) observedOrder.Add("A_save_started");
                saveAEntered.TrySetResult(true);
                await releaseSaveA.Task.WaitAsync(TestWaitTimeout);
                throw new IOException("Simulated failure on Group A save");
            }

            lock (observedOrder) observedOrder.Add("B_save_started");
        };

        Task<bool>? taskA = null;
        Task<bool>? taskB = null;
        try
        {
            // Start Group A edit and pause it inside save.
            taskA = manager.UpdateAssetGroupDetailsAsync(
                groupA.Id,
                "Should Rollback A",
                "rollback memo",
                Array.Empty<string>(),
                Array.Empty<string>());
            await saveAEntered.Task.WaitAsync(TestWaitTimeout);

            // Launch Group B edit concurrently; it must block at assetStatesGate before mutating Group B.
            taskB = manager.UpdateAssetGroupMemoAsync(groupB.Id, "must survive");
            Assert.False(taskB.IsCompleted);
            Assert.Equal(string.Empty, groupB.Memo);

            // Release Group A to fail and roll back; then Group B must proceed and persist cleanly.
            releaseSaveA.TrySetResult(true);
            await Assert.ThrowsAsync<IOException>(() => taskA.WaitAsync(TestWaitTimeout));
            Assert.True(await taskB.WaitAsync(TestWaitTimeout));

            Assert.Equal(["A_save_started", "B_save_started"], observedOrder);
            Assert.Equal("Concurrent A", groupA.Name);
            Assert.Equal(string.Empty, groupA.Memo);
            Assert.Equal("must survive", groupB.Memo);
        }
        finally
        {
            releaseSaveA.TrySetResult(true);
            if (taskA != null)
            {
                try { await taskA.WaitAsync(TestWaitTimeout); } catch { }
            }
            if (taskB != null)
            {
                try { await taskB.WaitAsync(TestWaitTimeout); } catch { }
            }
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

    [Fact]
    public async Task UpdateAssetGroupDetailsAsync_RollbackDoesNotResurrectConcurrentlyDeletedAsset()
    {
        using var manager = CreateManager();
        await manager.InitializeAsync();

        var groupA = await manager.CreateAssetGroupAsync("Group A", Array.Empty<string>());
        var unrelatedAsset = await manager.CreateAssetAsync("Unrelated Asset");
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
                await releaseSaveA.Task.WaitAsync(TestWaitTimeout);
                throw new IOException("Simulated failure on Group A save");
            }
        };

        Task<bool>? taskGroupEdit = null;
        Task<bool>? taskDeleteAsset = null;
        try
        {
            taskGroupEdit = manager.UpdateAssetGroupDetailsAsync(
                groupA.Id,
                "Rolled Back Group A",
                "rolled back memo",
                Array.Empty<string>(),
                Array.Empty<string>());
            await saveAEntered.Task.WaitAsync(TestWaitTimeout);

            // Launch unrelated DeleteAssetAsync concurrently while Group A is inside save.
            taskDeleteAsset = manager.DeleteAssetAsync(unrelatedAsset.Id);
            Assert.False(taskDeleteAsset.IsCompleted);
            Assert.Contains(manager.GetConfiguration().Assets, a => a.Id == unrelatedAsset.Id);

            // Fail & roll back Group A; DeleteAssetAsync must then succeed without resurrection.
            releaseSaveA.TrySetResult(true);
            await Assert.ThrowsAsync<IOException>(() => taskGroupEdit.WaitAsync(TestWaitTimeout));
            Assert.True(await taskDeleteAsset.WaitAsync(TestWaitTimeout));

            Assert.Equal("Group A", groupA.Name);
            Assert.Equal(string.Empty, groupA.Memo);
            Assert.DoesNotContain(manager.GetConfiguration().Assets, a => a.Id == unrelatedAsset.Id);
            var topUndo = manager.GetUndoManager().PeekLastAction();
            Assert.NotNull(topUndo);
            Assert.Equal(UndoActionType.AssetDeleted, topUndo!.Type);
            Assert.Equal(unrelatedAsset.Id, topUndo.AssetId);
        }
        finally
        {
            releaseSaveA.TrySetResult(true);
            if (taskGroupEdit != null)
            {
                try { await taskGroupEdit.WaitAsync(TestWaitTimeout); } catch { }
            }
            if (taskDeleteAsset != null)
            {
                try { await taskDeleteAsset.WaitAsync(TestWaitTimeout); } catch { }
            }
            manager.BeforeConfigurationSaveForTestingAsync = null;
        }

        using var reloaded = CreateManager();
        await reloaded.InitializeAsync();
        Assert.DoesNotContain(reloaded.GetConfiguration().Assets, a => a.Id == unrelatedAsset.Id);
        var reloadedGroup = Assert.Single(
            reloaded.GetConfiguration().AssetGroups,
            candidate => candidate.Id == groupA.Id);
        Assert.Equal("Group A", reloadedGroup.Name);
        Assert.Equal(string.Empty, reloadedGroup.Memo);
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
