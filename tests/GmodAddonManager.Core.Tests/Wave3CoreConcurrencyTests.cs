using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GmodAddonManager.Core.Models;
using GmodAddonManager.Core.Services;
using Xunit;

namespace GmodAddonManager.Core.Tests;

public sealed class Wave3CoreConcurrencyTests : IDisposable
{
    private static readonly TimeSpan TestWaitTimeout = TimeSpan.FromSeconds(10);

    private readonly string rootPath = Path.Combine(
        Path.GetTempPath(),
        "GAM_Wave3Core_" + Guid.NewGuid().ToString("N"));
    private readonly string workshopPath;
    private readonly string appDataPath;
    private readonly string gmodRootPath;
    private readonly string manifestPath;

    public Wave3CoreConcurrencyTests()
    {
        workshopPath = Path.Combine(rootPath, "steamapps", "workshop", "content", "4000");
        appDataPath = Path.Combine(rootPath, "appdata");
        gmodRootPath = Path.Combine(rootPath, "steamapps", "common", "GarrysMod");
        Directory.CreateDirectory(workshopPath);
        Directory.CreateDirectory(appDataPath);
        Directory.CreateDirectory(Path.Combine(gmodRootPath, "garrysmod", "cfg"));
        manifestPath = WorkshopManifestTestData.Write(
            Path.Combine(rootPath, "steamapps", "workshop"),
            "100",
            "200");
    }

    [Fact]
    public async Task SyncCreateAsset_SerializesBehindFailingGroupRenameAndRejectsRestoredDuplicateName()
    {
        using var manager = CreateManager();
        await manager.InitializeAsync();

        var groupA = await manager.CreateAssetGroupAsync("Shared Name", Array.Empty<string>());
        manager.GetUndoManager().Clear();

        var saveEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSave = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        manager.BeforeConfigurationSaveForTestingAsync = async () =>
        {
            saveEntered.TrySetResult(true);
            await releaseSave.Task.WaitAsync(TestWaitTimeout);
            throw new IOException("Simulated save failure during group rename");
        };

        Task<bool>? groupRenameTask = null;
        Task? syncCreateTask = null;
        try
        {
            groupRenameTask = manager.UpdateAssetGroupDetailsAsync(
                groupA.Id,
                "Temporarily Renamed",
                "temp memo",
                Array.Empty<string>(),
                Array.Empty<string>());
            await saveEntered.Task.WaitAsync(TestWaitTimeout);

            var createEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            syncCreateTask = Task.Run(() =>
            {
                createEntered.TrySetResult(true);
                manager.CreateAsset("Shared Name");
            });
            await createEntered.Task.WaitAsync(TestWaitTimeout);

            // Fail and roll back group rename; sync CreateAsset must then observe restored "Shared Name" and reject it.
            releaseSave.TrySetResult(true);
            await Assert.ThrowsAsync<IOException>(() => groupRenameTask.WaitAsync(TestWaitTimeout));
            await Assert.ThrowsAsync<InvalidOperationException>(() => syncCreateTask.WaitAsync(TestWaitTimeout));

            Assert.Equal("Shared Name", groupA.Name);
            Assert.Equal(string.Empty, groupA.Memo);
            Assert.DoesNotContain(
                manager.GetConfiguration().Assets,
                a => string.Equals(a.Name, "Shared Name", StringComparison.OrdinalIgnoreCase));
            Assert.False(manager.GetUndoManager().CanUndo);
        }
        finally
        {
            releaseSave.TrySetResult(true);
            if (groupRenameTask != null)
            {
                try { await groupRenameTask.WaitAsync(TestWaitTimeout); } catch { }
            }
            if (syncCreateTask != null)
            {
                try { await syncCreateTask.WaitAsync(TestWaitTimeout); } catch { }
            }
            manager.BeforeConfigurationSaveForTestingAsync = null;
        }
    }

