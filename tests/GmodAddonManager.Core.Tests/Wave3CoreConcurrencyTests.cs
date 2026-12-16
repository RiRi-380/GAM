using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using GmodAddonManager.Core.Models;
using GmodAddonManager.Core.Services;
using Newtonsoft.Json;
using Xunit;

namespace GmodAddonManager.Core.Tests;

public sealed class Wave3CoreConcurrencyTests : IDisposable
{
    private static readonly TimeSpan TestWaitTimeout = TimeSpan.FromSeconds(10);

    // Valid 1x1 RGBA PNGs (two distinct colors for replacement verification).
    private static readonly byte[] RedPng1x1 = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");
    private static readonly byte[] BluePng1x1 = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPj/HwADBwIAMCbHYQAAAABJRU5ErkJggg==");

    private readonly string rootPath = Path.Combine(
        Path.GetTempPath(),
        "GAM_Wave3Core_" + Guid.NewGuid().ToString("N"));
    private readonly string workshopPath;
    private readonly string appDataPath;
    private readonly string gmodRootPath;
    private readonly string gmodCachePath;
    private readonly string manifestPath;

    public Wave3CoreConcurrencyTests()
    {
        workshopPath = Path.Combine(rootPath, "steamapps", "workshop", "content", "4000");
        appDataPath = Path.Combine(rootPath, "appdata");
        gmodRootPath = Path.Combine(rootPath, "steamapps", "common", "GarrysMod");
        gmodCachePath = Path.Combine(rootPath, "gmod-cache");
        Directory.CreateDirectory(workshopPath);
        Directory.CreateDirectory(appDataPath);
        Directory.CreateDirectory(Path.Combine(gmodRootPath, "garrysmod", "cfg"));
        Directory.CreateDirectory(gmodCachePath);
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
    public async Task ProvisionalGroupRename_DoesNotLeakToDiskViaConcurrentRuntimeSave()
    {
        using var manager = CreateManager();
        await manager.InitializeAsync();

        var group = await manager.CreateAssetGroupAsync("Old Name", Array.Empty<string>());
        var asset = await manager.CreateAssetAsync("Runtime Trigger Asset");
        await manager.AddAddonsToAssetBatchAsync(asset.Id, ["100"]);
        asset.SetWholeState(AddonState.Enabled);
        manager.GetConfiguration().Assets
            .Single(a => a.Id == SystemAssetDefinitions.SubscribeId)
            .SetWholeState(AddonState.Disabled);
        await manager.SaveConfigurationImmediatelyAsync();
        new GmodAddonStateStore(gmodRootPath).WriteDisabledIds(["100"]);
        manager.GetUndoManager().Clear();

        var runtimeSavePaused = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRuntimeSave = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var groupSaveEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseGroupSaveToFail = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var saveCount = 0;

        // Save 1: A (UpdateAddonStatesAsync) initial pre-apply SaveConfigurationImmediatelyAsync holds L2+L3.
        // While A is paused before taking its snapshot, B (UpdateAssetGroupDetailsAsync) takes L1,
        // mutates group.Name Old -> Provisional New in live RAM, and queues for L3.
        // A then snapshots and writes disk; B enters L3 next, where we inspect disk right after A's write
        // and then fail B so B rolls back in RAM without writing disk.
        manager.BeforeConfigurationSaveForTestingAsync = async () =>
        {
            var current = Interlocked.Increment(ref saveCount);
            if (current == 1)
            {
                runtimeSavePaused.TrySetResult(true);
                await releaseRuntimeSave.Task.WaitAsync(TestWaitTimeout);
            }
            else if (current == 2)
            {
                groupSaveEntered.TrySetResult(true);
                await releaseGroupSaveToFail.Task.WaitAsync(TestWaitTimeout);
                throw new IOException("Simulated B save failure after A wrote disk");
            }
        };

        Task? runtimeTask = null;
        Task<bool>? groupEditTask = null;
        var configPath = Path.Combine(manager.GetManagerPath(), "config.json");
        try
        {
            runtimeTask = manager.UpdateAddonStatesAsync();
            await runtimeSavePaused.Task.WaitAsync(TestWaitTimeout);

            groupEditTask = manager.UpdateAssetGroupDetailsAsync(
                group.Id,
                "Provisional New Name",
                "provisional memo",
                Array.Empty<string>(),
                Array.Empty<string>());

            // Wait deterministically until B has mutated live RAM under L1 and is blocked waiting for L3.
            var deadline = DateTime.UtcNow + TestWaitTimeout;
            while (!string.Equals(group.Name, "Provisional New Name", StringComparison.Ordinal))
            {
                Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for provisional RAM mutation.");
                await Task.Delay(5);
            }

            // Release A to snapshot and atomically write config.json while B's provisional name is in live RAM.
            releaseRuntimeSave.TrySetResult(true);
            await groupSaveEntered.Task.WaitAsync(TestWaitTimeout);

            // Assert disk IMMEDIATELY after A's write (before B rolls back): must NOT contain provisional name!
            var diskAfterRuntimeWrite = JsonConvert.DeserializeObject<Configuration>(
                await File.ReadAllTextAsync(configPath))!;
            var groupOnDiskAfterA = Assert.Single(diskAfterRuntimeWrite.AssetGroups, g => g.Id == group.Id);
            Assert.Equal("Old Name", groupOnDiskAfterA.Name);
            Assert.Equal(string.Empty, groupOnDiskAfterA.Memo);

            // Now fail B's save so B rolls back RAM without saving.
            releaseGroupSaveToFail.TrySetResult(true);
            await Assert.ThrowsAsync<IOException>(() => groupEditTask.WaitAsync(TestWaitTimeout));
            await runtimeTask.WaitAsync(TestWaitTimeout);

            // Assert RAM, Undo, disk, and fresh reload all remain "Old Name".
            Assert.Equal("Old Name", group.Name);
            Assert.Equal(string.Empty, group.Memo);
            Assert.False(manager.GetUndoManager().CanUndo);

            var diskAfterRollback = JsonConvert.DeserializeObject<Configuration>(
                await File.ReadAllTextAsync(configPath))!;
            var groupOnDiskAfterB = Assert.Single(diskAfterRollback.AssetGroups, g => g.Id == group.Id);
            Assert.Equal("Old Name", groupOnDiskAfterB.Name);
            Assert.Equal(string.Empty, groupOnDiskAfterB.Memo);
        }
        finally
        {
            releaseRuntimeSave.TrySetResult(true);
            releaseGroupSaveToFail.TrySetResult(true);
            manager.BeforeConfigurationSaveForTestingAsync = null;
            if (groupEditTask != null)
            {
                try { await groupEditTask.WaitAsync(TestWaitTimeout); } catch { }
            }
            if (runtimeTask != null)
            {
                try { await runtimeTask.WaitAsync(TestWaitTimeout); } catch { }
            }
        }

        using var reloaded = CreateManager();
        await reloaded.InitializeAsync();
        var reloadedGroup = Assert.Single(reloaded.GetConfiguration().AssetGroups, g => g.Id == group.Id);
        Assert.Equal("Old Name", reloadedGroup.Name);
        Assert.Equal(string.Empty, reloadedGroup.Memo);
    }

    [Fact]
    public async Task ApplyAssetEditAsync_RecordsUndoOnlyAfterSaveAndRestoresImagesOnFailureAndSurvivesPostCommitInfoThrow()
    {
        var infoThrowTrigger = false;
        var errorHandler = new ConfigurableErrorHandler
        {
            OnHandleInfo = (msg, _) =>
            {
                if (infoThrowTrigger &&
                    msg.Contains("Configuration saved successfully (atomic)", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("Simulated post-commit HandleInfo sink failure");
                }
            },
            OnHandleWarning = (_, _) =>
            {
                if (infoThrowTrigger)
                {
                    throw new InvalidOperationException("Simulated warning sink failure");
                }
            }
        };

        using var manager = CreateManager(errorHandler);
        await manager.InitializeAsync();

        var asset = await manager.CreateAssetAsync("Original Name");
        var sourceRed = Path.Combine(rootPath, "red.png");
        var sourceBlue = Path.Combine(rootPath, "blue.png");
        await File.WriteAllBytesAsync(sourceRed, RedPng1x1);
        await File.WriteAllBytesAsync(sourceBlue, BluePng1x1);

        // First attach an initial image so we can verify both image replacement failure rollback AND post-commit info throw.
        Assert.True(await manager.ApplyAssetEditAsync(
            asset.Id,
            "Original Name",
            sourceImagePath: sourceRed,
            crop: null,
            removeImage: false));
        var initialImagePath = manager.ResolveAssetImagePath(asset);
        Assert.NotNull(initialImagePath);
        Assert.True(File.Exists(initialImagePath));
        var initialImageBytes = await File.ReadAllBytesAsync(initialImagePath!);

        manager.GetUndoManager().Clear();
        Assert.True(await manager.UpdateAssetMemoAsync(asset.Id, "prior memo"));
        var priorUndo = manager.GetUndoManager().PeekLastAction();
        Assert.NotNull(priorUndo);

        var configPath = Path.Combine(manager.GetManagerPath(), "config.json");
        var bytesBefore = await File.ReadAllBytesAsync(configPath);

        // Part 1: Pre-write save failure during image replacement must restore original image bytes, name, disk, and prior Undo.
        manager.BeforeConfigurationSaveForTestingAsync = () =>
            throw new IOException("Simulated pre-write save failure");
        try
        {
            await Assert.ThrowsAsync<IOException>(() =>
                manager.ApplyAssetEditAsync(
                    asset.Id,
                    "Failed Rename",
                    sourceImagePath: sourceBlue,
                    crop: null,
                    removeImage: false));

            Assert.Equal("Original Name", asset.Name);
            Assert.Same(priorUndo, manager.GetUndoManager().PeekLastAction());
            Assert.Equal(bytesBefore, await File.ReadAllBytesAsync(configPath));
            Assert.True(File.Exists(initialImagePath));
            Assert.Equal(initialImageBytes, await File.ReadAllBytesAsync(initialImagePath!));
        }
        finally
        {
            manager.BeforeConfigurationSaveForTestingAsync = null;
        }

        // Part 2 (N6): Post-commit HandleInfo throwing AFTER atomic replace during image replacement must NOT roll back.
        infoThrowTrigger = true;
        try
        {
            Assert.True(await manager.ApplyAssetEditAsync(
                asset.Id,
                "Committed With Blue",
                sourceImagePath: sourceBlue,
                crop: null,
                removeImage: false));

            Assert.Equal("Committed With Blue", asset.Name);
            var replacedPath = manager.ResolveAssetImagePath(asset);
            Assert.NotNull(replacedPath);
            Assert.True(File.Exists(replacedPath));
            var replacedBytes = await File.ReadAllBytesAsync(replacedPath!);
            Assert.NotEqual(initialImageBytes, replacedBytes);
            Assert.Equal(UndoActionType.AssetEdited, manager.GetUndoManager().PeekLastAction()!.Type);

            // Reload mid-sequence to prove the committed image replacement itself survived the throwing info sink on disk.
            using (var reloadedMid = CreateManager())
            {
                await reloadedMid.InitializeAsync();
                var midAsset = Assert.Single(reloadedMid.GetConfiguration().Assets, a => a.Id == asset.Id);
                Assert.Equal("Committed With Blue", midAsset.Name);
                Assert.NotNull(midAsset.ImagePath);
                var midImagePath = reloadedMid.ResolveAssetImagePath(midAsset);
                Assert.NotNull(midImagePath);
                Assert.Equal(replacedBytes, await File.ReadAllBytesAsync(midImagePath!));
            }

            // Part 3 (N6): Post-commit HandleInfo throwing AFTER atomic replace during image removal must NOT restore removed image.
            Assert.True(await manager.ApplyAssetEditAsync(
                asset.Id,
                "Committed Without Image",
                sourceImagePath: null,
                crop: null,
                removeImage: true));

            Assert.Equal("Committed Without Image", asset.Name);
            Assert.Null(asset.ImagePath);
            Assert.False(File.Exists(replacedPath));
        }
        finally
        {
            infoThrowTrigger = false;
        }

        using var reloaded = CreateManager();
        await reloaded.InitializeAsync();
        var reloadedAsset = Assert.Single(reloaded.GetConfiguration().Assets, a => a.Id == asset.Id);
        Assert.Equal("Committed Without Image", reloadedAsset.Name);
        Assert.Null(reloadedAsset.ImagePath);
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
        new GmodAddonStateStore(gmodRootPath).WriteDisabledIds(["100"]);
        manager.GetUndoManager().Clear();

        var runtimeWriteReached = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finalizeSavePaused = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFinalizeFailure = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pendingIntentIdAtWrite = string.Empty;
        var seenRuntimeWrite = false;

        // Non-blocking observer: record pending intent ID and signal an independent concurrent L1 task.
        manager.RuntimeWriteObserver = _ =>
        {
            pendingIntentIdAtWrite = manager.GetConfiguration().PendingGamRuntimeWrite?.OperationId ?? string.Empty;
            seenRuntimeWrite = true;
            runtimeWriteReached.TrySetResult(true);
        };
        manager.BeforeConfigurationSaveForTestingAsync = async () =>
        {
            if (seenRuntimeWrite)
            {
                seenRuntimeWrite = false;
                finalizeSavePaused.TrySetResult(true);
                await releaseFinalizeFailure.Task.WaitAsync(TestWaitTimeout);
                throw new IOException("Simulated final attribution journal save failure");
            }
        };

        Task? runtimeTask = null;
        Asset? concurrentlyCreatedAsset = null;
        try
        {
            runtimeTask = manager.UpdateAddonStatesAsync();
            await finalizeSavePaused.Task.WaitAsync(TestWaitTimeout);
            Assert.False(string.IsNullOrWhiteSpace(pendingIntentIdAtWrite));

            // Fail finalization save first, then confirm concurrent L1 creation works cleanly and survives alongside journal rollback.
            // Better yet, run concurrent L1 creation while finalize save fails so L1 save commits right after L3 releases.
            var concurrentCreateTask = manager.CreateAssetAsync("Concurrent Survivor");
            releaseFinalizeFailure.TrySetResult(true);
            await runtimeTask.WaitAsync(TestWaitTimeout);
            concurrentlyCreatedAsset = await concurrentCreateTask.WaitAsync(TestWaitTimeout);

            Assert.NotNull(concurrentlyCreatedAsset);
            Assert.Contains(
                manager.GetConfiguration().Assets,
                a => a.Id == concurrentlyCreatedAsset!.Id && a.Name == "Concurrent Survivor");
            Assert.NotNull(manager.GetConfiguration().PendingGamRuntimeWrite);
            Assert.Equal(pendingIntentIdAtWrite, manager.GetConfiguration().PendingGamRuntimeWrite!.OperationId);
        }
        finally
        {
            releaseFinalizeFailure.TrySetResult(true);
            manager.RuntimeWriteObserver = null;
            manager.BeforeConfigurationSaveForTestingAsync = null;
            if (runtimeTask != null)
            {
                try { await runtimeTask.WaitAsync(TestWaitTimeout); } catch { }
            }
        }

        var configPath = Path.Combine(manager.GetManagerPath(), "config.json");
        var onDiskConfig = JsonConvert.DeserializeObject<Configuration>(
            await File.ReadAllTextAsync(configPath))!;
        Assert.Contains(
            onDiskConfig.Assets,
            a => a.Id == concurrentlyCreatedAsset!.Id && a.Name == "Concurrent Survivor");
        Assert.NotNull(onDiskConfig.PendingGamRuntimeWrite);
        Assert.Equal(pendingIntentIdAtWrite, onDiskConfig.PendingGamRuntimeWrite!.OperationId);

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
                manager.CreateAsset("Created From Queue Callback");
            }
        };

        Task? applyTask = null;
        Task? resetTask = null;
        try
        {
            applyTask = Task.Run(() => manager.ApplyAssetDefaultStateAsync(asset.Id, AddonState.Excluded));
            await callbackEntered.Task.WaitAsync(TestWaitTimeout);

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
    public async Task SynchronousRuntimeIProgressCallbackReenteringCreateAsset_DoesNotDeadlockWithConcurrentReset()
    {
        using var manager = CreateManager();
        await manager.InitializeAsync();

        var asset = await manager.CreateAssetAsync("Progress Asset");
        await manager.AddAddonsToAssetBatchAsync(asset.Id, ["100", "200"]);
        asset.SetWholeState(AddonState.Enabled);
        manager.GetConfiguration().Assets
            .Single(a => a.Id == SystemAssetDefinitions.SubscribeId)
            .SetWholeState(AddonState.Disabled);
        await manager.SaveConfigurationImmediatelyAsync();
        new GmodAddonStateStore(gmodRootPath).WriteDisabledIds(["100", "200"]);

        var progressEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseProgress = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackCount = 0;

        var reentrantProgress = new DelegateProgress<(int current, int total)>(_ =>
        {
            if (Interlocked.Increment(ref callbackCount) == 1)
            {
                progressEntered.TrySetResult(true);
                releaseProgress.Task.WaitAsync(TestWaitTimeout).GetAwaiter().GetResult();
                manager.CreateAsset("Created From Runtime Progress");
            }
        });

        Task? updateTask = null;
        Task? resetTask = null;
        try
        {
            updateTask = manager.UpdateAddonStatesAsync(reentrantProgress);
            await progressEntered.Task.WaitAsync(TestWaitTimeout);

            // Because DetachedProgressReporter runs callbacks off L2, concurrent Reset (L1->L2) must not deadlock!
            resetTask = manager.ResetManagerAsync();
            await resetTask.WaitAsync(TestWaitTimeout);

            releaseProgress.TrySetResult(true);
            await updateTask.WaitAsync(TestWaitTimeout);

            Assert.Contains(
                manager.GetConfiguration().Assets,
                a => a.Name == "Created From Runtime Progress");
        }
        finally
        {
            releaseProgress.TrySetResult(true);
            if (updateTask != null)
            {
                try { await updateTask.WaitAsync(TestWaitTimeout); } catch { }
            }
            if (resetTask != null)
            {
                try { await resetTask.WaitAsync(TestWaitTimeout); } catch { }
            }
        }
    }

    [Fact]
    public async Task UndoRuntimeReconcileFailure_DefersQueueCallbackOutsideAssetGateWithoutDeadlock()
    {
        using var manager = CreateManager();
        await manager.InitializeAsync();

        var asset = await manager.CreateAssetAsync("Undo Asset");
        await manager.AddAddonsToAssetBatchAsync(asset.Id, ["100"]);
        await manager.ApplyAssetDefaultStateAsync(asset.Id, AddonState.Excluded);
        Assert.True(manager.GetUndoManager().CanUndo);

        // Force post-commit runtime reconcile in UndoLastActionAsync to fail and hit QueueRuntimeApplyProvider.
        manager.RuntimeWriteObserver = _ => throw new IOException("Simulated runtime write failure during Undo");

        var queueEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseQueue = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var queueCount = 0;

        manager.QueueRuntimeApplyProvider = () =>
        {
            if (Interlocked.Increment(ref queueCount) == 1)
            {
                queueEntered.TrySetResult(true);
                releaseQueue.Task.WaitAsync(TestWaitTimeout).GetAwaiter().GetResult();
                manager.CreateAsset("Created From Undo Queue Callback");
            }
        };

        Task<bool>? undoTask = null;
        Task? resetTask = null;
        try
        {
            undoTask = Task.Run(() => manager.UndoLastActionAsync());
            await queueEntered.Task.WaitAsync(TestWaitTimeout);

            // If QueueRuntimeApplyProvider ran while L1 was held, ResetManagerAsync would block on L1 and deadlock!
            resetTask = manager.ResetManagerAsync();
            await resetTask.WaitAsync(TestWaitTimeout);

            releaseQueue.TrySetResult(true);
            Assert.True(await undoTask.WaitAsync(TestWaitTimeout));
            Assert.Contains(
                manager.GetConfiguration().Assets,
                a => a.Name == "Created From Undo Queue Callback");
        }
        finally
        {
            releaseQueue.TrySetResult(true);
            manager.QueueRuntimeApplyProvider = null;
            manager.RuntimeWriteObserver = null;
            if (undoTask != null)
            {
                try { await undoTask.WaitAsync(TestWaitTimeout); } catch { }
            }
            if (resetTask != null)
            {
                try { await resetTask.WaitAsync(TestWaitTimeout); } catch { }
            }
        }
    }

    [Fact]
    public async Task ThrowingProgressCallback_PreservesAddRemoveCommitUndoDiskAndRuntimeReconcile()
    {
        using var manager = CreateManager();
        await manager.InitializeAsync();

        var asset = await manager.CreateAssetAsync("Batch Asset");
        await manager.ApplyAssetDefaultStateAsync(asset.Id, AddonState.Excluded);
        manager.GetUndoManager().Clear();

        var store = new GmodAddonStateStore(gmodRootPath);
        store.WriteDisabledIds([]);
        var throwingProgress = new SynchronousThrowingProgress();

        // Add path: throwing progress must NOT abort operation or skip post-commit runtime reconciliation.
        var added = await manager.AddAddonsToAssetBatchAsync(
            asset.Id,
            ["100", "200"],
            AddonState.Excluded,
            progress: throwingProgress);
        Assert.Equal(["100", "200"], added);
        Assert.Contains("100", asset.Addons);
        Assert.Contains("200", asset.Addons);
        Assert.Equal(UndoActionType.AddonAddedToAsset, manager.GetUndoManager().PeekLastAction()!.Type);
        // Excluded asset members must now be disabled in addonnomount.txt (runtime reconcile ran!).
        var disabledAfterAdd = store.GetDisabledIds();
        Assert.Contains("100", disabledAfterAdd);
        Assert.Contains("200", disabledAfterAdd);

        using (var reloadedAfterAdd = CreateManager())
        {
            await reloadedAfterAdd.InitializeAsync();
            var reloadedAsset = Assert.Single(reloadedAfterAdd.GetConfiguration().Assets, a => a.Id == asset.Id);
            Assert.Contains("100", reloadedAsset.Addons);
            Assert.Contains("200", reloadedAsset.Addons);
        }

        // Remove path: throwing progress must NOT abort operation or skip post-commit runtime reconciliation.
        manager.RemoveAddonsFromAssetBatch(asset.Id, ["100"], progress: throwingProgress);
        Assert.DoesNotContain("100", asset.Addons);
        Assert.Contains("200", asset.Addons);
        Assert.Equal(UndoActionType.AddonRemovedFromAsset, manager.GetUndoManager().PeekLastAction()!.Type);
        // Removing "100" from the Excluded asset re-enables "100" (Subscribe Asset is Enabled), while "200" stays disabled.
        var disabledAfterRemove = store.GetDisabledIds();
        Assert.DoesNotContain("100", disabledAfterRemove);
        Assert.Contains("200", disabledAfterRemove);

        using (var reloadedAfterRemove = CreateManager())
        {
            await reloadedAfterRemove.InitializeAsync();
            var reloadedAsset = Assert.Single(reloadedAfterRemove.GetConfiguration().Assets, a => a.Id == asset.Id);
            Assert.DoesNotContain("100", reloadedAsset.Addons);
            Assert.Contains("200", reloadedAsset.Addons);
        }

        // Verify gate was released cleanly.
        await manager.UpdateAssetMemoAsync(asset.Id, "gate still free");
        Assert.Equal("gate still free", asset.Memo);
    }

    [Fact]
    public async Task WorkshopScan_SaveFailureRollsBackInMemoryMetadataPendingCountSubscriptionAndAssetPruning()
    {
        // Create valid workshop payload for "100" so Soft scan actually updates existing metadata (size/path)
        // AND discovers a brand-new workshop payload "300", while "200" is unsubscribed and pruned.
        var payload100 = Path.Combine(workshopPath, "100", "lua", "init.lua");
        Directory.CreateDirectory(Path.GetDirectoryName(payload100)!);
        await File.WriteAllBytesAsync(payload100, new byte[128]);

        using var manager = CreateManager();
        await manager.InitializeAsync();

        var asset = await manager.CreateAssetAsync("Scan Asset");
        await manager.AddAddonsToAssetBatchAsync(asset.Id, ["100", "200"]);
        var cfg = manager.GetConfiguration();
        cfg.RetainMissingAssetReferences = false;
        cfg.AddonMetadata["100"] = new WorkshopAddon("100", "stale/path/100")
        {
            Title = "Original 100 Title",
            Size = 10,
            LastUpdated = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc)
        };
        await manager.SaveConfigurationImmediatelyAsync();

        // Capture exact pre-scan state across disk, metadata, subscription snapshot, and PendingDownloadCount.
        var configPath = Path.Combine(manager.GetManagerPath(), "config.json");
        var diskBytesBefore = await File.ReadAllBytesAsync(configPath);
        var pendingBefore = manager.PendingDownloadCount;
        var knownSubsBefore = cfg.KnownSubscribedAddonIds.ToList();

        // Now add new addon "300" on disk and update manifest to ["100", "300", "400"] ("400" pending download, "200" unsubscribed).
        var payload300 = Path.Combine(workshopPath, "300", "lua", "init.lua");
        Directory.CreateDirectory(Path.GetDirectoryName(payload300)!);
        await File.WriteAllBytesAsync(payload300, new byte[256]);
        WorkshopManifestTestData.Write(Path.GetDirectoryName(manifestPath)!, "100", "300", "400");
        manager.InvalidateWorkshopScanCache();

        var saveStageCalls = 0;
        manager.BeforeConfigurationSaveForTestingAsync = () =>
        {
            Interlocked.Increment(ref saveStageCalls);
            throw new IOException("Simulated FinalizeWorkshopInventoryAsync save failure");
        };
        try
        {
            await Assert.ThrowsAsync<IOException>(() => manager.ScanWorkshopFolderAsync());

            // Must fail on the single consolidated Finalize save stage (never partially save inside strategy).
            Assert.Equal(1, saveStageCalls);

            // Asset membership must be rolled back.
            var liveAsset = Assert.Single(manager.GetConfiguration().Assets, a => a.Id == asset.Id);
            Assert.Contains("100", liveAsset.Addons);
            Assert.Contains("200", liveAsset.Addons);

            // Pre-existing metadata must NOT retain detached strategy edits (path/size/timestamp).
            var meta100 = manager.GetConfiguration().AddonMetadata["100"];
            Assert.Equal("stale/path/100", meta100.FolderPath);
            Assert.Equal(10, meta100.Size);
            Assert.Equal("Original 100 Title", meta100.Title);

            // Newly scanned addon "300" must NOT leak into live AddonMetadata.
            Assert.DoesNotContain("300", manager.GetConfiguration().AddonMetadata.Keys);

            // PendingDownloadCount, subscription snapshot, and on-disk config.json bytes must all remain intact.
            Assert.Equal(pendingBefore, manager.PendingDownloadCount);
            Assert.Equal(knownSubsBefore, manager.GetConfiguration().KnownSubscribedAddonIds);
            Assert.Equal(diskBytesBefore, await File.ReadAllBytesAsync(configPath));
        }
        finally
        {
            manager.BeforeConfigurationSaveForTestingAsync = null;
        }
    }

    [Fact]
    public async Task UpdateAddonTitlesInBackgroundAsync_DoesNotOverwriteConcurrentlyUpdatedTitle()
    {
        // Build a minimal valid GMA file for addon "100" containing title "Stale GMA Title".
        var gmaDir = Path.Combine(gmodCachePath, "100");
        Directory.CreateDirectory(gmaDir);
        var gmaPath = Path.Combine(gmaDir, "100.gma");
        await File.WriteAllBytesAsync(gmaPath, BuildMinimalGmaWithTitle("Stale GMA Title"));

        using var manager = CreateManager();
        await manager.InitializeAsync();
        manager.GetConfiguration().AddonMetadata["100"] = new WorkshopAddon("100", gmaPath)
        {
            Title = "Workshop-100",
            IsGmaFile = true,
            IsLocal = false,
            NeedsTitleUpdate = true
        };
        await manager.SaveConfigurationImmediatelyAsync();

        // While UpdateAddonTitlesInBackgroundAsync is reading the GMA / delaying 50ms,
        // update the title to a newer authoritative title so the stale background scan must NOT overwrite it.
        var bgTask = manager.UpdateAddonTitlesInBackgroundAsync();
        // Immediately replace title before background loop finishes its 50ms delay and reacquires L1.
        manager.GetConfiguration().AddonMetadata["100"].Title = "Fresh Concurrent Title";
        manager.GetConfiguration().AddonMetadata["100"].NeedsTitleUpdate = false;
        await manager.SaveConfigurationImmediatelyAsync();

        await bgTask.WaitAsync(TestWaitTimeout);

        Assert.Equal("Fresh Concurrent Title", manager.GetConfiguration().AddonMetadata["100"].Title);
        Assert.False(manager.GetConfiguration().AddonMetadata["100"].NeedsTitleUpdate);
    }

    [Fact]
    public async Task SetAddonState_StrictLinkCompensationUsesGenerationCasAndPreservesCommittedDiskOnFailure()
    {
        using var manager = CreateManager();
        await manager.InitializeAsync();

        var asset = await manager.CreateAssetAsync("StrictLink Asset");
        await manager.AddAddonsToAssetBatchAsync(asset.Id, ["100"], AddonState.Enabled);
        manager.GetUndoManager().Clear();
        new GmodAddonStateStore(gmodRootPath).WriteDisabledIds([]);

        // Part A: Generation CAS — a newer writer cycles Disabled -> Enabled -> Disabled while A hits StrictLinkModeException.
        // Compensation must NOT revert the newer writer's committed Disabled intent.
        var injectedCycle = false;
        manager.RuntimeWriteObserver = _ =>
        {
            if (!injectedCycle)
            {
                injectedCycle = true;
                // Trigger a newer committed mutation (memo update increments _configMutationVersion)
                // while keeping addon "100" in Disabled state, simulating a cycle back to S by a newer writer.
                manager.UpdateAssetMemoAsync(asset.Id, "newer committed generation").GetAwaiter().GetResult();
                throw new StrictLinkModeException("Simulated strict-link block after newer writer");
            }
        };
        try
        {
            Assert.Throws<StrictLinkModeException>(() =>
                manager.SetAddonState(asset.Id, "100", AddonState.Disabled));

            Assert.Equal(AddonState.Disabled, asset.GetAddonState("100"));
        }
        finally
        {
            manager.RuntimeWriteObserver = null;
        }

        // Reset back to Enabled for Part B.
        await manager.ApplyAssetDefaultStateAsync(asset.Id, AddonState.Enabled);
        manager.GetUndoManager().Clear();
        new GmodAddonStateStore(gmodRootPath).WriteDisabledIds([]);

        // Part B: Compensation save failure — if compensating rollback save fails, RAM and Undo must stay consistent with committed disk.
        var failNextSave = false;
        manager.RuntimeWriteObserver = _ =>
        {
            failNextSave = true;
            throw new StrictLinkModeException("Simulated strict-link block before comp save failure");
        };
        manager.BeforeConfigurationSaveForTestingAsync = () =>
        {
            if (failNextSave)
            {
                failNextSave = false;
                throw new IOException("Simulated compensation save failure");
            }
            return Task.CompletedTask;
        };
        try
        {
            Assert.Throws<StrictLinkModeException>(() =>
                manager.SetAddonState(asset.Id, "100", AddonState.Disabled));

            // Disk still holds committed Disabled, so RAM and Undo must also retain Disabled.
            Assert.Equal(AddonState.Disabled, asset.GetAddonState("100"));
            Assert.True(manager.GetUndoManager().CanUndo);
            Assert.Equal(UndoActionType.AddonStateChanged, manager.GetUndoManager().PeekLastAction()!.Type);
        }
        finally
        {
            failNextSave = false;
            manager.RuntimeWriteObserver = null;
            manager.BeforeConfigurationSaveForTestingAsync = null;
        }

        using var reloaded = CreateManager();
        await reloaded.InitializeAsync();
        var reloadedAsset = Assert.Single(reloaded.GetConfiguration().Assets, a => a.Id == asset.Id);
        Assert.Equal(AddonState.Disabled, reloadedAsset.GetAddonState("100"));
    }

    [Fact]
    public async Task ResetManagerAsync_NonOwnerSaveDuringFailingResetDoesNotLeakProvisionalRuntimeFieldsToDisk()
    {
        using var manager = CreateManager();
        await manager.InitializeAsync();

        var customAsset = await manager.CreateAssetAsync("Keep Asset");
        await manager.AddAddonsToAssetBatchAsync(customAsset.Id, ["100"]);
        var pendingIntent = new GmodDisabledAddonReconciliationService().CreatePendingWrite(
            new Dictionary<string, bool> { ["100"] = false },
            new Dictionary<string, bool> { ["100"] = true },
            DateTime.UtcNow,
            new GmodAddonStateStore(gmodRootPath).NoMountFilePath);
        manager.GetConfiguration().PendingGamRuntimeWrite = pendingIntent;
        manager.GetConfiguration().GmodAttributionMigrationPending = true;
        await manager.SaveConfigurationImmediatelyAsync();

        var nonOwnerSavePaused = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseNonOwnerSave = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resetProvisionalStaged = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resetOwnerSaveEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseResetToFail = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var saveCount = 0;

        manager.OnProvisionalSaveQueuedForTesting = () => resetProvisionalStaged.TrySetResult(true);
        manager.BeforeConfigurationSaveForTestingAsync = async () =>
        {
            var current = Interlocked.Increment(ref saveCount);
            if (current == 1)
            {
                nonOwnerSavePaused.TrySetResult(true);
                await releaseNonOwnerSave.Task.WaitAsync(TestWaitTimeout);
            }
            else if (current == 2)
            {
                resetOwnerSaveEntered.TrySetResult(true);
                await releaseResetToFail.Task.WaitAsync(TestWaitTimeout);
                throw new IOException("Simulated Reset owner save failure");
            }
        };

        var configPath = Path.Combine(manager.GetManagerPath(), "config.json");
        Task? nonOwnerSaveTask = null;
        Task? resetTask = null;
        try
        {
            // Start a non-owning save (same owningTransactionId=0 path as the debounce timer) and pause before snapshot.
            nonOwnerSaveTask = manager.SaveConfigurationImmediatelyAsync();
            await nonOwnerSavePaused.Task.WaitAsync(TestWaitTimeout);

            // Start ResetManagerAsync: it takes L1+L2, clears PendingGamRuntimeWrite/GmodAttributionMigrationPending
            // and replaces Assets in live RAM, then hits the explicit barrier before waiting on L3.
            resetTask = manager.ResetManagerAsync();
            await resetProvisionalStaged.Task.WaitAsync(TestWaitTimeout);
            Assert.Null(manager.GetConfiguration().PendingGamRuntimeWrite);

            // Release the non-owning save while Reset's provisional runtime fields are staged in live RAM.
            releaseNonOwnerSave.TrySetResult(true);
            await nonOwnerSaveTask.WaitAsync(TestWaitTimeout);
            await resetOwnerSaveEntered.Task.WaitAsync(TestWaitTimeout);

            // Disk immediately after non-owning save must retain pre-Reset runtime fields AND custom asset.
            var diskAfterNonOwner = JsonConvert.DeserializeObject<Configuration>(
                await File.ReadAllTextAsync(configPath))!;
            Assert.Contains(diskAfterNonOwner.Assets, a => a.Id == customAsset.Id);
            Assert.NotNull(diskAfterNonOwner.PendingGamRuntimeWrite);
            Assert.Equal(pendingIntent.OperationId, diskAfterNonOwner.PendingGamRuntimeWrite!.OperationId);
            Assert.True(diskAfterNonOwner.GmodAttributionMigrationPending);

            // Fail Reset owner save and assert RAM + disk stay intact.
            releaseResetToFail.TrySetResult(true);
            await Assert.ThrowsAsync<IOException>(() => resetTask.WaitAsync(TestWaitTimeout));

            Assert.Contains(manager.GetConfiguration().Assets, a => a.Id == customAsset.Id);
            Assert.NotNull(manager.GetConfiguration().PendingGamRuntimeWrite);
            Assert.Equal(pendingIntent.OperationId, manager.GetConfiguration().PendingGamRuntimeWrite!.OperationId);
            Assert.True(manager.GetConfiguration().GmodAttributionMigrationPending);

            var diskAfterRollback = JsonConvert.DeserializeObject<Configuration>(
                await File.ReadAllTextAsync(configPath))!;
            Assert.NotNull(diskAfterRollback.PendingGamRuntimeWrite);
            Assert.Equal(pendingIntent.OperationId, diskAfterRollback.PendingGamRuntimeWrite!.OperationId);
            Assert.True(diskAfterRollback.GmodAttributionMigrationPending);
        }
        finally
        {
            releaseNonOwnerSave.TrySetResult(true);
            releaseResetToFail.TrySetResult(true);
            manager.OnProvisionalSaveQueuedForTesting = null;
            manager.BeforeConfigurationSaveForTestingAsync = null;
            if (nonOwnerSaveTask != null) { try { await nonOwnerSaveTask.WaitAsync(TestWaitTimeout); } catch { } }
            if (resetTask != null) { try { await resetTask.WaitAsync(TestWaitTimeout); } catch { } }
        }
    }

    [Fact]
    public async Task CompletePendingRuntimeApplyAndRecoveryCallbacks_RunOutsideRuntimeGateWithoutDeadlock()
    {
        // Part 1: ClearRuntimeApplyIfGenerationProvider (invoked by CompletePendingRuntimeApply) re-entering L1 vs concurrent Reset (L1->L2).
        using (var manager = CreateManager())
        {
            await manager.InitializeAsync();
            var asset = await manager.CreateAssetAsync("Marker Asset");
            await manager.AddAddonsToAssetBatchAsync(asset.Id, ["100"]);
            await manager.ApplyAssetDefaultStateAsync(asset.Id, AddonState.Enabled);
            new GmodAddonStateStore(gmodRootPath).WriteDisabledIds(["100"]);

            var markerGuid = Guid.NewGuid();
            var clearEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseClear = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var clearCallCount = 0;
            manager.CaptureRuntimeApplyGenerationProvider = () => markerGuid;
            manager.ClearRuntimeApplyIfGenerationProvider = id =>
            {
                if (id == markerGuid && Interlocked.Increment(ref clearCallCount) == 1)
                {
                    clearEntered.TrySetResult(true);
                    releaseClear.Task.WaitAsync(TestWaitTimeout).GetAwaiter().GetResult();
                    manager.CreateAsset("Created From Clear Callback");
                }
                return true;
            };

            Task? updateTask = null;
            Task? resetTask = null;
            try
            {
                updateTask = Task.Run(() => manager.UpdateAddonStatesWithResultAsync());
                await clearEntered.Task.WaitAsync(TestWaitTimeout);

                resetTask = manager.ResetManagerAsync();
                await resetTask.WaitAsync(TestWaitTimeout);

                releaseClear.TrySetResult(true);
                await updateTask.WaitAsync(TestWaitTimeout);
                Assert.Contains(manager.GetConfiguration().Assets, a => a.Name == "Created From Clear Callback");
            }
            finally
            {
                releaseClear.TrySetResult(true);
                manager.CaptureRuntimeApplyGenerationProvider = null;
                manager.ClearRuntimeApplyIfGenerationProvider = null;
                if (updateTask != null) { try { await updateTask.WaitAsync(TestWaitTimeout); } catch { } }
                if (resetTask != null) { try { await resetTask.WaitAsync(TestWaitTimeout); } catch { } }
            }
        }

        // Part 2: Recovery QueueRuntimeApplyTrackedProvider during RefreshGmodDisabledAddonsFromRuntimeAsync re-entering L1 vs concurrent Reset.
        using (var manager = CreateManager())
        {
            await manager.InitializeAsync();
            var store = new GmodAddonStateStore(gmodRootPath);
            store.WriteDisabledIds([]);
            var intent = new GmodDisabledAddonReconciliationService().CreatePendingWrite(
                new Dictionary<string, bool> { ["100"] = false },
                new Dictionary<string, bool> { ["100"] = true },
                DateTime.UtcNow,
                store.NoMountFilePath);
            manager.GetConfiguration().PendingGamRuntimeWrite = intent;
            await manager.SaveConfigurationImmediatelyAsync();

            var recoveryEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseRecovery = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            manager.QueueRuntimeApplyTrackedProvider = _ =>
            {
                recoveryEntered.TrySetResult(true);
                releaseRecovery.Task.WaitAsync(TestWaitTimeout).GetAwaiter().GetResult();
                manager.CreateAsset("Created From Recovery Queue Callback");
                return Guid.NewGuid();
            };

            Task<bool>? refreshTask = null;
            Task? resetTask = null;
            try
            {
                refreshTask = Task.Run(() => manager.RefreshGmodDisabledAddonsFromRuntimeAsync());
                await recoveryEntered.Task.WaitAsync(TestWaitTimeout);

                resetTask = manager.ResetManagerAsync();
                await resetTask.WaitAsync(TestWaitTimeout);

                releaseRecovery.TrySetResult(true);
                await refreshTask.WaitAsync(TestWaitTimeout);
                Assert.Contains(manager.GetConfiguration().Assets, a => a.Name == "Created From Recovery Queue Callback");
            }
            finally
            {
                releaseRecovery.TrySetResult(true);
                manager.QueueRuntimeApplyTrackedProvider = null;
                if (refreshTask != null) { try { await refreshTask.WaitAsync(TestWaitTimeout); } catch { } }
                if (resetTask != null) { try { await resetTask.WaitAsync(TestWaitTimeout); } catch { } }
            }
        }
    }

    [Fact]
    public async Task QueueRuntimeApplyFailureWithThrowingWarningSink_StillPersistsFallbackMarkerAndPreservesCommit()
    {
        var throwOnWarning = false;
        var errorHandler = new ConfigurableErrorHandler
        {
            OnHandleWarning = (_, _) =>
            {
                if (throwOnWarning)
                {
                    throw new InvalidOperationException("Simulated throwing warning sink during fallback");
                }
            },
            OnHandleError = (_, _, _) =>
            {
                if (throwOnWarning)
                {
                    throw new InvalidOperationException("Simulated throwing error sink during fallback");
                }
            }
        };

        using var manager = CreateManager(errorHandler);
        await manager.InitializeAsync();
        var asset = await manager.CreateAssetAsync("Fallback Asset");
        await manager.ApplyAssetDefaultStateAsync(asset.Id, AddonState.Excluded);
        new GmodAddonStateStore(gmodRootPath).WriteDisabledIds([]);
        manager.GetUndoManager().Clear();

        // Force runtime reconcile failure + throwing QueueRuntimeApplyProvider + throwing error/warning sinks simultaneously.
        manager.RuntimeWriteObserver = _ => throw new IOException("Simulated runtime reconcile failure");
        manager.QueueRuntimeApplyProvider = () => throw new IOException("Simulated queue provider failure");
        throwOnWarning = true;
        try
        {
            var added = await manager.AddAddonsToAssetBatchAsync(asset.Id, ["100"], AddonState.Excluded);
            Assert.Equal(["100"], added);
            Assert.Contains("100", asset.Addons);
            Assert.True(manager.GetConfiguration().PendingRuntimeApplyRequired);

            // Also verify on disk that the fallback marker was durably sealed BEFORE the throwing warning sink ran.
            var configPath = Path.Combine(manager.GetManagerPath(), "config.json");
            var onDisk = JsonConvert.DeserializeObject<Configuration>(await File.ReadAllTextAsync(configPath))!;
            Assert.True(onDisk.PendingRuntimeApplyRequired);
            Assert.Contains(onDisk.Assets.Single(a => a.Id == asset.Id).Addons, id => id == "100");
        }
        finally
        {
            throwOnWarning = false;
            manager.RuntimeWriteObserver = null;
            manager.QueueRuntimeApplyProvider = null;
        }
    }

    [Fact]
    public async Task GamImport_ThrowingPostCommitErrorSinkDoesNotFailCommittedImportAndSkipsConsumedUndoMutation()
    {
        var throwPostCommit = false;
        var errorHandler = new ConfigurableErrorHandler
        {
            OnHandleWarning = (_, _) =>
            {
                if (throwPostCommit)
                {
                    throw new InvalidOperationException("Simulated throwing warning sink after .gam import commit");
                }
            },
            OnHandleError = (_, _, _) =>
            {
                if (throwPostCommit)
                {
                    throw new InvalidOperationException("Simulated throwing error sink after .gam import commit");
                }
            }
        };

        using var manager = CreateManager(errorHandler);
        await manager.InitializeAsync();
        new GmodAddonStateStore(gmodRootPath).WriteDisabledIds([]);

        var gamPath = Path.Combine(rootPath, "post-commit-sink.gam");
        await new GamAssetFileService().WriteAsync(
            gamPath,
            new GamAssetDocument(
                "Imported Safe Asset",
                GamAssetDocumentState.Excluded,
                GamAssetDocumentMembership.Fixed(["100"])));
        var preview = await manager.PreviewGamFileImportAsync(gamPath);
        var impact = manager.PreviewGamImportRuntimeImpact(preview);
        Assert.Single(impact.Changes);

        // Make post-commit runtime apply fail AFTER addonnomount.txt has already been written
        // (via RuntimeWriteObserver) AND make both warning/error sinks throw.
        manager.RuntimeWriteObserver = _ => throw new IOException("Simulated runtime journal failure after .gam write");
        throwPostCommit = true;
        try
        {
            var result = await manager.ImportGamFileAsync(preview, singleAssetName: null, confirmedImpact: impact);
            Assert.True(result.RuntimeApplySkipped);
            Assert.Single(result.Assets);
            Assert.True(manager.AssetNameExists("Imported Safe Asset"));
            Assert.Contains("100", new GmodAddonStateStore(gmodRootPath).ReadSnapshot().DisabledIds);

            // Because addonnomount.txt was actually mutated before journal finalization failed,
            // the recorded Undo must retain AffectedAddonIds so real UndoLastActionAsync restores it.
            var undoAction = manager.GetUndoManager().PeekLastAction();
            Assert.NotNull(undoAction);
            Assert.Contains("100", undoAction!.AffectedAddonIds ?? new List<string>());

            throwPostCommit = false;
            manager.RuntimeWriteObserver = null;
            var undone = await manager.UndoLastActionAsync();
            Assert.True(undone);
            Assert.False(manager.AssetNameExists("Imported Safe Asset"));
            Assert.DoesNotContain("100", new GmodAddonStateStore(gmodRootPath).ReadSnapshot().DisabledIds);

            // Durable config.json must reload cleanly with the undone state intact.
            using var reloaded = CreateManager();
            await reloaded.InitializeAsync();
            Assert.False(reloaded.AssetNameExists("Imported Safe Asset"));
        }
        finally
        {
            throwPostCommit = false;
            manager.RuntimeWriteObserver = null;
        }
    }

    [Fact]
    public async Task GamBundleImport_JournalFinalizeFailureAfterWrite_UndoRestoresNoMountAndResetDoesNotRevivePendingUndo()
    {
        using var manager = CreateManager();
        await manager.InitializeAsync();
        new GmodAddonStateStore(gmodRootPath).WriteDisabledIds([]);

        var bundlePath = Path.Combine(rootPath, "bundle-journal-fail.gam");
        var bundleDoc = new GamAssetBundleDocument(
            new[]
            {
                new GamAssetBundleAsset(
                    "asset-1",
                    "Bundle Excluded Asset",
                    GamAssetDocumentState.Excluded,
                    GamAssetDocumentMembership.Fixed(["100"]))
            },
            Array.Empty<GamAssetBundleGroup>(),
            new[] { new GamAssetBundleEntryReference(GamAssetBundleEntryKind.Asset, "asset-1") });
        await new GamAssetFileService().WriteBundleAsync(bundlePath, bundleDoc);
        var preview = await manager.PreviewGamFileImportAsync(bundlePath);
        var impact = manager.PreviewGamImportRuntimeImpact(preview);
        Assert.Single(impact.Changes);

        manager.RuntimeWriteObserver = _ => throw new IOException("Simulated bundle journal finalization failure after write");
        try
        {
            var result = await manager.ImportGamFileAsync(preview, singleAssetName: null, confirmedImpact: impact);
            Assert.True(result.RuntimeApplySkipped);
            Assert.Contains("100", new GmodAddonStateStore(gmodRootPath).ReadSnapshot().DisabledIds);

            manager.RuntimeWriteObserver = null;
            var undone = await manager.UndoLastActionAsync();
            Assert.True(undone);
            Assert.False(manager.AssetNameExists("Bundle Excluded Asset"));
            Assert.DoesNotContain("100", new GmodAddonStateStore(gmodRootPath).ReadSnapshot().DisabledIds);
        }
        finally
        {
            manager.RuntimeWriteObserver = null;
        }

        // Verify that clearing Undo history via ResetManagerAsync while import runtime apply is in flight
        // never revives a stale UndoAction when the import finishes.
        var preview2 = await manager.PreviewGamFileImportAsync(bundlePath);
        var impact2 = manager.PreviewGamImportRuntimeImpact(preview2);
        var observerEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseObserver = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.RuntimeWriteObserver = _ =>
        {
            observerEntered.TrySetResult(true);
            releaseObserver.Task.GetAwaiter().GetResult();
        };

        try
        {
            var importTask = manager.ImportGamFileAsync(preview2, singleAssetName: null, confirmedImpact: impact2);
            await observerEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Clear undo history directly as ResetManagerAsync does while runtime apply is mid-flight.
            manager.GetUndoManager().Clear();
            releaseObserver.TrySetResult(true);

            await importTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(manager.GetUndoManager().CanUndo);
            Assert.Null(manager.GetUndoManager().PeekLastAction());
        }
        finally
        {
            releaseObserver.TrySetResult(true);
            manager.RuntimeWriteObserver = null;
        }
    }

    [Fact]
    public async Task UndoLastActionAsync_WithSingleThreadUiSyncContextAndPausedPriorRuntimeApply_DoesNotDeadlock()
    {
        using var manager = CreateManager();
        await manager.InitializeAsync();
        var asset = await manager.CreateAssetAsync("UI L2 Undo Asset");
        await manager.AddAddonsToAssetBatchAsync(asset.Id, ["100"]);
        await manager.ApplyAssetDefaultStateAsync(asset.Id, AddonState.Excluded);
        Assert.Contains("100", new GmodAddonStateStore(gmodRootPath).ReadSnapshot().DisabledIds);

        var priorApplyEnteredL2 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePriorApply = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var undoSaveCompleted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var priorPausedAtL2 = false;
        var saveCountAfterPause = 0;

        // Pause the prior UpdateAddonStatesAsync strictly inside L2 (after L3 journal pre-save
        // is already released) so L2 is held while L3 is free for Undo's L1 save.
        manager.RuntimeWriteObserver = _ =>
        {
            if (!priorPausedAtL2)
            {
                priorPausedAtL2 = true;
                priorApplyEnteredL2.TrySetResult(true);
                releasePriorApply.Task.GetAwaiter().GetResult();
            }
        };
        manager.BeforeConfigurationSaveForTestingAsync = () =>
        {
            if (priorPausedAtL2 && Interlocked.Increment(ref saveCountAfterPause) == 1)
            {
                // UndoLastActionAsync has reached its L1 configuration save while prior holds L2;
                // once this save finishes, Undo will await L2 behind priorRuntimeTask.
                undoSaveCompleted.TrySetResult(true);
            }
            return Task.CompletedTask;
        };

        var uiCompleted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var uiThread = new Thread(() =>
        {
            using var syncContext = new SingleThreadPumpSynchronizationContext();
            SynchronizationContext.SetSynchronizationContext(syncContext);
            try
            {
                async Task RunOnUiAsync()
                {
                    var priorRuntimeTask = manager.UpdateAddonStatesAsync();
                    await priorApplyEnteredL2.Task.WaitAsync(TimeSpan.FromSeconds(5));

                    // Overlap a real UndoLastActionAsync whose L1 save completes while prior holds L2,
                    // then release prior L2 only after Undo has progressed toward L2 wait.
                    var undoTask = manager.UndoLastActionAsync();
                    await undoSaveCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    await Task.Delay(50);
                    releasePriorApply.TrySetResult(true);

                    await Task.WhenAll(priorRuntimeTask, undoTask);
                    Assert.True(await undoTask);
                }

                var runTask = RunOnUiAsync();
                runTask.ContinueWith(_ => syncContext.Complete(), TaskScheduler.Default);
                syncContext.RunLoop();
                runTask.GetAwaiter().GetResult();
                uiCompleted.TrySetResult(true);
            }
            catch (Exception ex)
            {
                uiCompleted.TrySetException(ex);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(null);
            }
        })
        {
            IsBackground = true
        };

        try
        {
            uiThread.Start();
            await uiCompleted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.DoesNotContain("100", new GmodAddonStateStore(gmodRootPath).ReadSnapshot().DisabledIds);
        }
        finally
        {
            releasePriorApply.TrySetResult(true);
            manager.RuntimeWriteObserver = null;
            manager.BeforeConfigurationSaveForTestingAsync = null;
        }
    }

    [Fact]
    public async Task GamImport_ConcurrentEnableAssetSuppressRecording_DoesNotDropImportUndoReservation()
    {
        using var manager = CreateManager();
        await manager.InitializeAsync();
        var otherAsset = await manager.CreateAssetAsync("Other Asset");
        await manager.AddAddonsToAssetBatchAsync(otherAsset.Id, ["200"]);
        await manager.DisableAssetAsync(otherAsset.Id);
        manager.GetUndoManager().Clear();
        new GmodAddonStateStore(gmodRootPath).WriteDisabledIds([]);

        var gamPath = Path.Combine(rootPath, "concurrent-suppress.gam");
        await new GamAssetFileService().WriteAsync(
            gamPath,
            new GamAssetDocument(
                "Concurrent Import Asset",
                GamAssetDocumentState.Excluded,
                GamAssetDocumentMembership.Fixed(["100"])));
        var preview = await manager.PreviewGamFileImportAsync(gamPath);
        var impact = manager.PreviewGamImportRuntimeImpact(preview);

        var enableEnteredL2 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseEnableL2 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pausedOnce = false;
        manager.RuntimeWriteObserver = _ =>
        {
            if (!pausedOnce)
            {
                pausedOnce = true;
                enableEnteredL2.TrySetResult(true);
                releaseEnableL2.Task.GetAwaiter().GetResult();
            }
        };

        try
        {
            // EnableAssetAsync holds UndoManager.SuppressRecording() across its L2 UpdateAddonStatesAsync.
            var enableTask = manager.EnableAssetAsync(otherAsset.Id);
            await enableEnteredL2.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Start a concurrent .gam import while EnableAssetAsync is suppressing recording in its async flow.
            var importTask = manager.ImportGamFileAsync(preview, singleAssetName: null, confirmedImpact: impact);
            await Task.Delay(100);
            releaseEnableL2.TrySetResult(true);

            await Task.WhenAll(enableTask, importTask).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(manager.AssetNameExists("Concurrent Import Asset"));
            Assert.Contains("100", new GmodAddonStateStore(gmodRootPath).ReadSnapshot().DisabledIds);

            // The import's Undo reservation must NOT have been dropped by EnableAssetAsync's SuppressRecording.
            var undone = await manager.UndoLastActionAsync();
            Assert.True(undone);
            Assert.False(manager.AssetNameExists("Concurrent Import Asset"));
            Assert.DoesNotContain("100", new GmodAddonStateStore(gmodRootPath).ReadSnapshot().DisabledIds);
        }
        finally
        {
            releaseEnableL2.TrySetResult(true);
            manager.RuntimeWriteObserver = null;
        }
    }

    [Fact]
    public async Task GamSingleAndBundleImport_ActualJournalFinalizeSaveFailure_StillAllowsUndoToRestoreNoMount()
    {
        using var manager = CreateManager();
        await manager.InitializeAsync();
        new GmodAddonStateStore(gmodRootPath).WriteDisabledIds([]);

        // 1. Single .gam import with real IOException on the post-write journal finalization save.
        var singlePath = Path.Combine(rootPath, "single-real-finalize-fail.gam");
        await new GamAssetFileService().WriteAsync(
            singlePath,
            new GamAssetDocument(
                "Single Real Finalize Fail",
                GamAssetDocumentState.Excluded,
                GamAssetDocumentMembership.Fixed(["100"])));
        var singlePreview = await manager.PreviewGamFileImportAsync(singlePath);
        var singleImpact = manager.PreviewGamImportRuntimeImpact(singlePreview);

        var failNextSaveAfterWrite = false;
        manager.RuntimeWriteObserver = _ => failNextSaveAfterWrite = true;
        manager.BeforeConfigurationSaveForTestingAsync = () =>
        {
            if (failNextSaveAfterWrite)
            {
                failNextSaveAfterWrite = false;
                throw new IOException("Simulated real journal finalization save failure");
            }
            return Task.CompletedTask;
        };

        try
        {
            var singleResult = await manager.ImportGamFileAsync(singlePreview, singleAssetName: null, confirmedImpact: singleImpact);
            Assert.True(singleResult.RuntimeApplySkipped);
            Assert.Contains("100", new GmodAddonStateStore(gmodRootPath).ReadSnapshot().DisabledIds);

            manager.RuntimeWriteObserver = null;
            manager.BeforeConfigurationSaveForTestingAsync = null;
            Assert.True(await manager.UndoLastActionAsync());
            Assert.False(manager.AssetNameExists("Single Real Finalize Fail"));
            Assert.DoesNotContain("100", new GmodAddonStateStore(gmodRootPath).ReadSnapshot().DisabledIds);

            // 2. Bundle .gam import with real IOException on the post-write journal finalization save.
            var bundlePath = Path.Combine(rootPath, "bundle-real-finalize-fail.gam");
            var bundleDoc = new GamAssetBundleDocument(
                new[]
                {
                    new GamAssetBundleAsset(
                        "asset-1",
                        "Bundle Real Finalize Fail",
                        GamAssetDocumentState.Excluded,
                        GamAssetDocumentMembership.Fixed(["100"]))
                },
                Array.Empty<GamAssetBundleGroup>(),
                new[] { new GamAssetBundleEntryReference(GamAssetBundleEntryKind.Asset, "asset-1") });
            await new GamAssetFileService().WriteBundleAsync(bundlePath, bundleDoc);
            var bundlePreview = await manager.PreviewGamFileImportAsync(bundlePath);
            var bundleImpact = manager.PreviewGamImportRuntimeImpact(bundlePreview);

            failNextSaveAfterWrite = false;
            manager.RuntimeWriteObserver = _ => failNextSaveAfterWrite = true;
            manager.BeforeConfigurationSaveForTestingAsync = () =>
            {
                if (failNextSaveAfterWrite)
                {
                    failNextSaveAfterWrite = false;
                    throw new IOException("Simulated real bundle journal finalization save failure");
                }
                return Task.CompletedTask;
            };

            var bundleResult = await manager.ImportGamFileAsync(bundlePreview, singleAssetName: null, confirmedImpact: bundleImpact);
            Assert.True(bundleResult.RuntimeApplySkipped);
            Assert.Contains("100", new GmodAddonStateStore(gmodRootPath).ReadSnapshot().DisabledIds);

            manager.RuntimeWriteObserver = null;
            manager.BeforeConfigurationSaveForTestingAsync = null;
            Assert.True(await manager.UndoLastActionAsync());
            Assert.False(manager.AssetNameExists("Bundle Real Finalize Fail"));
            Assert.DoesNotContain("100", new GmodAddonStateStore(gmodRootPath).ReadSnapshot().DisabledIds);
        }
        finally
        {
            manager.RuntimeWriteObserver = null;
            manager.BeforeConfigurationSaveForTestingAsync = null;
        }
    }

    [Fact]
    public async Task GamImport_ConsumedUndoMidFlightAndThrowingPostCommitSink_DoesNotMutatePoppedUndoAndReloadsCleanly()
    {
        var throwPostCommit = false;
        var errorHandler = new ConfigurableErrorHandler
        {
            OnHandleInfo = (_, _) =>
            {
                if (throwPostCommit)
                {
                    throw new InvalidOperationException("Simulated throwing info sink after .gam import commit");
                }
            },
            OnHandleWarning = (_, _) =>
            {
                if (throwPostCommit)
                {
                    throw new InvalidOperationException("Simulated throwing warning sink after .gam import commit");
                }
            }
        };

        using var manager = CreateManager(errorHandler);
        await manager.InitializeAsync();
        new GmodAddonStateStore(gmodRootPath).WriteDisabledIds([]);

        var gamPath = Path.Combine(rootPath, "consumed-undo-import.gam");
        await new GamAssetFileService().WriteAsync(
            gamPath,
            new GamAssetDocument(
                "Consumed Undo Asset",
                GamAssetDocumentState.Excluded,
                GamAssetDocumentMembership.Fixed(["100"])));
        var preview = await manager.PreviewGamFileImportAsync(gamPath);
        var impact = manager.PreviewGamImportRuntimeImpact(preview);
        Assert.Single(impact.Changes);

        bool undoAvailableDuringRuntimeWrite = true;
        manager.RuntimeWriteObserver = _ =>
        {
            // While post-commit runtime apply is in flight, the pending import UndoAction
            // must not be exposed prematurely with an empty AffectedAddonIds scope.
            undoAvailableDuringRuntimeWrite = manager.GetUndoManager().CanUndo;
            throwPostCommit = true;
        };

        try
        {
            var result = await manager.ImportGamFileAsync(preview, singleAssetName: null, confirmedImpact: impact);
            Assert.False(result.RuntimeApplySkipped);
            Assert.Single(result.Assets);
            Assert.False(undoAvailableDuringRuntimeWrite);
            Assert.True(manager.GetUndoManager().CanUndo);

            // Executing real UndoLastActionAsync after import completes must remove the
            // imported asset AND restore addonnomount.txt back to enabled.
            throwPostCommit = false;
            manager.RuntimeWriteObserver = null;
            Assert.Contains("100", new GmodAddonStateStore(gmodRootPath).ReadSnapshot().DisabledIds);
            var undone = await manager.UndoLastActionAsync();
            Assert.True(undone);
            Assert.DoesNotContain("100", new GmodAddonStateStore(gmodRootPath).ReadSnapshot().DisabledIds);

            using var reloaded = CreateManager();
            await reloaded.InitializeAsync();
            Assert.False(reloaded.AssetNameExists("Consumed Undo Asset"));
        }
        finally
        {
            throwPostCommit = false;
            manager.RuntimeWriteObserver = null;
        }
    }

    [Fact]
    public async Task ApplyAssetDefaultStateAsync_GmodDisabledFailedSave_NonOwningSavePreservesCommittedState()
    {
        using var manager = CreateManager();
        await manager.InitializeAsync();

        var gmodDisabled = manager.GetConfiguration().Assets.First(a => a.Id == SystemAssetDefinitions.GmodDisabledId);
        Assert.Equal(AddonState.Disabled, gmodDisabled.State);

        var owningSaveEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowOwningSaveFail = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var saveCallCount = 0;

        manager.BeforeConfigurationSaveForTestingAsync = async () =>
        {
            var call = Interlocked.Increment(ref saveCallCount);
            if (call == 1)
            {
                owningSaveEntered.TrySetResult(true);
                await allowOwningSaveFail.Task;
                throw new IOException("Simulated failure saving GMod Disabled state change");
            }
        };

        var stateChangeTask = Assert.ThrowsAsync<IOException>(
            () => manager.ApplyAssetDefaultStateAsync(SystemAssetDefinitions.GmodDisabledId, AddonState.Excluded));
        await owningSaveEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Queue a non-owning save while GMod Disabled's provisional State=Excluded mutation is uncommitted.
        var nonOwningSaveTask = manager.SaveConfigurationImmediatelyAsync();
        await Task.Delay(50);

        allowOwningSaveFail.TrySetResult(true);
        await stateChangeTask;
        await nonOwningSaveTask.WaitAsync(TimeSpan.FromSeconds(5));

        manager.BeforeConfigurationSaveForTestingAsync = null;
        Assert.Equal(AddonState.Disabled, gmodDisabled.State);

        using var reloaded = CreateManager();
        await reloaded.InitializeAsync();
        var reloadedGmodDisabled = reloaded.GetConfiguration().Assets.First(a => a.Id == SystemAssetDefinitions.GmodDisabledId);
        Assert.Equal(AddonState.Disabled, reloadedGmodDisabled.State);
    }

    [Fact]
    public async Task SaveConfiguration_WithSingleThreadUiSyncContext_DoesNotDeadlockAcrossConcurrentSaveAndRuntimeApply()
    {
        using var manager = CreateManager();
        await manager.InitializeAsync();
        var asset = await manager.CreateAssetAsync("UI Sync Context Asset");
        await manager.AddAddonsToAssetBatchAsync(asset.Id, ["100"]);
        new GmodAddonStateStore(gmodRootPath).WriteDisabledIds([]);

        var uiCompleted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var uiThread = new Thread(() =>
        {
            using var syncContext = new SingleThreadPumpSynchronizationContext();
            SynchronizationContext.SetSynchronizationContext(syncContext);
            try
            {
                var task1 = manager.ApplyAssetDefaultStateAsync(asset.Id, AddonState.Excluded);
                var task2 = manager.UpdateAddonStatesAsync();
                var combined = Task.WhenAll(task1, task2);
                combined.ContinueWith(_ => syncContext.Complete(), TaskScheduler.Default);
                syncContext.RunLoop();
                combined.GetAwaiter().GetResult();
                uiCompleted.TrySetResult(true);
            }
            catch (Exception ex)
            {
                uiCompleted.TrySetException(ex);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(null);
            }
        })
        {
            IsBackground = true
        };

        uiThread.Start();
        await uiCompleted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains("100", new GmodAddonStateStore(gmodRootPath).ReadSnapshot().DisabledIds);
    }

    [Fact]
    public async Task RollbackFaultedLatch_RefusesRuntimeJournalAndNoMountWrite_UntilReload()
    {
        using var manager = CreateManager();
        await manager.InitializeAsync();
        var asset = await manager.CreateAssetAsync("Faulted Latch Runtime Guard");
        await manager.AddAddonsToAssetBatchAsync(asset.Id, ["100"]);
        new GmodAddonStateStore(gmodRootPath).WriteDisabledIds([]);

        // Trigger a save failure AND a rollback failure to latch _configurationRollbackFaulted = true.
        manager.BeforeConfigurationSaveForTestingAsync = () =>
            throw new IOException("Simulated save failure to trigger rollback fault");
        manager.BeforeRollbackRestoreForTesting = () =>
            throw new InvalidOperationException("Simulated rollback failure to latch fault state");

        await Assert.ThrowsAsync<IOException>(
            () => manager.ApplyAssetDefaultStateAsync(asset.Id, AddonState.Excluded));

        manager.BeforeConfigurationSaveForTestingAsync = null;
        manager.BeforeRollbackRestoreForTesting = null;

        // While faulted, runtime updates must refuse to write addonnomount.txt without a durable journal.
        var appliedWhileFaulted = await manager.UpdateAddonStatesAsync();
        Assert.False(appliedWhileFaulted);
        Assert.DoesNotContain("100", new GmodAddonStateStore(gmodRootPath).ReadSnapshot().DisabledIds);

        // Reloading configuration clears the faulted latch and restores normal runtime writes.
        await manager.LoadConfigurationAsync();
        await manager.ApplyAssetDefaultStateAsync(asset.Id, AddonState.Excluded);
        Assert.Contains("100", new GmodAddonStateStore(gmodRootPath).ReadSnapshot().DisabledIds);
    }

    [Fact]
    public async Task ResetManagerAsync_PreSavePreparationFailure_RollsBackAndRestoresPendingDebounce()
    {
        using var manager = CreateManager();
        await manager.InitializeAsync();
        var customAsset = await manager.CreateAssetAsync("Survives Reset Prep Failure");
        var pendingIntent = new GmodDisabledAddonReconciliationService().CreatePendingWrite(
            new Dictionary<string, bool> { ["100"] = false },
            new Dictionary<string, bool> { ["100"] = true },
            DateTime.UtcNow,
            new GmodAddonStateStore(gmodRootPath).NoMountFilePath);
        manager.GetConfiguration().PendingGamRuntimeWrite = pendingIntent;
        manager.GetConfiguration().AddonMetadata["100"] = new WorkshopAddon("100", Path.Combine(workshopPath, "100"))
        {
            Title = "Favorite Addon",
            IsFavorite = true
        };
        await manager.SaveConfigurationImmediatelyAsync();

        // Schedule a pending debounced save (with a marker mutation) so Reset's full-config
        // transaction cancels it and must re-arm it upon rollback.
        var debouncedSaveFired = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.BeforeConfigurationSaveForTestingAsync = () =>
        {
            debouncedSaveFired.TrySetResult(true);
            return Task.CompletedTask;
        };
        await manager.SaveConfigurationAsync();

        manager.BeforeResetSavePreparationForTesting = () =>
            throw new InvalidOperationException("Simulated failure during Reset preparation");

        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => manager.ResetManagerAsync());

            // Pre-save preparation failure must trigger full RAM rollback (not bare Dispose release).
            Assert.Contains(manager.GetConfiguration().Assets, a => a.Id == customAsset.Id);
            Assert.NotNull(manager.GetConfiguration().PendingGamRuntimeWrite);
            Assert.Equal(pendingIntent.OperationId, manager.GetConfiguration().PendingGamRuntimeWrite!.OperationId);
            Assert.True(manager.GetConfiguration().AddonMetadata["100"].IsFavorite);

            // Canceled pending debounced save must be re-armed and eventually fire.
            await debouncedSaveFired.Task.WaitAsync(TestWaitTimeout);
        }
        finally
        {
            manager.BeforeResetSavePreparationForTesting = null;
            manager.BeforeConfigurationSaveForTestingAsync = null;
        }
    }

    [Fact]
    public async Task ConfigurationRollbackFault_PreservesImmutableBaselineRejectsNewWritersAndRecoversOnlyOnReload()
    {
        using var manager = CreateManager();
        await manager.InitializeAsync();
        var baselineAsset = await manager.CreateAssetAsync("Clean Baseline Asset");
        var configPath = Path.Combine(manager.GetManagerPath(), "config.json");

        // Cause save failure AND rollback failure so _configurationRollbackFaulted latches.
        var failNextSave = true;
        manager.BeforeConfigurationSaveForTestingAsync = () =>
        {
            if (failNextSave)
            {
                failNextSave = false;
                throw new IOException("Simulated owner save failure");
            }
            return Task.CompletedTask;
        };
        manager.BeforeRollbackRestoreForTesting = () =>
            throw new InvalidOperationException("Simulated rollback failure");

        try
        {
            await Assert.ThrowsAsync<IOException>(() => manager.CreateAssetAsync("Dirty Uncommitted Asset"));
            manager.BeforeRollbackRestoreForTesting = null;

            // Dirty asset remains in RAM because rollback threw, but fault latch must reject new mutations.
            Assert.Contains(manager.GetConfiguration().Assets, a => a.Name == "Dirty Uncommitted Asset");
            await Assert.ThrowsAsync<InvalidOperationException>(() => manager.CreateAssetAsync("Second Writer Blocked"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => manager.ResetManagerAsync());

            // A non-owning save must serialize the immutable clean baseline overlay and NOT clear the fault latch.
            await manager.SaveConfigurationImmediatelyAsync();
            var diskAfterNonOwner = JsonConvert.DeserializeObject<Configuration>(await File.ReadAllTextAsync(configPath))!;
            Assert.Contains(diskAfterNonOwner.Assets, a => a.Id == baselineAsset.Id);
            Assert.DoesNotContain(diskAfterNonOwner.Assets, a => a.Name == "Dirty Uncommitted Asset");

            // Fault latch must STILL reject new writers until verified reload from disk.
            await Assert.ThrowsAsync<InvalidOperationException>(() => manager.CreateAssetAsync("Still Blocked After Non-Owner Save"));

            // Verified durable reload clears the fault latch and restores clean baseline into RAM.
            await manager.LoadConfigurationAsync();
            Assert.DoesNotContain(manager.GetConfiguration().Assets, a => a.Name == "Dirty Uncommitted Asset");
            var recoveredAsset = await manager.CreateAssetAsync("Recovered After Reload");
            Assert.Contains(manager.GetConfiguration().Assets, a => a.Id == recoveredAsset.Id);
        }
        finally
        {
            manager.BeforeRollbackRestoreForTesting = null;
            manager.BeforeConfigurationSaveForTestingAsync = null;
        }
    }

    [Fact]
    public async Task CaptureRuntimeApplyGenerationProvider_AndScanMembershipCallbacks_ReenterWithoutDeadlock()
    {
        // Part 1: CaptureRuntimeApplyGenerationProvider re-entering L1 & L2 during Reset, UpdateAddonStates, and ApplyPendingRuntimeStates.
        using (var manager = CreateManager())
        {
            await manager.InitializeAsync();
            var asset = await manager.CreateAssetAsync("Capture Provider Asset");
            await manager.AddAddonsToAssetBatchAsync(asset.Id, ["100"]);
            await manager.ApplyAssetDefaultStateAsync(asset.Id, AddonState.Enabled);

            var captureCalls = 0;
            var markerGuid = Guid.NewGuid();
            manager.CaptureRuntimeApplyGenerationProvider = () =>
            {
                if (Interlocked.Increment(ref captureCalls) <= 3)
                {
                    manager.CreateAsset($"Capture Reentry {captureCalls}");
                }
                return markerGuid;
            };

            try
            {
                await manager.ResetManagerAsync().WaitAsync(TestWaitTimeout);
                Assert.True(captureCalls >= 1);

                var updateResult = await manager.UpdateAddonStatesWithResultAsync().WaitAsync(TestWaitTimeout);
                Assert.True(updateResult.Succeeded);
                Assert.Contains(manager.GetConfiguration().Assets, a => a.Name.StartsWith("Capture Reentry", StringComparison.Ordinal));

                var pendingAttempt = await manager.ApplyPendingRuntimeStatesAsync(Guid.NewGuid(), null).WaitAsync(TestWaitTimeout);
                Assert.Null(pendingAttempt);
                Assert.True(captureCalls >= 3);
            }
            finally
            {
                manager.CaptureRuntimeApplyGenerationProvider = null;
            }
        }

        // Part 2: QueueRuntimeApplyProvider invoked by ScanWorkshopFolderAsync & ScanForNewAddonsAsync re-entering scan gate.
        using (var manager = CreateManager())
        {
            await manager.InitializeAsync();
            // Establish a subscription baseline with only "100" known so "200" is observed as newly subscribed.
            manager.GetConfiguration().SubscriptionBaselineInitialized = true;
            manager.GetConfiguration().KnownSubscribedAddonIds = ["100"];
            await manager.SaveConfigurationImmediatelyAsync();
            manager.GmodRunningProvider = () => true;

            var reenteredScan = false;
            var queueCalled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            manager.QueueRuntimeApplyProvider = () =>
            {
                if (!reenteredScan)
                {
                    reenteredScan = true;
                    // Re-entering both ScanForNewAddonsAsync and ScanWorkshopFolderAsync must NOT deadlock on _workshopScanGate.
                    manager.InvalidateWorkshopScanCache();
                    manager.ScanForNewAddonsAsync().WaitAsync(TestWaitTimeout).GetAwaiter().GetResult();
                    manager.ScanWorkshopFolderAsync().WaitAsync(TestWaitTimeout).GetAwaiter().GetResult();
                    queueCalled.TrySetResult(true);
                }
            };

            try
            {
                await manager.ScanWorkshopFolderAsync().WaitAsync(TestWaitTimeout);
                await queueCalled.Task.WaitAsync(TestWaitTimeout);
                Assert.True(reenteredScan);
            }
            finally
            {
                manager.QueueRuntimeApplyProvider = null;
                manager.GmodRunningProvider = () => false;
            }
        }
    }

    [Fact]
    public async Task WorkshopScan_IdentityMismatchSkipsPruningAndAtomicQuarantineCleansOnlyVerifiedOrphans()
    {
        // Addon 250 (unsubscribed): concurrently replaced in AddonMetadata during detached scan (identity mismatch -> must NOT be pruned or deleted).
        // Addon 300 (unsubscribed): genuine unsubscribed orphan with old empty managed dir + thumbnail -> MUST be quarantined under L1 & deleted outside L1.
        // Addon 400 (unsubscribed): unsubscribed orphan whose managed file is written AFTER scan starts -> uncertain timestamp -> must NOT be deleted.
        var oldUtc = DateTime.UtcNow.AddMinutes(-5);
        var reinsertTriggered = false;
        var root2 = Path.Combine(rootPath, "b3-e2e");
        var app2 = Path.Combine(root2, "appdata");
        Directory.CreateDirectory(app2);

        AddonManager? managerRef = null;
        string? gma400Path = null;
        var hookErrorHandler = new ConfigurableErrorHandler
        {
            OnHandleInfo = (msg, ctx) =>
            {
                if (!reinsertTriggered &&
                    managerRef != null &&
                    gma400Path != null &&
                    ctx == "CleanupDeletedWorkshopAddons" &&
                    msg.Contains("250"))
                {
                    reinsertTriggered = true;
                    managerRef.GetConfiguration().AddonMetadata["250"] = new WorkshopAddon("250", Path.Combine(workshopPath, "250"))
                    {
                        Title = "Concurrently Reinserted 250"
                    };
                    File.WriteAllBytes(gma400Path, [7, 8, 9]);
                    File.SetLastWriteTimeUtc(gma400Path, DateTime.UtcNow.AddSeconds(10));
                }
            }
        };

        using var manager2 = new AddonManager(new AddonManagerOptions
        {
            CustomWorkshopPath = workshopPath,
            CustomAppDataPath = app2,
            CustomGmodInstallPath = gmodRootPath,
            CustomGmodCachePath = gmodCachePath,
            CustomWorkshopCacheFilePaths = [manifestPath],
            DisableCacheScan = true,
            DisableMode = DisableMode.Soft,
            ErrorHandler = hookErrorHandler,
            ScanCacheTtl = TimeSpan.Zero
        })
        {
            StateMatchTimeout = TimeSpan.Zero,
            GmodRunningProvider = () => false
        };
        managerRef = manager2;
        await manager2.InitializeAsync();

        var addonsRoot2 = Path.Combine(manager2.GetManagerPath(), "addons");
        var thumbRoot2 = Path.Combine(manager2.GetManagerPath(), "thumbnails");
        Directory.CreateDirectory(addonsRoot2);
        Directory.CreateDirectory(thumbRoot2);
        var dir250 = Path.Combine(addonsRoot2, "250");
        var dir300_2 = Path.Combine(addonsRoot2, "300");
        gma400Path = Path.Combine(addonsRoot2, "400.gma");
        var thumb300_2 = Path.Combine(thumbRoot2, "300_thumb.jpg");
        Directory.CreateDirectory(dir250);
        Directory.CreateDirectory(dir300_2);
        await File.WriteAllBytesAsync(thumb300_2, [1, 2, 3]);
        Directory.SetLastWriteTimeUtc(dir300_2, oldUtc);
        File.SetLastWriteTimeUtc(thumb300_2, oldUtc);

        var cfg2 = manager2.GetConfiguration();
        cfg2.RetainMissingAssetReferences = true;
        cfg2.AddonMetadata["250"] = new WorkshopAddon("250", Path.Combine(workshopPath, "250")) { Title = "Old 250" };
        cfg2.AddonMetadata["300"] = new WorkshopAddon("300", Path.Combine(workshopPath, "300")) { Title = "Orphan 300" };
        cfg2.AddonMetadata["400"] = new WorkshopAddon("400", Path.Combine(workshopPath, "400")) { Title = "Uncertain 400" };
        await manager2.SaveConfigurationImmediatelyAsync();

        await manager2.ScanWorkshopFolderAsync();

        Assert.True(reinsertTriggered);
        // 250 had identity change -> NOT pruned, managed dir preserved.
        Assert.True(manager2.GetConfiguration().AddonMetadata.ContainsKey("250"));
        Assert.Equal("Concurrently Reinserted 250", manager2.GetConfiguration().AddonMetadata["250"].Title);
        Assert.True(Directory.Exists(dir250));
        // 300 was a verified old orphan -> pruned, quarantined under L1, deleted outside L1, no leftover quarantine folder.
        Assert.False(manager2.GetConfiguration().AddonMetadata.ContainsKey("300"));
        Assert.False(Directory.Exists(dir300_2));
        Assert.False(File.Exists(thumb300_2));
        Assert.False(Directory.Exists(Path.Combine(addonsRoot2, AddonManager.CleanupQuarantineDirectoryName)));
        // 400.gma had a timestamp newer than scan start -> skipped as uncertain and preserved on disk.
        Assert.True(File.Exists(gma400Path));
    }

    [Fact]
    public async Task TryGetSubscribedAddonIdSet_IsPure_AndFailedScanRollbackNeverClobbersNewerPendingDownloadObservation()
    {
        using var manager = CreateManager();
        await manager.InitializeAsync();
        await manager.ScanWorkshopFolderAsync();
        // Fixture manifest lists 100 & 200 in SubscribedIds (none downloaded on disk -> 2 pending downloads).
        Assert.Equal(2, manager.PendingDownloadCount);

        // Update workshop manifest to list 4 subscribed addons with only 100 installed in ACF (3 pending in ACF).
        await File.WriteAllTextAsync(
            manifestPath,
            """
            "AppWorkshop"
            {
                "WorkshopItemsInstalled"
                {
                    "100" { "size" "1" }
                }
                "WorkshopItemDetails"
                {
                    "100" { "subscribedby" "76561198000000000" }
                    "200" { "subscribedby" "76561198000000000" }
                    "300" { "subscribedby" "76561198000000000" }
                    "400" { "subscribedby" "76561198000000000" }
                }
            }
            """);

        // Pure subscription query via CaptureState (TryGetSubscribedAddonIdSet) must NOT mutate PendingDownloadCount.
        _ = manager.CaptureState();
        Assert.Equal(2, manager.PendingDownloadCount);

        // While the failing scan is inside its L1 transaction (before acquiring L3), run
        // RefreshGmodDisabledAddonsFromRuntimeAsync (L2->L3) to publish the newer ACF observation (3),
        // then fail the scan save and verify rollback NEVER overwrites PendingDownloadCount back to 2.
        var concurrentRefreshRan = false;
        var failScanSave = false;
        manager.OnProvisionalSaveQueuedForTesting = () =>
        {
            if (!concurrentRefreshRan)
            {
                concurrentRefreshRan = true;
                manager.RefreshGmodDisabledAddonsFromRuntimeAsync().WaitAsync(TestWaitTimeout).GetAwaiter().GetResult();
                Assert.Equal(3, manager.PendingDownloadCount);
                failScanSave = true;
            }
        };
        manager.BeforeConfigurationSaveForTestingAsync = () =>
        {
            if (failScanSave)
            {
                failScanSave = false;
                throw new IOException("Simulated scan save failure");
            }
            return Task.CompletedTask;
        };

        try
        {
            manager.InvalidateWorkshopScanCache();
            await Assert.ThrowsAsync<IOException>(() => manager.ScanWorkshopFolderAsync());
            Assert.True(concurrentRefreshRan);
            Assert.Equal(3, manager.PendingDownloadCount);
        }
        finally
        {
            manager.OnProvisionalSaveQueuedForTesting = null;
            manager.BeforeConfigurationSaveForTestingAsync = null;
        }

        // A committed scan publishes the authoritative pending download count (4 when none are installed in ACF or on disk).
        await File.WriteAllTextAsync(
            manifestPath,
            """
            "AppWorkshop"
            {
                "WorkshopItemsInstalled"
                {
                }
                "WorkshopItemDetails"
                {
                    "100" { "subscribedby" "76561198000000000" }
                    "200" { "subscribedby" "76561198000000000" }
                    "300" { "subscribedby" "76561198000000000" }
                    "400" { "subscribedby" "76561198000000000" }
                }
            }
            """);
        manager.InvalidateWorkshopScanCache();
        await manager.ScanWorkshopFolderAsync();
        Assert.Equal(4, manager.PendingDownloadCount);
    }

    [Fact]
    public async Task TryQueueRecoveredRuntimeApplyAsync_StaleRecoveryClearsOwnMarkerAndPreservesNewerBreadcrumb()
    {
        using var manager = CreateManager();
        await manager.InitializeAsync();
        var store = new GmodAddonStateStore(gmodRootPath);
        store.WriteDisabledIds([]);

        var reconciliation = new GmodDisabledAddonReconciliationService();
        var op1 = reconciliation.CreatePendingWrite(
            new Dictionary<string, bool> { ["100"] = false },
            new Dictionary<string, bool> { ["100"] = true },
            DateTime.UtcNow,
            store.NoMountFilePath);
        manager.GetConfiguration().PendingGamRuntimeWrite = op1;
        await manager.SaveConfigurationImmediatelyAsync();

        var staleGuid = Guid.NewGuid();
        var clearedGuids = new List<Guid>();
        var queueEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseQueue = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        manager.QueueRuntimeApplyTrackedProvider = _ =>
        {
            queueEntered.TrySetResult(true);
            releaseQueue.Task.WaitAsync(TestWaitTimeout).GetAwaiter().GetResult();
            return staleGuid;
        };
        manager.ClearRuntimeApplyIfGenerationProvider = guid =>
        {
            clearedGuids.Add(guid);
            return true;
        };

        Task<bool>? refreshTask = null;
        try
        {
            refreshTask = Task.Run(() => manager.RefreshGmodDisabledAddonsFromRuntimeAsync());
            await queueEntered.Task.WaitAsync(TestWaitTimeout);

            // Replace op1 with a newer op2 while op1's recovery queue callback is paused outside L2.
            var op2 = reconciliation.CreatePendingWrite(
                new Dictionary<string, bool> { ["100"] = true },
                new Dictionary<string, bool> { ["100"] = false },
                DateTime.UtcNow,
                store.NoMountFilePath);
            manager.GetConfiguration().PendingGamRuntimeWrite = op2;

            releaseQueue.TrySetResult(true);
            await refreshTask.WaitAsync(TestWaitTimeout);

            // Stale op1 recovery must CAS-clear its own staleGuid AND leave newer op2 intact.
            Assert.Contains(staleGuid, clearedGuids);
            Assert.NotNull(manager.GetConfiguration().PendingGamRuntimeWrite);
            Assert.Equal(op2.OperationId, manager.GetConfiguration().PendingGamRuntimeWrite!.OperationId);
        }
        finally
        {
            releaseQueue.TrySetResult(true);
            manager.QueueRuntimeApplyTrackedProvider = null;
            manager.ClearRuntimeApplyIfGenerationProvider = null;
            if (refreshTask != null) { try { await refreshTask.WaitAsync(TestWaitTimeout); } catch { } }
        }
    }

    [Fact]
    public async Task WorkshopScan_NonRetainModePreservesConcurrentlyReinsertedMetadataAndAssetReference()
    {
        var reinsertTriggered = false;
        var rootNonRetain = Path.Combine(rootPath, "b3-nonretain");
        var appNonRetain = Path.Combine(rootNonRetain, "appdata");
        Directory.CreateDirectory(appNonRetain);

        AddonManager? managerRef = null;
        string? customAssetId = null;
        var hookErrorHandler = new ConfigurableErrorHandler
        {
            OnHandleInfo = (msg, ctx) =>
            {
                if (!reinsertTriggered &&
                    managerRef != null &&
                    customAssetId != null &&
                    ctx == "CleanupDeletedWorkshopAddons" &&
                    msg.Contains("250"))
                {
                    reinsertTriggered = true;
                    // Concurrently replace 250's metadata AND add 250 to customAsset during detached scan I/O.
                    managerRef.GetConfiguration().AddonMetadata["250"] = new WorkshopAddon("250", Path.Combine(workshopPath, "250"))
                    {
                        Title = "Concurrently Reinserted NonRetain 250"
                    };
                    var liveAsset = managerRef.GetConfiguration().Assets.Single(a => a.Id == customAssetId);
                    liveAsset.AddAddon("250");
                }
            }
        };

        using var manager = new AddonManager(new AddonManagerOptions
        {
            CustomWorkshopPath = workshopPath,
            CustomAppDataPath = appNonRetain,
            CustomGmodInstallPath = gmodRootPath,
            CustomGmodCachePath = gmodCachePath,
            CustomWorkshopCacheFilePaths = [manifestPath],
            DisableCacheScan = true,
            DisableMode = DisableMode.Soft,
            ErrorHandler = hookErrorHandler,
            ScanCacheTtl = TimeSpan.Zero
        })
        {
            StateMatchTimeout = TimeSpan.Zero,
            GmodRunningProvider = () => false
        };
        managerRef = manager;
        await manager.InitializeAsync();

        var customAsset = await manager.CreateAssetAsync("NonRetain Concurrent Asset");
        customAssetId = customAsset.Id;
        var cfg = manager.GetConfiguration();
        Assert.False(cfg.RetainMissingAssetReferences);
        cfg.AddonMetadata["250"] = new WorkshopAddon("250", Path.Combine(workshopPath, "250")) { Title = "Old 250" };
        cfg.AddonMetadata["300"] = new WorkshopAddon("300", Path.Combine(workshopPath, "300")) { Title = "Stale 300" };
        await manager.SaveConfigurationImmediatelyAsync();

        await manager.ScanWorkshopFolderAsync();

        Assert.True(reinsertTriggered);
        // Even with RetainMissingAssetReferences == false, concurrently replaced metadata & newly added asset ref survive.
        Assert.True(manager.GetConfiguration().AddonMetadata.ContainsKey("250"));
        Assert.Equal("Concurrently Reinserted NonRetain 250", manager.GetConfiguration().AddonMetadata["250"].Title);
        Assert.Contains("250", customAsset.Addons);
        // Unchanged unsubscribed stale metadata 300 IS still pruned cleanly.
        Assert.False(manager.GetConfiguration().AddonMetadata.ContainsKey("300"));
    }

    [Fact]
    public async Task WorkshopScan_AtomicQuarantineRejectsReparsePointManagedDirectory()
    {
        using var manager = CreateManager();
        await manager.InitializeAsync();

        var addonsRoot = Path.Combine(manager.GetManagerPath(), "addons");
        Directory.CreateDirectory(addonsRoot);
        var victimDir = Path.Combine(rootPath, "external-victim-target");
        Directory.CreateDirectory(victimDir);
        var victimSentinel = Path.Combine(victimDir, "keep-me.txt");
        await File.WriteAllTextAsync(victimSentinel, "must not be deleted");

        var junctionPath = Path.Combine(addonsRoot, "500");
        new JunctionService().CreateJunction(junctionPath, victimDir);
        Assert.True((File.GetAttributes(junctionPath) & FileAttributes.ReparsePoint) != 0);

        // Age timestamps so only the reparse-point check rejects quarantine.
        var oldUtc = DateTime.UtcNow.AddMinutes(-5);
        Directory.SetLastWriteTimeUtc(victimDir, oldUtc);
        File.SetLastWriteTimeUtc(victimSentinel, oldUtc);

        var cfg = manager.GetConfiguration();
        cfg.AddonMetadata["500"] = new WorkshopAddon("500", Path.Combine(workshopPath, "500"))
        {
            Title = "Reparse Orphan 500",
            IsGmaFile = true
        };
        await manager.SaveConfigurationImmediatelyAsync();

        try
        {
            await manager.ScanWorkshopFolderAsync();

            // Reparse point must NOT be quarantined or deleted, and victim target must remain untouched.
            Assert.True(Directory.Exists(junctionPath));
            Assert.True(File.Exists(victimSentinel));
            Assert.Equal("must not be deleted", await File.ReadAllTextAsync(victimSentinel));
        }
        finally
        {
            if (Directory.Exists(junctionPath))
            {
                new JunctionService().RemoveJunction(junctionPath);
            }
        }
    }

    [Fact]
    public async Task LoadConfigurationAsync_SerializesBehindActiveTransactionAndPreservesStateOnCorruptDisk()
    {
        using var manager = CreateManager();
        await manager.InitializeAsync();
        await manager.CreateAssetAsync("Initial Asset");
        var configPath = Path.Combine(manager.GetManagerPath(), "config.json");
        var backupPath = configPath + ".bak";

        // Part 1: Concurrent LoadConfigurationAsync must serialize behind an in-flight CreateAssetAsync
        // and observe the freshly committed asset rather than a stale pre-commit snapshot.
        var savePaused = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSave = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pauseFirstSave = true;
        manager.BeforeConfigurationSaveForTestingAsync = async () =>
        {
            if (pauseFirstSave)
            {
                pauseFirstSave = false;
                savePaused.TrySetResult(true);
                await releaseSave.Task.WaitAsync(TestWaitTimeout);
            }
        };

        Task<Asset>? createTask = null;
        Task? reloadTask = null;
        try
        {
            createTask = manager.CreateAssetAsync("Committed Before Reload");
            await savePaused.Task.WaitAsync(TestWaitTimeout);

            reloadTask = manager.LoadConfigurationAsync();
            // LoadConfigurationAsync must wait behind L1/L2/L3 while createTask is paused mid-save.
            await Task.Delay(50);
            Assert.False(reloadTask.IsCompleted);

            releaseSave.TrySetResult(true);
            await createTask.WaitAsync(TestWaitTimeout);
            await reloadTask.WaitAsync(TestWaitTimeout);

            Assert.Contains(manager.GetConfiguration().Assets, a => a.Name == "Committed Before Reload");
        }
        finally
        {
            releaseSave.TrySetResult(true);
            manager.BeforeConfigurationSaveForTestingAsync = null;
            if (createTask != null) { try { await createTask.WaitAsync(TestWaitTimeout); } catch { } }
            if (reloadTask != null) { try { await reloadTask.WaitAsync(TestWaitTimeout); } catch { } }
        }

        // Part 2: Corrupt disk with no readable backup must fail detached parse and leave live RAM intact.
        if (File.Exists(backupPath))
        {
            File.Delete(backupPath);
        }
        await File.WriteAllTextAsync(configPath, "{ not valid json");

        await Assert.ThrowsAnyAsync<Exception>(() => manager.LoadConfigurationAsync());
        Assert.Contains(manager.GetConfiguration().Assets, a => a.Name == "Committed Before Reload");
    }

    private AddonManager CreateManager(IErrorHandler? errorHandler = null)
    {
        return new AddonManager(new AddonManagerOptions
        {
            CustomWorkshopPath = workshopPath,
            CustomAppDataPath = appDataPath,
            CustomGmodInstallPath = gmodRootPath,
            CustomGmodCachePath = gmodCachePath,
            CustomWorkshopCacheFilePaths = [manifestPath],
            DisableCacheScan = true,
            DisableMode = DisableMode.Soft,
            ErrorHandler = errorHandler,
            ScanCacheTtl = TimeSpan.Zero
        })
        {
            StateMatchTimeout = TimeSpan.Zero,
            GmodRunningProvider = () => false
        };
    }

    private static byte[] BuildMinimalGmaWithTitle(string title)
    {
        using var ms = new MemoryStream();
        using var writer = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        writer.Write(Encoding.ASCII.GetBytes("GMAD")); // 4-byte magic
        writer.Write((byte)3); // format version
        writer.Write((ulong)0); // steamid
        writer.Write((ulong)0); // timestamp
        writer.Write((byte)0); // required content empty null-terminated
        writer.Write(Encoding.UTF8.GetBytes(title));
        writer.Write((byte)0); // title null terminator
        writer.Write((byte)0); // description null terminator
        writer.Write((byte)0); // author null terminator
        writer.Write((int)1); // addon version
        writer.Write((uint)0); // end of file entries
        writer.Flush();
        return ms.ToArray();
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

    private sealed class DelegateProgress<T> : IProgress<T>
    {
        private readonly Action<T> _callback;

        public DelegateProgress(Action<T> callback)
        {
            _callback = callback;
        }

        public void Report(T value) => _callback(value);
    }

    private sealed class SingleThreadPumpSynchronizationContext : SynchronizationContext, IDisposable
    {
        private readonly System.Collections.Concurrent.BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = new();

        public override void Post(SendOrPostCallback d, object? state)
        {
            if (!_queue.IsAddingCompleted)
            {
                try
                {
                    _queue.Add((d, state));
                }
                catch (InvalidOperationException)
                {
                }
            }
        }

        public void Complete() => _queue.CompleteAdding();

        public void RunLoop()
        {
            foreach (var (callback, state) in _queue.GetConsumingEnumerable())
            {
                callback(state);
            }
        }

        public void Dispose() => _queue.Dispose();
    }

    private sealed class ConfigurableErrorHandler : IErrorHandler
    {
        public Action<string, string>? OnHandleInfo { get; set; }
        public Action<string, string>? OnHandleWarning { get; set; }
        public Action<Exception, string, ErrorSeverity>? OnHandleError { get; set; }

        public void HandleError(Exception ex, string context, ErrorSeverity severity = ErrorSeverity.Error)
        {
            OnHandleError?.Invoke(ex, context, severity);
        }

        public void HandleWarning(string message, string context)
        {
            OnHandleWarning?.Invoke(message, context);
        }

        public void HandleInfo(string message, string context)
        {
            OnHandleInfo?.Invoke(message, context);
        }
    }
}
