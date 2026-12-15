using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
        var configBeforeFailure = await File.ReadAllTextAsync(
            Path.Combine(manager.GetManagerPath(), "config.json"));

        var blockedConfigPath = BlockConfigurationSave(manager);
        try
        {
            await Assert.ThrowsAnyAsync<Exception>(() =>
                manager.ApplyAssetDefaultStateAsync(asset.Id, AddonState.Enabled));

            Assert.Equal(AddonState.Disabled, asset.State);
            Assert.False(asset.Enabled);
            Assert.Equal(2, asset.AddonStates.Count);
            Assert.Equal(AddonState.Enabled, asset.AddonStates["100"]);
            Assert.Equal(AddonState.Disabled, asset.AddonStates["200"]);
            Assert.Same(priorUndo, manager.GetUndoManager().PeekLastAction());
        }
        finally
        {
            if (Directory.Exists(blockedConfigPath))
            {
                Directory.Delete(blockedConfigPath);
            }
            await File.WriteAllTextAsync(blockedConfigPath, configBeforeFailure);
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

        // Case 2: Persistence failure rolls back name, memo, membership, and Undo atomically.
        var configPath = Path.Combine(manager.GetManagerPath(), "config.json");
        var configSnapshot = await File.ReadAllTextAsync(configPath);
        var blockedPath = BlockConfigurationSave(manager);
        try
        {
            await Assert.ThrowsAnyAsync<Exception>(() =>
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
        }
        finally
        {
            if (Directory.Exists(blockedPath))
            {
                Directory.Delete(blockedPath);
            }
            await File.WriteAllTextAsync(blockedPath, configSnapshot);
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

    private static string BlockConfigurationSave(AddonManager manager)
    {
        var configPath = Path.Combine(manager.GetManagerPath(), "config.json");
        File.Delete(configPath);
        Directory.CreateDirectory(configPath);
        return configPath;
    }

    public void Dispose()
    {
        if (Directory.Exists(rootPath))
        {
            Directory.Delete(rootPath, recursive: true);
        }
    }
}
