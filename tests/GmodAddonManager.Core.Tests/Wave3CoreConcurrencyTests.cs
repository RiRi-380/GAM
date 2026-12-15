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
        manifestPath = Path.Combine(rootPath, "steamapps", "workshop", "appworkshop_4000.acf");
        Directory.CreateDirectory(workshopPath);
        Directory.CreateDirectory(appDataPath);
        Directory.CreateDirectory(Path.Combine(gmodRootPath, "garrysmod", "cfg"));
        WorkshopManifestTestData.Write(rootPath, "100", "200");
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

            var createStarted = new ManualResetEventSlim(false);
            syncCreateTask = Task.Run(() =>
            {
                createStarted.Set();
                manager.CreateAsset("Shared Name");
            });
            Assert.True(createStarted.Wait(TestWaitTimeout));

            // Allow the background thread to reach assetStatesGate.Wait(), then verify it stays blocked.
            await Task.Delay(50);
            Assert.False(syncCreateTask.IsCompleted);
            Assert.DoesNotContain(
                manager.GetConfiguration().Assets,
                a => string.Equals(a.Name, "Shared Name", StringComparison.OrdinalIgnoreCase));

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
            var topUndo = manager.GetUndoManager().PeekLastAction();
            Assert.NotNull(topUndo);
            Assert.Equal(UndoActionType.AddonAddedToAsset, topUndo!.Type);
            Assert.Equal(unrelatedAsset.Id, topUndo.AssetId);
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
        Assert.Contains("100", reloadedAsset.Addons);
        Assert.Contains("200", reloadedAsset.Addons);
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
}