    [Fact]
    public async Task AddAddonsToAssetBatchAsync_SerializesBehindFailingGroupEditAndSurvivesOnDisk()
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
            if (Interlocked.Increment(ref saveCallCount) == 1)
            {
                saveAEntered.TrySetResult(true);
                await releaseSaveA.Task.WaitAsync(TestWaitTimeout);
                throw new IOException("Simulated Group A save failure");
            }
        };

        Task<bool>? taskGroupEdit = null;
        Task<IReadOnlyList<string>>? taskBatchAdd = null;
        try
        {
            taskGroupEdit = manager.UpdateAssetGroupDetailsAsync(
                groupA.Id,
                "Rolled Back Name",
                "rolled back memo",
                Array.Empty<string>(),
                Array.Empty<string>());
            await saveAEntered.Task.WaitAsync(TestWaitTimeout);

            taskBatchAdd = manager.AddAddonsToAssetBatchAsync(
                unrelatedAsset.Id,
                new List<string> { "100", "200" });
            Assert.False(taskBatchAdd.IsCompleted);
            Assert.Empty(unrelatedAsset.Addons);

            releaseSaveA.TrySetResult(true);
            await Assert.ThrowsAsync<IOException>(() => taskGroupEdit.WaitAsync(TestWaitTimeout));
            var added = await taskBatchAdd.WaitAsync(TestWaitTimeout);

            Assert.Equal(["100", "200"], added);
            Assert.Equal("Group A", groupA.Name);
            Assert.Equal(string.Empty, groupA.Memo);
            Assert.Contains("100", unrelatedAsset.Addons);
            Assert.Contains("200", unrelatedAsset.Addons);
            var history = manager.GetUndoManager().GetHistory(10);
            Assert.Single(history);
            Assert.Equal(UndoActionType.AddonAddedToAsset, history[0].Type);
            Assert.Equal(unrelatedAsset.Id, history[0].AssetId);
        }
        finally
        {
            releaseSaveA.TrySetResult(true);
            if (taskGroupEdit != null)
            {
                try { await taskGroupEdit.WaitAsync(TestWaitTimeout); } catch { }
            }
            if (taskBatchAdd != null)
            {
                try { await taskBatchAdd.WaitAsync(TestWaitTimeout); } catch { }
            }
            manager.BeforeConfigurationSaveForTestingAsync = null;
        }

        using var reloaded = CreateManager();
        await reloaded.InitializeAsync();
        var reloadedAsset = Assert.Single(
            reloaded.GetConfiguration().Assets,
            a => a.Id == unrelatedAsset.Id);
        var reloadedGroup = Assert.Single(
            reloaded.GetConfiguration().AssetGroups,
            g => g.Id == groupA.Id);
        Assert.Contains("100", reloadedAsset.Addons);
        Assert.Contains("200", reloadedAsset.Addons);
        Assert.Equal("Group A", reloadedGroup.Name);
        Assert.Equal(string.Empty, reloadedGroup.Memo);
    }

    [Fact]
    public async Task ApplyAssetEditAsync_RecordsUndoOnlyAfterSaveAndPreservesPriorUndoOnFailure()
    {
        using var manager = CreateManager();
        await manager.InitializeAsync();

        var asset = await manager.CreateAssetAsync("Original Name");
        manager.GetUndoManager().Clear();
        Assert.True(await manager.UpdateAssetMemoAsync(asset.Id, "prior memo"));
        var priorUndo = manager.GetUndoManager().PeekLastAction();
        Assert.NotNull(priorUndo);

        var configPath = Path.Combine(manager.GetManagerPath(), "config.json");
        var bytesBefore = await File.ReadAllBytesAsync(configPath);

        manager.BeforeConfigurationSaveForTestingAsync = () =>
            throw new IOException("Simulated pre-write save failure");
        try
        {
            await Assert.ThrowsAsync<IOException>(() =>
                manager.ApplyAssetEditAsync(
                    asset.Id,
                    "Failed Rename",
                    sourceImagePath: null,
                    crop: null,
                    removeImage: false));

            Assert.Equal("Original Name", asset.Name);
            Assert.Same(priorUndo, manager.GetUndoManager().PeekLastAction());
            Assert.Equal(bytesBefore, await File.ReadAllBytesAsync(configPath));
        }
        finally
        {
            manager.BeforeConfigurationSaveForTestingAsync = null;
        }
    }

    [Fact]
    public async Task ResetManagerAsync_SerializesCleanlyWithConcurrentGroupEditWithoutDeadlock()
    {
        using var manager = CreateManager();
        await manager.InitializeAsync();

        var groupA = await manager.CreateAssetGroupAsync("Pre-Reset Group", Array.Empty<string>());
        await manager.CreateAssetAsync("Pre-Reset Asset");

        var saveAEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSaveA = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var saveCallCount = 0;

        manager.BeforeConfigurationSaveForTestingAsync = async () =>
        {
            if (Interlocked.Increment(ref saveCallCount) == 1)
            {
                saveAEntered.TrySetResult(true);
                await releaseSaveA.Task.WaitAsync(TestWaitTimeout);
            }
        };

        Task<bool>? taskGroupEdit = null;
        Task? taskReset = null;
        try
        {
            taskGroupEdit = manager.UpdateAssetGroupDetailsAsync(
                groupA.Id,
                "Before Reset",
                "memo",
                Array.Empty<string>(),
                Array.Empty<string>());
            await saveAEntered.Task.WaitAsync(TestWaitTimeout);

            taskReset = manager.ResetManagerAsync();
            Assert.False(taskReset.IsCompleted);
            Assert.Contains(manager.GetConfiguration().AssetGroups, g => g.Id == groupA.Id);

            releaseSaveA.TrySetResult(true);
            Assert.True(await taskGroupEdit.WaitAsync(TestWaitTimeout));
            await taskReset.WaitAsync(TestWaitTimeout);

            Assert.Empty(manager.GetConfiguration().AssetGroups);
            Assert.All(manager.GetConfiguration().Assets, asset => Assert.True(asset.IsSystem));
            Assert.False(manager.GetUndoManager().CanUndo);
        }
        finally
        {
            releaseSaveA.TrySetResult(true);
            if (taskGroupEdit != null)
            {
                try { await taskGroupEdit.WaitAsync(TestWaitTimeout); } catch { }
            }
            if (taskReset != null)
            {
                try { await taskReset.WaitAsync(TestWaitTimeout); } catch { }
            }
            manager.BeforeConfigurationSaveForTestingAsync = null;
        }

        using var reloaded = CreateManager();
        await reloaded.InitializeAsync();
        Assert.Empty(reloaded.GetConfiguration().AssetGroups);
        Assert.All(reloaded.GetConfiguration().Assets, asset => Assert.True(asset.IsSystem));
    }

    [Fact]
    public async Task RuntimeJournalFinalizationSaveFailure_DoesNotEraseConcurrentAssetCreation()
    {
        using var manager = CreateManager();
        await manager.InitializeAsync();

        var sourceAsset = await manager.CreateAssetAsync("Source Asset");
        await manager.AddAddonsToAssetBatchAsync(sourceAsset.Id, ["100"]);
        sourceAsset.SetWholeState(AddonState.Enabled);
        manager.GetConfiguration().Assets
            .Single(a => a.Id == SystemAssetDefinitions.SubscribeId)
            .SetWholeState(AddonState.Disabled);
        await manager.SaveConfigurationImmediatelyAsync();
        // Force an actual runtime state difference so UpdateAddonStatesAsync performs a journaled write.
        new GmodAddonStateStore(gmodRootPath).WriteDisabledIds(["100"]);
        manager.GetUndoManager().Clear();

        var failFinalJournalSave = false;
        Asset? concurrentlyCreatedAsset = null;

        // During runtime write observation (after journal intent save, before final journal save),
        // create another Asset via Level-1 public writer and then fail the final journal save.
        manager.RuntimeWriteObserver = _ =>
        {
            concurrentlyCreatedAsset = manager.CreateAssetAsync("Concurrent Survivor").GetAwaiter().GetResult();
            failFinalJournalSave = true;
        };
        manager.BeforeConfigurationSaveForTestingAsync = () =>
        {
            if (failFinalJournalSave)
            {
                failFinalJournalSave = false;
                throw new IOException("Simulated final attribution journal save failure");
            }
            return Task.CompletedTask;
        };

        try
        {
            await manager.UpdateAddonStatesAsync();

            Assert.NotNull(concurrentlyCreatedAsset);
            // Blocker 1 regression assertion: journal finalization rollback must NOT replace configuration
            // or wipe out concurrentlyCreatedAsset from live memory!
            Assert.Contains(
                manager.GetConfiguration().Assets,
                a => a.Id == concurrentlyCreatedAsset!.Id && a.Name == "Concurrent Survivor");
            Assert.NotNull(manager.GetConfiguration().PendingGamRuntimeWrite);
        }
        finally
        {
            failFinalJournalSave = false;
            manager.RuntimeWriteObserver = null;
            manager.BeforeConfigurationSaveForTestingAsync = null;
        }

        using var reloaded = CreateManager();
        await reloaded.InitializeAsync();
        Assert.Contains(
            reloaded.GetConfiguration().Assets,
            a => a.Id == concurrentlyCreatedAsset!.Id && a.Name == "Concurrent Survivor");
    }

    [Fact]
    public async Task DeferredQueueCallbackReenteringCreateAsset_DoesNotDeadlockWithConcurrentReset()
    {
        using var manager = CreateManager();
        await manager.InitializeAsync();

        var asset = await manager.CreateAssetAsync("Pre-Reset Asset");
        await manager.AddAddonsToAssetBatchAsync(asset.Id, ["100"]);
        manager.GmodRunningProvider = () => true;

        var callbackEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCallback = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackCount = 0;

        manager.QueueRuntimeApplyProvider = () =>
        {
            if (Interlocked.Increment(ref callbackCount) == 1)
            {
                callbackEntered.TrySetResult(true);
                releaseCallback.Task.WaitAsync(TestWaitTimeout).GetAwaiter().GetResult();
                // Re-enter Level-1 CreateAsset synchronously from inside QueueRuntimeApplyProvider!
                manager.CreateAsset("Created From Queue Callback");
            }
        };

        Task? applyTask = null;
        Task? resetTask = null;
        try
        {
            // Run on ThreadPool so synchronous QueueRuntimeApplyProvider pause doesn't block this test thread.
            applyTask = Task.Run(() => manager.ApplyAssetDefaultStateAsync(asset.Id, AddonState.Excluded));
            await callbackEntered.Task.WaitAsync(TestWaitTimeout);

            // Start ResetManagerAsync concurrently while QueueRuntimeApplyProvider is paused.
            // If QueueRuntimeApplyProvider held L2, Reset (taking L1->L2) + Callback (taking L1) would deadlock!
            resetTask = manager.ResetManagerAsync();
            await resetTask.WaitAsync(TestWaitTimeout);

            releaseCallback.TrySetResult(true);
            await applyTask.WaitAsync(TestWaitTimeout);

            Assert.Contains(
                manager.GetConfiguration().Assets,
                a => a.Name == "Created From Queue Callback");
        }
        finally
        {
            releaseCallback.TrySetResult(true);
            manager.QueueRuntimeApplyProvider = null;
            if (applyTask != null)
            {
                try { await applyTask.WaitAsync(TestWaitTimeout); } catch { }
            }
            if (resetTask != null)
            {
                try { await resetTask.WaitAsync(TestWaitTimeout); } catch { }
            }
        }
    }

    [Fact]
    public async Task ThrowingProgressCallback_DoesNotCorruptBatchAddOrRemoveTransactions()
    {
        using var manager = CreateManager();
        await manager.InitializeAsync();

        var asset = await manager.CreateAssetAsync("Batch Asset");
        manager.GetUndoManager().Clear();
        var throwingProgress = new SynchronousThrowingProgress();

        // Progress runs strictly AFTER commit & lock release, so add succeeds durably before callback throws
        // (and never leaves partial membership or holds assetStatesGate during callback).
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            manager.AddAddonsToAssetBatchAsync(asset.Id, ["100", "200"], progress: throwingProgress));

        Assert.Contains("100", asset.Addons);
        Assert.Contains("200", asset.Addons);
        Assert.True(manager.GetUndoManager().CanUndo);

        // Verify gate was released by immediately executing another gated operation.
        await manager.UpdateAssetMemoAsync(asset.Id, "gate still free");
        Assert.Equal("gate still free", asset.Memo);
    }

    [Fact]
    public async Task WorkshopScan_SaveFailureRollsBackInMemoryMetadataAndAssetPruning()
    {
        using var manager = CreateManager();
        await manager.InitializeAsync();

        var asset = await manager.CreateAssetAsync("Scan Asset");
        await manager.AddAddonsToAssetBatchAsync(asset.Id, ["100", "200"]);
        manager.GetConfiguration().RetainMissingAssetReferences = false;
        await manager.SaveConfigurationImmediatelyAsync();
        // Unsubscribe "200" from manifest so FinalizeWorkshopInventoryAsync attempts to prune it and save.
        WorkshopManifestTestData.Write(Path.GetDirectoryName(manifestPath)!, "100");
        manager.InvalidateWorkshopScanCache();

        manager.BeforeConfigurationSaveForTestingAsync = () =>
            throw new IOException("Simulated scan save failure");
        try
        {
            await Assert.ThrowsAsync<IOException>(() => manager.ScanWorkshopFolderAsync());

            // Blocker 3 regression assertion: failed save in FinalizeWorkshopInventoryAsync must roll back RAM!
            var liveAsset = Assert.Single(manager.GetConfiguration().Assets, a => a.Id == asset.Id);
            Assert.Contains("100", liveAsset.Addons);
            Assert.Contains("200", liveAsset.Addons);
        }
        finally
        {
            manager.BeforeConfigurationSaveForTestingAsync = null;
        }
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
            StateMatchTimeout = TimeSpan.Zero,
            GmodRunningProvider = () => false
        };
    }

    public void Dispose()
    {
        if (Directory.Exists(rootPath))
        {
            Directory.Delete(rootPath, recursive: true);
        }
    }

    private sealed class SynchronousThrowingProgress : IProgress<(int current, int total)>
    {
        public void Report((int current, int total) value)
        {
            throw new InvalidOperationException("Simulated synchronous progress callback failure");
        }
    }
}
