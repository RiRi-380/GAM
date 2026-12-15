using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using GmodAddonManager.Core.Models;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SkiaSharp;

namespace GmodAddonManager.Core.Services
{
    public partial class AddonManager
    {
        public async Task MigrateExistingAddonsAsync()
        {
            await MigrateExistingAddonsAsync(null);
        }
        
        public Task MigrateExistingAddonsAsync(HashSet<string>? addonIdsToProcess)
        {
            return modeStrategy.MigrateExistingAddonsAsync(this, addonIdsToProcess);
        }

        internal async Task MigrateExistingAddonsHardAsync(HashSet<string>? addonIdsToProcess)
        {
            var metadataSnapshot = await CloneAddonMetadataSnapshotAsync();
            var pendingMetadataUpdates = new Dictionary<string, WorkshopAddon>(StringComparer.Ordinal);
            var pendingSubscribeAdditions = new HashSet<string>(StringComparer.Ordinal);
            var directories = GetVisibleWorkshopDirectoriesOrEmpty("MigrateExistingAddons");

            foreach (var directory in directories)
            {
                string dirName = Path.GetFileName(directory);
                
                // Skip if we're only processing specific addon IDs and this isn't one of them
                if (addonIdsToProcess != null && !addonIdsToProcess.Contains(dirName))
                {
                    continue;
                }
                
                if (long.TryParse(dirName, out _))
                {
                    if (!DirectoryHasAddonPayload(directory, "MigrateExistingAddons"))
                    {
                        errorHandler.HandleInfo($"Skipping empty workshop directory: {directory}", "MigrateExistingAddons");
                        continue;
                    }

                    if (junctionService.IsJunction(directory))
                    {
                        // Skipping - already a junction
                        continue;
                    }

                    string targetPath = Path.Combine(addonsPath, dirName);
                    ValidatePath(targetPath, "targetPath");
                    bool targetAlreadyExists = Directory.Exists(targetPath);
                    string? tempPath = null;

                    try
                    {
                        // 実体フォルダの場合、管理フォルダに移動（失敗時はロールバック）
                        if (!targetAlreadyExists)
                        {
                            ValidatePath(directory, "directory");
                            await Task.Run(() => Directory.Move(directory, targetPath));
                        }
                        else
                        {
                            tempPath = directory + "_temp_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                            ValidatePath(directory, "directory");
                            ValidatePath(tempPath, "tempPath");
                            await Task.Run(() => Directory.Move(directory, tempPath));
                        }

                        bool workshopPresenceCreated = false;

                        // GMAファイルが存在するかチェック（存在する場合はハードリンク方式を優先）
                        string gmaPath = Path.Combine(targetPath, $"{dirName}.gma");
                        if (File.Exists(gmaPath))
                        {
                            try
                            {
                                junctionService.CreateWorkshopAddonStructure(workshopPath, dirName, gmaPath);
                                workshopPresenceCreated = true;
                                errorHandler.HandleInfo($"Migrated addon {dirName} to hard link system", "MigrateExistingAddons");
                            }
                            catch (Exception ex)
                            {
                                errorHandler.HandleError(ex,
                                    $"Failed to create hard link structure for addon {dirName}, falling back to junction",
                                    ErrorSeverity.Warning);
                            }
                        }

                        if (!workshopPresenceCreated)
                        {
                            try
                            {
                                CreateJunctionWithMetrics(directory, targetPath);
                                workshopPresenceCreated = true;
                            }
                            catch (IOException ex) when (ex.Message.Contains("already exists and is not a junction"))
                            {
                                HandleExistingDirectoryDuringMigration(directory, targetPath, dirName);
                                workshopPresenceCreated = true;
                            }
                        }

                        // 既に管理フォルダが存在していた場合のみ、残っている実体フォルダをマージ
                        if (!string.IsNullOrEmpty(tempPath) && Directory.Exists(tempPath))
                        {
                            try
                            {
                                await Task.Run(() =>
                                {
                                    MergeDirectories(tempPath, targetPath);
                                    Directory.Delete(tempPath, true);
                                });
                            }
                            catch (Exception ex)
                            {
                                // ロールバックは難しいので、テンポラリを残して警告に留める
                                errorHandler.HandleError(ex,
                                    $"Failed to merge addon {dirName} contents into managed folder. Leaving temp folder: {tempPath}",
                                    ErrorSeverity.Warning);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        await RollbackFolderMigrationAsync(directory, targetPath, tempPath, targetAlreadyExists);

                        if (ex is Win32Exception win32 && win32.NativeErrorCode == 4392)
                        {
                            errorHandler.HandleError(ex,
                                $"Failed to migrate addon {dirName} due to invalid reparse data (Win32=4392). Migration was rolled back.",
                                ErrorSeverity.Warning);
                        }
                        else
                        {
                            errorHandler.HandleError(ex,
                                $"Failed to migrate addon {dirName}. Migration was rolled back.",
                                ErrorSeverity.Warning);
                        }
                        continue;
                    }

                    if (!metadataSnapshot.ContainsKey(dirName) &&
                        !pendingMetadataUpdates.ContainsKey(dirName))
                    {
                        var addon = await ScanAddonAsync(targetPath);
                        if (addon != null)
                        {
                            pendingMetadataUpdates[dirName] = addon;
                        }
                    }
                }
            }

            // Scan cache folder for .gma files and migrate to managed folder
            if (!string.IsNullOrEmpty(gmodCachePath))
            {
                // フォルダが存在しない場合は作成を試みる
                if (!string.IsNullOrEmpty(gmodCacheAddonsPath) && !Directory.Exists(gmodCacheAddonsPath))
                {
                    try
                    {
                        ValidatePath(gmodCacheManagerPath, "gmodCacheManagerPath");
                        ValidatePath(gmodCacheAddonsPath, "gmodCacheAddonsPath");
                        Directory.CreateDirectory(gmodCacheManagerPath);
                        Directory.CreateDirectory(gmodCacheAddonsPath);
                        errorHandler.HandleInfo("Created missing cache management folders during migration", "MigrateExistingAddons");
                    }
                    catch (Exception ex)
                    {
                        errorHandler.HandleError(ex, "Failed to create cache folders during migration", ErrorSeverity.Error);
                        return; // GMA移行をスキップ
                    }
                }

                // フォルダが正常に存在する場合のみ処理を続行
                if (Directory.Exists(gmodCachePath) && Directory.Exists(gmodCacheAddonsPath))
                {
                    var gmaFiles = Directory.GetFiles(gmodCachePath, "*.gma");
                    foreach (var gmaFile in gmaFiles)
                    {
                    string fileName = Path.GetFileNameWithoutExtension(gmaFile);
                    
                        // Add or update metadata
                    if (addonIdsToProcess != null && !addonIdsToProcess.Contains(fileName))
                    {
                        continue;
                    }
                    
                    // Extract workshop ID from filename
                    if (long.TryParse(fileName, out _))
                    {
                        string targetPath = Path.Combine(gmodCacheAddonsPath, Path.GetFileName(gmaFile));
                        ValidatePath(targetPath, "targetPath");
                        
                        // Move file to managed folder
                        if (!File.Exists(targetPath))
                        {
                            ValidatePath(gmaFile, "gmaFile");
                            File.Move(gmaFile, targetPath);
                        }
                        else
                        {
                            // If already exists in managed folder, delete the cache one
                            ValidatePath(gmaFile, "gmaFile");
                            File.Delete(gmaFile);
                        }
                        
                        // Create hard link back to cache (keep it enabled by default)
                        if (AreSameDrive(targetPath, gmaFile))
                        {
                            CreateHardLinkSafe(gmaFile, targetPath);
                        }
                        else
                        {
                            // Different drives - copy back
                            CopyFileForLinkFallback(fileName, targetPath, gmaFile, "MigrateExistingAddons");
                        }
                        
                        // Add or update metadata
                        if (!metadataSnapshot.TryGetValue(fileName, out var snapshotAddon))
                        {
                            var addon = new WorkshopAddon
                            {
                                Id = fileName,
                                Title = fileName,
                                Size = new FileInfo(targetPath).Length,
                                LastUpdated = File.GetLastWriteTime(targetPath),
                                IsGmaFile = true,
                                IsEnabled = true
                            };
                            
                            // Try to read metadata from GMA file
                            ReadGmaMetadata(targetPath, addon);
                            
                            // タイトルが取得できなかった場合、複数回再試行
                            int retryCount = 0;
                            while ((string.IsNullOrWhiteSpace(addon.Title) || addon.Title == fileName || addon.Title.StartsWith("Workshop-")) && retryCount < 3)
                            {
                                await Task.Delay(100 * (retryCount + 1)); // 徐々に遅延を増やす
                                var title = await ReadGmaTitleOnlyAsync(targetPath);
                                if (!string.IsNullOrWhiteSpace(title) && title != fileName && !title.StartsWith("Workshop-"))
                                {
                                    addon.Title = title;
                                    break;
                                }
                                retryCount++;
                            }
                            
                            // それでも取得できない場合は、Workshop形式のタイトルを維持
                            if (string.IsNullOrWhiteSpace(addon.Title) || addon.Title == fileName)
                            {
                                addon.Title = $"Workshop-{fileName}";
                                addon.NeedsTitleUpdate = true; // タイトル更新が必要なフラグを立てる
                                }
                            else if (addon.Title.StartsWith("Workshop-"))
                            {
                                // すでにWorkshop形式の場合もタイトル更新が必要
                                addon.NeedsTitleUpdate = true;
                            }
                            
                            pendingMetadataUpdates[fileName] = addon;
                            pendingSubscribeAdditions.Add(fileName);
                        }
                        else
                        {
                            var existingAddon = CloneWorkshopAddon(snapshotAddon);
                            existingAddon.IsGmaFile = true;
                            existingAddon.IsEnabled = true;
                            
                            // 既存アドオンでもタイトルが不適切な場合は更新
                            if (existingAddon.Title == fileName || existingAddon.Title.StartsWith("Workshop-") || existingAddon.Title.StartsWith("Cache Addon") || existingAddon.NeedsTitleUpdate)
                            {
                                // 複数回再試行
                                int retryCount = 0;
                                bool titleUpdated = false;
                                while (!titleUpdated && retryCount < 3)
                                {
                                    await Task.Delay(100 * (retryCount + 1));
                                    var title = await ReadGmaTitleOnlyAsync(targetPath);
                                    if (!string.IsNullOrEmpty(title) && title != fileName && !title.StartsWith("Workshop-"))
                                    {
                                        existingAddon.Title = title;
                                        existingAddon.NeedsTitleUpdate = false;
                                        titleUpdated = true;
                                        break;
                                    }
                                    retryCount++;
                                }
                                
                                // それでも取得できない場合
                                if (!titleUpdated)
                                {
                                    if (existingAddon.Title == fileName || existingAddon.Title.StartsWith("Cache Addon"))
                                    {
                                        existingAddon.Title = $"Workshop-{fileName}";
                                    }
                                    existingAddon.NeedsTitleUpdate = true;
                                }
                            }
                            
                            pendingMetadataUpdates[fileName] = existingAddon;
                            pendingSubscribeAdditions.Add(fileName);
                        }
                    }
                    }
                }
                else
                {
                    errorHandler.HandleWarning("Cache addon management folder not available, skipping GMA migration", "MigrateExistingAddons");
                }
            }

            if (pendingMetadataUpdates.Count > 0 || pendingSubscribeAdditions.Count > 0)
            {
                await assetStatesGate.WaitAsync();
                try
                {
                    using var tx = BeginConfigurationTransaction();
                    try
                    {
                        foreach (var pair in pendingMetadataUpdates)
                        {
                            if (configuration.AddonMetadata.TryGetValue(pair.Key, out var live))
                            {
                                metadataSnapshot.TryGetValue(pair.Key, out var baseline);
                                ApplyScannedAddonMetadataLocked(live, pair.Value, baseline);
                            }
                            else
                            {
                                configuration.AddonMetadata[pair.Key] = pair.Value;
                            }
                        }

                        var subscribeAsset = configuration.Assets.FirstOrDefault(a => a.Id == "subscribe-system-asset");
                        if (subscribeAsset != null)
                        {
                            foreach (var id in pendingSubscribeAdditions)
                            {
                                if (!subscribeAsset.Addons.Contains(id))
                                {
                                    subscribeAsset.AddAddon(id, AddonState.Enabled);
                                }
                            }
                        }

                        await SaveConfigurationFromTransactionAsync(tx);
                    }
                    catch
                    {
                        RollbackConfigurationTransaction(tx, nameof(MigrateExistingAddonsHardAsync));
                        throw;
                    }
                }
                finally
                {
                    assetStatesGate.Release();
                }
            }
        }

        private async Task RollbackFolderMigrationAsync(string workshopAddonPath, string managedAddonPath, string? tempPath, bool managedAlreadyExisted)
        {
            try
            {
                // Remove any partially created workshop presence so we can restore original content.
                CleanupWorkshopPathForRollback(workshopAddonPath);

                if (!string.IsNullOrEmpty(tempPath) && Directory.Exists(tempPath))
                {
                    EnsureWorkshopPathAvailableForRestore(workshopAddonPath);
                    if (!Directory.Exists(workshopAddonPath))
                    {
                        await Task.Run(() => Directory.Move(tempPath, workshopAddonPath));
                    }
                    return;
                }

                if (!managedAlreadyExisted && Directory.Exists(managedAddonPath))
                {
                    EnsureWorkshopPathAvailableForRestore(workshopAddonPath);
                    if (!Directory.Exists(workshopAddonPath))
                    {
                        await Task.Run(() => Directory.Move(managedAddonPath, workshopAddonPath));
                    }
                }
            }
            catch (Exception ex)
            {
                errorHandler.HandleWarning($"Rollback failed: {ex.Message}", "MigrateExistingAddons");
            }
        }

        private void CleanupWorkshopPathForRollback(string workshopAddonPath)
        {
            try
            {
                if (!Directory.Exists(workshopAddonPath))
                {
                    return;
                }

                if (junctionService.IsJunction(workshopAddonPath))
                {
                    junctionService.RemoveJunction(workshopAddonPath);
                    return;
                }

                Directory.Delete(workshopAddonPath, true);
            }
            catch (Exception ex)
            {
                // Best-effort cleanup; if this fails, restore will attempt a safe rename.
                errorHandler.HandleWarning($"Failed to cleanup workshop path during rollback: {ex.Message}", "MigrateExistingAddons");
            }
        }

        private void EnsureWorkshopPathAvailableForRestore(string workshopAddonPath)
        {
            if (!Directory.Exists(workshopAddonPath))
            {
                return;
            }

            try
            {
                if (junctionService.IsJunction(workshopAddonPath))
                {
                    junctionService.RemoveJunction(workshopAddonPath);
                }
                else
                {
                    // If it's empty, delete; otherwise move aside to avoid data loss.
                    bool isEmpty = !Directory.EnumerateFileSystemEntries(workshopAddonPath).Any();
                    if (isEmpty)
                    {
                        Directory.Delete(workshopAddonPath, true);
                    }
                    else
                    {
                        var backupPath = workshopAddonPath + "_rollback_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                        Directory.Move(workshopAddonPath, backupPath);
                    }
                }
            }
            catch (Exception ex)
            {
                errorHandler.HandleWarning($"Failed to make workshop path available for restore: {ex.Message}", "MigrateExistingAddons");
            }
        }


            // 実体フォルダが存在する場合、管理フォルダに移動してからジャンクション作成
        // Initialize WorkshopIconResolver
        private void EnsureJunctionAssetExists()
        {
            if (DisableMode == DisableMode.Soft)
            {
                return;
            }

            var junctionAsset = configuration.Assets.FirstOrDefault(a => a.Id == "junction-system-asset");
            if (junctionAsset == null)
            {
                junctionAsset = new Asset("ジャンクション", true);
                junctionAsset.Id = "junction-system-asset";
                junctionAsset.Enabled = false;
                configuration.Assets.Add(junctionAsset);
            }
        }
        
        /// <summary>
        // Initialize WorkshopIconResolver
        /// </summary>
        public async Task UpdateJunctionAssetAsync()
        {
            await Task.CompletedTask;
            if (DisableMode == DisableMode.Soft)
            {
                return;
            }

            try
            {
                var junctionAsset = configuration.Assets.FirstOrDefault(a => a.Id == "junction-system-asset");
                if (junctionAsset == null) return;
                
                // Initialize WorkshopIconResolver
                var allAddons = configuration.AddonMetadata;
                var orphanedAddons = new List<string>();
                
                // Initialize WorkshopIconResolver
                var addonsInOtherAssets = new HashSet<string>();
                foreach (var asset in configuration.Assets)
                {
                    if (asset.Id != "junction-system-asset")
                    {
                        if (asset.ContainsAllAddons())
                        {
                            // Initialize WorkshopIconResolver
                            addonsInOtherAssets.UnionWith(allAddons
                                .Where(kvp => !kvp.Value.IsLocal)
                                .Select(kvp => kvp.Key));
                        }
                        else
                        {
                            addonsInOtherAssets.UnionWith(asset.Addons.Where(id => !IsLocalAddonId(id)));
                        }
                    }
                }
                
                // Initialize WorkshopIconResolver
                foreach (var addon in allAddons)
                {
                    if (addon.Value.IsLocal)
                    {
                        continue;
                    }

                    if (!addonsInOtherAssets.Contains(addon.Key))
                    {
                        var addonPath = Path.Combine(workshopPath, addon.Key);
                        var sourcePath = Path.Combine(addonsPath, addon.Key);
                        
                        // Initialize WorkshopIconResolver
                        bool addonExists = false;
                        
                        // Check if it's a GMA file addon
                        if (addon.Value.IsGmaFile)
                        {
                            string gmaCachePath = Path.Combine(gmodCachePath ?? "", addon.Key + ".gma");
                            string gmaSourcePath = Path.Combine(addonsPath, addon.Key + ".gma");
                            
        /// ディレクトリをマージする
                            addonExists = File.Exists(gmaSourcePath) || File.Exists(gmaCachePath);
                            
                            // GMA file exists in managed folder = disabled
                            if (addonExists && File.Exists(gmaSourcePath) && !File.Exists(gmaCachePath))
                            {
                                orphanedAddons.Add(addon.Key);
                            }
                        }
                        else
                        {
                            // Initialize WorkshopIconResolver
                            addonExists = Directory.Exists(sourcePath) || 
                                        (Directory.Exists(addonPath) && !junctionService.IsJunction(addonPath));
                            
                            if (addonExists && Directory.Exists(sourcePath))
                            {
                                // Initialize WorkshopIconResolver
                                bool hasJunction = Directory.Exists(addonPath) && junctionService.IsJunction(addonPath);
                                
                                // Initialize WorkshopIconResolver
                                if (!hasJunction)
                                {
                                    orphanedAddons.Add(addon.Key);
                                }
                            }
                        }
                        
                        // Initialize WorkshopIconResolver
                        if (!addonExists)
                        {
                            continue;
                        }
                    }
                }
                
            // RestoreOriginalStateAsyncを使用して、すべてのアドオンを元の状態に戻す
                foreach (var addonId in orphanedAddons)
                {
            // 設定を再初期化
                    if (addonId == "*")
                    {
                        errorHandler.HandleWarning("Skipping wildcard '*' addon", "UpdateJunctionAsset");
                        continue;
                    }
                    
                    if (!junctionAsset.Addons.Contains(addonId))
                    {
                        junctionAsset.AddAddon(addonId, AddonState.Disabled);
                    }
                }
                
                // Initialize WorkshopIconResolver
                var toRemove = new List<string>();
                foreach (var addonId in junctionAsset.Addons)
                {
                    // Initialize WorkshopIconResolver
                    if (addonId == "*")
                    {
                        errorHandler.HandleWarning("Removing wildcard '*' from junction asset", "UpdateJunctionAsset");
                        toRemove.Add(addonId);
                        continue;
                    }
                    
                    // Initialize WorkshopIconResolver
                    // Initialize WorkshopIconResolver
                    if (addonsInOtherAssets.Contains(addonId) && 
                        !orphanedAddons.Contains(addonId) && 
                        !junctionAsset.AddonStates.ContainsKey(addonId))
                    {
                        toRemove.Add(addonId);
                    }
                }
                
                foreach (var addonId in toRemove)
                {
                    junctionAsset.RemoveAddon(addonId);
                }
                
            }
            catch (Exception ex)
            {
                errorHandler.HandleError(ex, "Failed to update junction asset", ErrorSeverity.Warning);
            }
        }
        
        /// <summary>
        // Initialize WorkshopIconResolver
        public void RestoreAddonFromJunction(string addonId)
        {
            // Initialize WorkshopIconResolver
            var junctionAsset = configuration.Assets.FirstOrDefault(a => a.Id == "junction-system-asset");
            if (junctionAsset != null)
            {
                junctionAsset.RemoveAddon(addonId);
            }
            
            // Initialize WorkshopIconResolver
            if (configuration.JunctionHistory.TryGetValue(addonId, out var sourceAssetIds))
            {
                foreach (var assetId in sourceAssetIds)
                {
                    var asset = configuration.Assets.FirstOrDefault(a => a.Id == assetId);
                    if (asset != null)
                    {
                        if (asset.ContainsAllAddons())
                        {
                            // Initialize WorkshopIconResolver
                            asset.AddonStates.Remove(addonId);
                        }
                        else
                        {
                            asset.AddAddon(addonId, AddonState.Enabled);
                        }
                    }
                }
                
                // Initialize WorkshopIconResolver
                configuration.JunctionHistory.Remove(addonId);
            }
            
            UpdateAddonStates();
        }
        
        /// <summary>
        /// 既存のメタデータを修復する
        public List<string> GetAddonSourceAssets(string addonId)
        {
            if (configuration.JunctionHistory.TryGetValue(addonId, out var sourceAssetIds))
            {
                return new List<string>(sourceAssetIds);
            }
            return new List<string>();
        }
        
        /// <summary>
        // Initialize WorkshopIconResolver
        private void HandleExistingDirectoryDuringMigration(string directory, string targetPath, string dirName)
        {
            // Initialize WorkshopIconResolver
            errorHandler.HandleWarning($"Found real folder instead of junction for addon {dirName} during migration. Converting to managed addon.", "MigrateExistingAddons");
            
            string tempPath = directory + "_temp_" + Guid.NewGuid().ToString("N").Substring(0, 8);
            Directory.Move(directory, tempPath);
            bool movedToTarget = false;
            
            try
            {
                if (!Directory.Exists(targetPath))
                {
                    Directory.Move(tempPath, targetPath);
                    movedToTarget = true;
                }

                bool workshopPresenceCreated = false;
                string gmaPath = Path.Combine(targetPath, $"{dirName}.gma");

                if (File.Exists(gmaPath))
                {
                    try
                    {
                        junctionService.CreateWorkshopAddonStructure(workshopPath, dirName, gmaPath);
                        workshopPresenceCreated = true;
                    }
                    catch (Exception ex)
                    {
                        errorHandler.HandleError(ex,
                            $"Failed to create hard link structure for addon {dirName}, falling back to junction",
                            ErrorSeverity.Warning);
                    }
                }

                if (!workshopPresenceCreated)
                {
                    CreateJunctionWithMetrics(directory, targetPath);
                    workshopPresenceCreated = true;
                }

                if (!movedToTarget && Directory.Exists(tempPath))
                {
                    try
                    {
                        MergeDirectories(tempPath, targetPath);
                        Directory.Delete(tempPath, true);
                    }
                    catch (Exception ex)
                    {
                        // Initialize WorkshopIconResolver
                        errorHandler.HandleError(ex,
                            $"Failed to merge addon {dirName} contents into managed folder. Leaving temp folder: {tempPath}",
                            ErrorSeverity.Warning);
                    }
                }
            }
            catch
            {
                // Initialize WorkshopIconResolver
                EnsureWorkshopPathAvailableForRestore(directory);

                if (Directory.Exists(tempPath) && !Directory.Exists(directory))
                {
                    Directory.Move(tempPath, directory);
                }
                else if (movedToTarget && Directory.Exists(targetPath) && !Directory.Exists(directory))
                {
                    Directory.Move(targetPath, directory);
                }
                throw;
            }
        }

        /// <summary>
        // Initialize WorkshopIconResolver
        /// </summary>
        private void MergeDirectories(string source, string destination)
        {
            ValidatePath(source, "source");
            ValidatePath(destination, "destination");
            
            foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
            {
                // Initialize WorkshopIconResolver
                string relativePath = file.Substring(source.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string destFile = Path.Combine(destination, relativePath);
                ValidatePath(destFile, "destFile");
                
                Directory.CreateDirectory(Path.GetDirectoryName(destFile));
                
                if (File.Exists(destFile))
                {
                    File.Delete(destFile);
                }
                
                File.Move(file, destFile);
            }
        }
        
        internal Action? BeforeResetSavePreparationForTesting { get; set; }

        public async Task ResetManagerAsync()
        {
            RequireNoActiveTrial();
            string? deferredQueueOperation = null;
            // Capture external marker generation strictly outside L1/L2 to prevent re-entrant lock inversion.
            var pendingAtStart = CapturePendingRuntimeApply();
            StateMatchResult? resetResult = null;
            await assetStatesGate.WaitAsync();
            var assetGateHeld = true;
            try
            {
                RequireNoActiveTrial();
                // Refresh only the local deferred generation (pure _saveLock read, no external callbacks).
                pendingAtStart = (pendingAtStart.Marker, CaptureDeferredRuntimeApplyGeneration());
                await _runtimeReconcileGate.WaitAsync();
                try
                {
            SafeLogInfo("Starting GAM configuration reset", "ResetManager");

            var originalAssets = configuration.Assets;
            var originalAssetGroups = configuration.AssetGroups;
            var originalSwitchSets = configuration.SwitchSets;
            using var tx = BeginConfigurationTransaction(coversRuntimeFields: true);
            try
            {
                var existingSubscribeAsset = configuration.Assets
                    .FirstOrDefault(asset => asset.Id == SubscribeSystemAssetId);
                var subscribeAsset = existingSubscribeAsset;
                if (subscribeAsset == null)
                {
                    subscribeAsset = new Asset("Subscribe Asset", true)
                    {
                        Id = SubscribeSystemAssetId
                    };
                }

                subscribeAsset.Name = "Subscribe Asset";
                subscribeAsset.IsSystem = true;
                subscribeAsset.IsFavorite = false;
                subscribeAsset.ParentGroupId = null;
                subscribeAsset.SortOrder = 0;
                subscribeAsset.ImagePath = null;
                subscribeAsset.VersionHistory.Clear();
                subscribeAsset.CurrentVersion = 0;
                subscribeAsset.SetAllAddons();
                subscribeAsset.SetWholeState(AddonState.Enabled);

                var gmodDisabledAsset = new Asset(
                    SystemAssetDefinitions.GmodDisabledName,
                    isSystem: true)
                {
                    Id = SystemAssetDefinitions.GmodDisabledId
                };
                gmodDisabledAsset.SetWholeState(
                    SystemAssetDefinitions.GmodDisabledDefaultState);
                gmodDisabledAsset.SortOrder = 1;

                configuration.Assets = new List<Asset>
                {
                    subscribeAsset,
                    gmodDisabledAsset
                };
                configuration.AssetGroups = new List<AssetGroup>();
                configuration.SwitchSets = new List<SwitchSet>();
                configuration.InitialRuntimeImportCompleted = true;
                configuration.InitialRuntimeImportCompletedAtUtc = DateTime.UtcNow;
                configuration.GamAppliedRuntimeBaselineInitialized = false;
                configuration.LastGamAppliedAddonStates.Clear();
                configuration.LastGamAppliedRuntimeAtUtc = null;
                configuration.LastGamAppliedStateStorePath = null;
                configuration.PendingGamRuntimeWrite = null;
                configuration.GmodAttributionMigrationPending = false;

                // Reset intentionally discards prior external deltas. A valid current
                // snapshot is acknowledged before a possible GMod-running defer, so
                // the old OFF state cannot be re-imported into the freshly empty Asset.
                if (TryCaptureCurrentSubscribedRuntimeStates(out var resetActualStates))
                {
                    configuration.GmodObservationBaselineInitialized = true;
                    configuration.LastObservedGmodAddonStates = resetActualStates;
                    configuration.LastObservedGmodRuntimeAtUtc = DateTime.UtcNow;
                    configuration.LastObservedGmodStateStorePath =
                        gmodAddonStateStore?.NoMountFilePath;
                }
                else
                {
                    configuration.GmodObservationBaselineInitialized = false;
                    configuration.LastObservedGmodAddonStates.Clear();
                    configuration.LastObservedGmodRuntimeAtUtc = null;
                    configuration.LastObservedGmodStateStorePath = null;
                }

                foreach (var addon in configuration.AddonMetadata.Values)
                {
                    addon.IsFavorite = false;
                }

                BeforeResetSavePreparationForTesting?.Invoke();
                await SaveConfigurationFromTransactionAsync(tx);
            }
            catch
            {
                RollbackConfigurationTransaction(
                    tx,
                    nameof(ResetManagerAsync),
                    () =>
                    {
                        configuration.Assets = originalAssets;
                        configuration.AssetGroups = originalAssetGroups;
                        configuration.SwitchSets = originalSwitchSets;
                        RestoreConfigurationInPlace(configuration, tx.RollbackSnapshot);
                    });
                throw;
            }

            undoManager.Clear();
            assetStatesGate.Release();
            assetGateHeld = false;
            try
            {
                if (IsGmodCurrentlyRunning())
                {
                    deferredQueueOperation = "DeferRuntimeApplyIfGmodRunning";
                }
                else
                {
                    resetResult = await UpdateAddonStatesCoreAsync(
                        logEvents: true,
                        parentOperationId: null,
                        progress: null,
                        observeExternalChanges: false,
                        runtimeApplyAlreadyQueued: pendingAtStart.Marker != null);
                    if (resetResult.Succeeded && resetResult.AppliedFullConfiguration)
                    {
                        RecordCompletedFullApplyLocked(
                            pendingAtStart.Marker,
                            resetResult.RecoveredMarkerGeneration);
                    }
                    if (!resetResult.Succeeded)
                    {
                        deferredQueueOperation = resetResult.FailureCode == "gmod_running_deferred"
                            ? "DeferRuntimeApplyIfGmodRunning"
                            : "ResetManagerAsync.ResultFailure";
                    }
                }
            }
            catch (Exception ex)
            {
                deferredQueueOperation = "ResetManagerAsync.Exception";
                SafeHandlePostCommitError(
                    ex,
                    "GAM reset was saved; runtime reconciliation was queued",
                    ErrorSeverity.Warning);
            }
            SafeLogInfo("GAM configuration reset completed", "ResetManager");
                }
                finally
                {
                    _runtimeReconcileGate.Release();
                }
            }
            finally
            {
                if (assetGateHeld)
                {
                    assetStatesGate.Release();
                }
            }

            if (resetResult != null)
            {
                CompletePendingRuntimeApply(pendingAtStart, resetResult);
            }

            if (deferredQueueOperation != null)
            {
                QueueRuntimeApplyOrRemember(
                    deferredQueueOperation,
                    propagateQueueFailure: deferredQueueOperation == "DeferRuntimeApplyIfGmodRunning");
            }
        }
        
        public async Task RestoreOriginalStateAsync()
        {
            errorHandler.HandleInfo("Starting RestoreOriginalStateAsync", "RestoreOriginalState");
            
            // Initialize WorkshopIconResolver
            await RemoveAllJunctionsAndHardLinksAsync();
            
            // Initialize WorkshopIconResolver
            await RestoreManagedAddonsAsync();

            var localRestored = await RestoreManagedLocalAddonsAsync();
            
            // Initialize WorkshopIconResolver
            if (localRestored)
            {
                await CleanupManagerDirectoriesAsync();
            }
            else
            {
                errorHandler.HandleWarning(
                    "Local addon data was not fully restored; skipped manager cleanup to avoid data loss.",
                    "RestoreOriginalState");
            }
            
        /// </summary>
            if (File.Exists(configPath))
            {
                ValidatePath(configPath, "configPath");
                File.Delete(configPath);
            }
            
            if (File.Exists(pendingPath))
            {
                ValidatePath(pendingPath, "pendingPath");
                File.Delete(pendingPath);
            }
            
            errorHandler.HandleInfo("RestoreOriginalStateAsync completed successfully", "RestoreOriginalState");
        }
        
        private async Task RemoveAllJunctionsAndHardLinksAsync()
        {
            await Task.CompletedTask;
            errorHandler.HandleInfo("Removing all junctions and hard links", "RemoveAllJunctionsAndHardLinks");
            
                    // 操作をクリーンアップ（必要に応じて復旧処理を追加）
            foreach (var entry in Directory.GetDirectories(workshopPath))
            {
                var dirName = Path.GetFileName(entry);
                
                try
                {
        /// システムの整合性をチェックして修復
                    if (junctionService.IsJunction(entry))
                    {
                        errorHandler.HandleInfo($"Removing junction: {dirName}", "RemoveAllJunctionsAndHardLinks");
                        junctionService.RemoveJunction(entry);
                    }
                    // Initialize WorkshopIconResolver
                    {
                        var gmaPath = Path.Combine(entry, $"{dirName}.gma");
                        if (File.Exists(gmaPath))
                        {
                            // Initialize WorkshopIconResolver
                            var managedGmaPath = Path.Combine(addonsPath, dirName, $"{dirName}.gma");
                            if (File.Exists(managedGmaPath) && junctionService.IsHardLink(gmaPath, managedGmaPath))
                            {
                                errorHandler.HandleInfo($"Removing hard link: {gmaPath}", "RemoveAllJunctionsAndHardLinks");
                                junctionService.RemoveHardLink(gmaPath);
                                // Initialize WorkshopIconResolver
                                if (!Directory.GetFileSystemEntries(entry).Any())
                                {
                                    Directory.Delete(entry);
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    errorHandler.HandleError(ex, $"Failed to process directory: {dirName}", ErrorSeverity.Warning);
                }
            }
            
            // Initialize WorkshopIconResolver
            if (!string.IsNullOrEmpty(gmodCachePath) && Directory.Exists(gmodCachePath))
            {
                foreach (var gmaFile in Directory.GetFiles(gmodCachePath, "*.gma"))
                {
                    var fileName = Path.GetFileName(gmaFile);
                    var addonId = Path.GetFileNameWithoutExtension(fileName);
                    var managedGmaPath = Path.Combine(gmodCacheAddonsPath ?? "", $"{addonId}.gma");
                    
                    if (File.Exists(managedGmaPath) && junctionService.IsHardLink(gmaFile, managedGmaPath))
                    {
                        try
                        {
                            errorHandler.HandleInfo($"Removing cache hard link: {fileName}", "RemoveAllJunctionsAndHardLinks");
                            junctionService.RemoveHardLink(gmaFile);
                        }
                        catch (Exception ex)
                        {
                            errorHandler.HandleError(ex, $"Failed to remove cache hard link: {fileName}", ErrorSeverity.Warning);
                        }
                    }
                }
            }
        }
        
        private async Task RestoreManagedAddonsAsync()
        {
            await Task.CompletedTask;
            errorHandler.HandleInfo("Restoring managed addons to original locations", "RestoreManagedAddons");
            
            // Initialize WorkshopIconResolver
            if (Directory.Exists(addonsPath))
            {
                foreach (var managedAddonPath in Directory.GetDirectories(addonsPath))
                {
                    var addonId = Path.GetFileName(managedAddonPath);
                    var originalPath = Path.Combine(workshopPath, addonId);
                    ValidatePath(managedAddonPath, "managedAddonPath");
                    ValidatePath(originalPath, "originalPath");
                    
                    try
                    {
                        // Initialize WorkshopIconResolver
                        if (!Directory.Exists(originalPath))
                        {
                            errorHandler.HandleInfo($"Moving addon {addonId} back to workshop", "RestoreManagedAddons");
                            Directory.Move(managedAddonPath, originalPath);
                        }
                        else
                        {
                            // Initialize WorkshopIconResolver
                            errorHandler.HandleInfo($"Merging addon {addonId} back to workshop", "RestoreManagedAddons");
                            MergeDirectories(managedAddonPath, originalPath);
                            Directory.Delete(managedAddonPath, true);
                        }
                    }
                    catch (Exception ex)
                    {
                        errorHandler.HandleError(ex, $"Failed to restore addon: {addonId}", ErrorSeverity.Warning);
                    }
                }
            }
            
            // Initialize WorkshopIconResolver
            if (!string.IsNullOrEmpty(gmodCacheAddonsPath) && Directory.Exists(gmodCacheAddonsPath))
            {
                foreach (var gmaFile in Directory.GetFiles(gmodCacheAddonsPath, "*.gma"))
                {
                    var fileName = Path.GetFileName(gmaFile);
                    var originalPath = Path.Combine(gmodCachePath, fileName);
                    ValidatePath(gmaFile, "gmaFile");
                    ValidatePath(originalPath, "originalPath");
                    
                    try
                    {
                        if (!File.Exists(originalPath))
                        {
                            errorHandler.HandleInfo($"Moving cache GMA {fileName} back", "RestoreManagedAddons");
                            File.Move(gmaFile, originalPath);
                        }
                    }
                    catch (Exception ex)
                    {
                        errorHandler.HandleError(ex, $"Failed to restore cache GMA: {fileName}", ErrorSeverity.Warning);
                    }
                }
            }
        }

        private Task<bool> RestoreManagedLocalAddonsAsync()
        {
            if (string.IsNullOrWhiteSpace(localManagedRootPath) || !Directory.Exists(localManagedRootPath))
            {
                return Task.FromResult(true);
            }

            var localAddons = configuration?.AddonMetadata?.Values
                .Where(addon => addon.IsLocal)
                .ToList() ?? new List<WorkshopAddon>();

            bool success = true;

            foreach (var addon in localAddons)
            {
                try
                {
                    RestoreManagedLocalAddon(addon);
                }
                catch (Exception ex)
                {
                    success = false;
                    errorHandler.HandleError(ex, $"Failed to restore local addon {addon.Id}", ErrorSeverity.Warning);
                }
            }

            try
            {
                if (Directory.Exists(localManagedRootPath) &&
                    Directory.EnumerateFileSystemEntries(localManagedRootPath).Any())
                {
                    success = false;
                }
            }
            catch (Exception ex)
            {
                success = false;
                errorHandler.HandleWarning($"Failed to inspect local addon manager directory: {ex.Message}", "RestoreLocalAddons");
            }

            if (success)
            {
                try
                {
                    ValidatePath(localManagedRootPath, "localManagedRootPath");
                    Directory.Delete(localManagedRootPath, true);
                }
                catch (Exception ex)
                {
                    errorHandler.HandleWarning($"Failed to delete local addon manager directory: {ex.Message}", "RestoreLocalAddons");
                }
            }

            return Task.FromResult(success);
        }

        private void RestoreManagedLocalAddon(WorkshopAddon addon)
        {
            if (addon == null || !addon.IsLocal)
            {
                return;
            }

            var mountPath = ResolveLocalMountPath(addon);
            if (string.IsNullOrWhiteSpace(mountPath))
            {
                throw new InvalidOperationException($"Local addon {addon.Id} has no mount path.");
            }

            mountPath = NormalizeLocalPath(mountPath);
            var managedPath = addon.LocalManagedPath ?? GetDefaultLocalManagedPath(addon.Id, addon.IsGmaFile);
            if (string.IsNullOrWhiteSpace(managedPath))
            {
                throw new InvalidOperationException($"Local addon {addon.Id} has no managed path.");
            }

            if (addon.IsGmaFile)
            {
                RestoreManagedLocalGma(addon.Id, managedPath, mountPath);
            }
            else
            {
                RestoreManagedLocalFolder(addon.Id, managedPath, mountPath);
            }
        }

        private void RestoreManagedLocalFolder(string addonId, string managedPath, string mountPath)
        {
            if (!Directory.Exists(managedPath))
            {
                return;
            }

            EnsureLocalMountParentDirectory(mountPath);
            ValidatePath(managedPath, "localManagedPath");
            ValidatePath(mountPath, "localMountPath");

            if (Directory.Exists(mountPath))
            {
                if (junctionService.IsJunction(mountPath))
                {
                    junctionService.RemoveJunction(mountPath);
                }

                if (Directory.Exists(mountPath))
                {
                    MergeDirectories(managedPath, mountPath);
                    Directory.Delete(managedPath, true);
                    return;
                }
            }

            MoveDirectoryWithFallback(addonId, managedPath, mountPath, "RestoreLocalFolder");
        }

        private void RestoreManagedLocalGma(string addonId, string managedPath, string mountPath)
        {
            if (!File.Exists(managedPath))
            {
                return;
            }

            EnsureLocalMountParentDirectory(mountPath);
            ValidatePath(managedPath, "localManagedPath");
            ValidatePath(mountPath, "localMountPath");

            if (File.Exists(mountPath))
            {
                if (IsHardLink(mountPath, managedPath))
                {
                    File.Delete(mountPath);
                    MoveFileWithFallback(addonId, managedPath, mountPath, "RestoreLocalGma");
                    return;
                }

                var backupPath = GetAvailableBackupPath(mountPath, "gam-backup");
                CopyFileForLinkFallback(addonId, managedPath, backupPath, "RestoreLocalGmaBackup", overwrite: false);
                File.Delete(managedPath);
                errorHandler.HandleWarning(
                    $"Local addon {addonId} already exists at mount path; saved managed copy to {Path.GetFileName(backupPath)}.",
                    "RestoreLocalAddons");
                return;
            }

            MoveFileWithFallback(addonId, managedPath, mountPath, "RestoreLocalGma");
        }

        private static string GetAvailableBackupPath(string originalPath, string suffix)
        {
            var candidate = $"{originalPath}.{suffix}";
            if (!File.Exists(candidate))
            {
                return candidate;
            }

            for (int i = 1; i <= 50; i++)
            {
                var indexed = $"{originalPath}.{suffix}.{i}";
                if (!File.Exists(indexed))
                {
                    return indexed;
                }
            }

            return $"{originalPath}.{suffix}.{Guid.NewGuid().ToString("N").Substring(0, 6)}";
        }
        
        private async Task CleanupManagerDirectoriesAsync()
        {
            await Task.CompletedTask;
            errorHandler.HandleInfo("Cleaning up manager directories", "CleanupManagerDirectories");
            
            // Initialize WorkshopIconResolver
            if (Directory.Exists(managerPath))
            {
                try
                {
                    ValidatePath(managerPath, "managerPath");
                    Directory.Delete(managerPath, true);
                    errorHandler.HandleInfo("Deleted manager directory", "CleanupManagerDirectories");
                }
                catch (Exception ex)
                {
                    errorHandler.HandleError(ex, "Failed to delete manager directory", ErrorSeverity.Warning);
                }
            }
            
            // Initialize WorkshopIconResolver
            if (!string.IsNullOrEmpty(gmodCacheManagerPath) && Directory.Exists(gmodCacheManagerPath))
            {
                try
                {
                    ValidatePath(gmodCacheManagerPath, "gmodCacheManagerPath");
                    Directory.Delete(gmodCacheManagerPath, true);
                    errorHandler.HandleInfo("Deleted cache manager directory", "CleanupManagerDirectories");
                }
                catch (Exception ex)
                {
                    errorHandler.HandleError(ex, "Failed to delete cache manager directory", ErrorSeverity.Warning);
                }
            }
        }
        
        private async Task DisableAllAddonsAsync()
        {
            await Task.CompletedTask;
            var allAddons = configuration.AddonMetadata.Keys.ToList();
            foreach (var addonId in allAddons)
            {
                try
                {
                    var addon = configuration.AddonMetadata[addonId];
                    if (addon.IsEnabled)
                    {
                        if (addon.IsGmaFile)
                        {
                            DisableAddon(addonId);
                        }
                        else
                        {
                            DisableAddon(addonId);
                        }
                    }
                }
                catch
                {
                    // Initialize WorkshopIconResolver
                    }
            }
        }
        
        /// <summary>
        // Initialize WorkshopIconResolver
        /// </summary>
        /// <summary>
        // Initialize WorkshopIconResolver
        private async Task CheckIncompleteOperationsAsync()
        {
            await Task.CompletedTask;
            var incompleteLogs = operationLogManager.GetIncompleteLogs();
            if (incompleteLogs.Count > 0)
            {
                errorHandler.HandleWarning($"Found {incompleteLogs.Count} incomplete operations from previous session", "CheckIncompleteOperations");
                
                // Initialize WorkshopIconResolver
                foreach (var log in incompleteLogs)
                {
                    errorHandler.HandleWarning(
                        $"Incomplete {log.Type} operation from {log.StartTime:yyyy-MM-dd HH:mm:ss} with {log.Items.Count} items",
                        "IncompleteOperation"
                    );
                    
                    // Initialize WorkshopIconResolver
                    operationLogManager.RemoveLog(log.Id);
                }
            }
        }
        
        /// <summary>
        // Initialize WorkshopIconResolver
        /// </summary>
	        private async Task ValidateSystemIntegrityAsync()
	        {
	            errorHandler.HandleInfo("Starting system integrity check...", "ValidateSystemIntegrity");
            
            var repairCount = 0;
            
            // Initialize WorkshopIconResolver
            var backupPath = configPath + ".bak";
            if (!File.Exists(backupPath) && File.Exists(configPath))
            {
                try
                {
                    File.Copy(configPath, backupPath, true);
                    errorHandler.HandleInfo("Created configuration backup", "ValidateSystemIntegrity");
                }
                catch (Exception)
                {
                    // Failed to create backup - log but continue validation
                    errorHandler.HandleWarning($"Failed to create configuration backup", "ValidateAndRepairConfiguration");
                }
            }
            
                // Delete existing link if present
	            foreach (var kvp in configuration.AddonMetadata.ToList())
	            {
	                var addon = kvp.Value;
	                var addonId = kvp.Key;
	                
	                try
	                {
	                    if (addon.IsGmaFile)
	                    {
	                        // Initialize WorkshopIconResolver
	                        if (!string.IsNullOrEmpty(gmodCachePath))
	                        {
	                            var cachePath = Path.Combine(gmodCachePath, addonId + ".gma");
	                            
	                            // Initialize WorkshopIconResolver
	                            var shouldBeEnabled = CalculateFinalAddonState(addonId);
	                            if (shouldBeEnabled && !File.Exists(cachePath))
	                            {
	                                var sourcePath = ResolveGmaSourcePath(addonId, addon);
	                                if (sourcePath != null)
	                                {
	                                    errorHandler.HandleWarning($"Repairing missing cache GMA for {addonId}", "ValidateSystemIntegrity");
	                                    EnsureCacheStructureForGma(addonId, sourcePath);
	                                    if (File.Exists(cachePath))
	                                    {
	                                        repairCount++;
	                                    }
	                                }
	                            }
	                        }
	                    }
	                    else
	                    {
	                        // Initialize WorkshopIconResolver
	                        var workshopAddonPath = Path.Combine(workshopPath, addonId);
	                        var managedAddonPath = Path.Combine(addonsPath, addonId);

	                        // Initialize WorkshopIconResolver
	                        var shouldBeEnabled = CalculateFinalAddonState(addonId);

	                        if (shouldBeEnabled)
	                        {
	                            // Initialize WorkshopIconResolver
	                            if (Directory.Exists(managedAddonPath))
	                            {
	                                if (!Directory.Exists(workshopAddonPath))
	                                {
	                                    errorHandler.HandleWarning($"Repairing missing workshop junction for {addonId}", "ValidateSystemIntegrity");
	                                    CreateJunctionWithMetrics(workshopAddonPath, managedAddonPath);
	                                    repairCount++;
	                                }
	                                else if (junctionService.IsJunction(workshopAddonPath))
	                                {
                    // 同じボリューム、同じFileIndexなら同一ファイル（ハードリンク）
	                                    CreateJunctionWithMetrics(workshopAddonPath, managedAddonPath);
	                                }
	                                else
	                                {
	                                    // Initialize WorkshopIconResolver
	                                    if (RemoveDisabledStub(workshopPath, addonId))
	                                    {
	                                        errorHandler.HandleWarning($"Repairing workshop stub for {addonId}", "ValidateSystemIntegrity");
	                                        CreateJunctionWithMetrics(workshopAddonPath, managedAddonPath);
	                                        repairCount++;
	                                    }
	                                    else
	                                    {
	                                        // Initialize WorkshopIconResolver
	                                        bool isEmpty = false;
	                                        try
	                                        {
	                                            isEmpty = !Directory.EnumerateFileSystemEntries(workshopAddonPath).Any();
	                                        }
	                                        catch
	                                        {
	                                            isEmpty = false;
	                                        }

	                                        if (isEmpty)
	                                        {
	                                            errorHandler.HandleWarning($"Repairing empty workshop folder for {addonId}", "ValidateSystemIntegrity");
	                                            Directory.Delete(workshopAddonPath, true);
	                                            CreateJunctionWithMetrics(workshopAddonPath, managedAddonPath);
	                                            repairCount++;
	                                        }
	                                        else
	                                        {
	                                            // Initialize WorkshopIconResolver
	                                            errorHandler.HandleWarning(
	                                                $"Workshop path for addon {addonId} exists but is not a junction; skipping automatic repair to avoid data loss.",
	                                                "ValidateSystemIntegrity");
	                                        }
	                                    }
	                                }
	                            }
	                        }
	                        else
	                        {
	                            // Initialize WorkshopIconResolver
	                            if (Directory.Exists(workshopAddonPath) && junctionService.IsJunction(workshopAddonPath))
	                            {
	                                errorHandler.HandleWarning($"Removing unexpected workshop junction for {addonId}", "ValidateSystemIntegrity");
	                                junctionService.RemoveJunction(workshopAddonPath);
	                                repairCount++;
	                            }
	                        }
	                    }
	                }
	                catch (Exception ex)
	                {
	                    errorHandler.HandleError(ex, $"Failed to validate addon {addonId}", ErrorSeverity.Warning);
                }
            }
            
            if (repairCount > 0)
            {
                errorHandler.HandleInfo($"System integrity check completed. Repaired {repairCount} issues.", "ValidateSystemIntegrity");
            }
            else
            {
                errorHandler.HandleInfo("System integrity check completed. No issues found.", "ValidateSystemIntegrity");
            }
            
            await Task.CompletedTask;
        }
        

        #region Hard Link Utilities
        
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern bool CreateHardLink(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);
        
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFileAttributes(string lpFileName);
        
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateFile(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            IntPtr lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);
        
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFileInformationByHandle(
            IntPtr hFile,
            out BY_HANDLE_FILE_INFORMATION lpFileInformation);
        
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);
        
        [StructLayout(LayoutKind.Sequential)]
        private struct FILETIME
        {
            public uint dwLowDateTime;
            public uint dwHighDateTime;
        }
        
        [StructLayout(LayoutKind.Sequential)]
        private struct BY_HANDLE_FILE_INFORMATION
        {
            public uint FileAttributes;
            public FILETIME CreationTime;
            public FILETIME LastAccessTime;
            public FILETIME LastWriteTime;
            public uint VolumeSerialNumber;
            public uint FileSizeHigh;
            public uint FileSizeLow;
            public uint NumberOfLinks;
            public uint FileIndexHigh;
            public uint FileIndexLow;
        }
        
        private const uint GENERIC_READ = 0x80000000;
        private const uint FILE_SHARE_READ = 0x00000001;
        private const uint FILE_SHARE_WRITE = 0x00000002;
        private const uint OPEN_EXISTING = 3;
        private const uint FILE_ATTRIBUTE_NORMAL = 0x80;
        
        private bool CreateHardLinkSafe(string linkPath, string targetPath)
        {
            try
            {
                // Validate paths before proceeding
                ValidatePath(linkPath, "linkPath");
                ValidatePath(targetPath, "targetPath");
                
                // Ensure target exists
                if (!File.Exists(targetPath))
                    return false;
                    
                // Delete existing link if present
                if (File.Exists(linkPath))
                {
                    File.Delete(linkPath);
                }
                
        /// 重複アドオンをクリーンアップする（同じIDでディレクトリとGMAの両方が存在する場合）
                var created = CreateHardLink(linkPath, targetPath, IntPtr.Zero);
                if (created)
                {
                    linkMetricsContext.Value?.RecordHardlink();
                }
                return created;
            }
            catch (Exception ex)
            {
                errorHandler.HandleError(ex, $"Failed to create hard link: {linkPath} -> {targetPath}", ErrorSeverity.Warning);
                return false;
            }
        }
        
        private bool IsHardLink(string path1, string path2)
        {
            try
            {
                if (!File.Exists(path1) || !File.Exists(path2))
                    return false;

                IntPtr handle1 = IntPtr.Zero;
                IntPtr handle2 = IntPtr.Zero;
                
                try
                {
                    // Initialize WorkshopIconResolver
                    handle1 = CreateFile(path1, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE,
                        IntPtr.Zero, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, IntPtr.Zero);
                    
                    if (handle1.ToInt64() == -1)
                        return false;
                        
                    handle2 = CreateFile(path2, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE,
                        IntPtr.Zero, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, IntPtr.Zero);
                    
                    if (handle2.ToInt64() == -1)
                        return false;
                    
                    BY_HANDLE_FILE_INFORMATION info1, info2;
                    
                    if (!GetFileInformationByHandle(handle1, out info1) ||
                        !GetFileInformationByHandle(handle2, out info2))
                    {
                        return false;
                    }

                    // Initialize WorkshopIconResolver
                    return info1.VolumeSerialNumber == info2.VolumeSerialNumber &&
                           info1.FileIndexHigh == info2.FileIndexHigh &&
                           info1.FileIndexLow == info2.FileIndexLow;
                }
                finally
                {
                    if (handle1 != IntPtr.Zero && handle1.ToInt64() != -1)
                        CloseHandle(handle1);
                    if (handle2 != IntPtr.Zero && handle2.ToInt64() != -1)
                        CloseHandle(handle2);
                }
            }
            catch
            {
                return false;
            }
        }
        
        private bool AreSameDrive(string path1, string path2)
        {
            try
            {
                var root1 = Path.GetPathRoot(Path.GetFullPath(path1));
                var root2 = Path.GetPathRoot(Path.GetFullPath(path2));
                return string.Equals(root1, root2, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }
        
        #endregion
        
        /// <summary>
        // Initialize WorkshopIconResolver
        /// </summary>
        public async Task RepairAddonMetadataAsync()
        {
            errorHandler.HandleInfo("Starting addon metadata repair...", "RepairAddonMetadata");

            var metadataSnapshot = await CloneAddonMetadataSnapshotAsync();
            var repairDeltas = new Dictionary<string, (string ExpectedFolderPath, bool ExpectedIsGmaFile, string NewFolderPath, bool NewIsGmaFile)>(StringComparer.Ordinal);

            foreach (var kvp in metadataSnapshot)
            {
                var addonId = kvp.Key;
                var addon = kvp.Value;
                var expectedFolderPath = addon.FolderPath;
                var expectedIsGmaFile = addon.IsGmaFile;
                var newFolderPath = expectedFolderPath;
                var newIsGmaFile = expectedIsGmaFile;
                bool needsUpdate = false;

                if (!string.IsNullOrEmpty(newFolderPath) &&
                    newFolderPath.EndsWith(".gma") &&
                    ((!string.IsNullOrEmpty(gmodCachePath) && newFolderPath.Contains(gmodCachePath)) ||
                     (!string.IsNullOrEmpty(gmodCacheAddonsPath) && newFolderPath.Contains(gmodCacheAddonsPath))))
                {
                    if (!newIsGmaFile)
                    {
                        newIsGmaFile = true;
                        needsUpdate = true;
                        errorHandler.HandleInfo($"Fixed IsGmaFile flag for {addonId}", "RepairAddonMetadata");
                    }
                }

                if (!newIsGmaFile && !string.IsNullOrEmpty(newFolderPath) && !newFolderPath.EndsWith(".gma"))
                {
                    string? gmaPath = null;

                    if (!string.IsNullOrEmpty(gmodCacheAddonsPath))
                    {
                        gmaPath = Path.Combine(gmodCacheAddonsPath, $"{addonId}.gma");
                        if (!File.Exists(gmaPath))
                        {
                            gmaPath = null;
                        }
                    }

                    if (gmaPath == null && !string.IsNullOrEmpty(gmodCachePath))
                    {
                        gmaPath = Path.Combine(gmodCachePath, $"{addonId}.gma");
                        if (!File.Exists(gmaPath))
                        {
                            gmaPath = null;
                        }
                    }

                    if (gmaPath != null)
                    {
                        newFolderPath = gmaPath;
                        newIsGmaFile = true;
                        needsUpdate = true;
                        errorHandler.HandleInfo($"Fixed path and IsGmaFile flag for {addonId}", "RepairAddonMetadata");
                    }
                }

                if (newIsGmaFile)
                {
                    string? correctGmaPath = null;

                    if (!string.IsNullOrEmpty(gmodCacheAddonsPath))
                    {
                        correctGmaPath = Path.Combine(gmodCacheAddonsPath, $"{addonId}.gma");
                        if (!File.Exists(correctGmaPath))
                        {
                            correctGmaPath = null;
                        }
                    }

                    if (correctGmaPath == null && !string.IsNullOrEmpty(gmodCachePath))
                    {
                        correctGmaPath = Path.Combine(gmodCachePath, $"{addonId}.gma");
                        if (!File.Exists(correctGmaPath))
                        {
                            correctGmaPath = null;
                        }
                    }

                    if (correctGmaPath != null && newFolderPath != correctGmaPath)
                    {
                        newFolderPath = correctGmaPath;
                        needsUpdate = true;
                        errorHandler.HandleInfo($"Fixed GMA file path for {addonId}", "RepairAddonMetadata");
                    }
                }

                if (!newIsGmaFile)
                {
                    string correctPath = Path.Combine(addonsPath, addonId);
                    if (Directory.Exists(correctPath) && newFolderPath != correctPath)
                    {
                        newFolderPath = correctPath;
                        needsUpdate = true;
                        errorHandler.HandleInfo($"Fixed folder path for {addonId}", "RepairAddonMetadata");
                    }
                }

                if (needsUpdate)
                {
                    repairDeltas[addonId] = (expectedFolderPath, expectedIsGmaFile, newFolderPath, newIsGmaFile);
                }
            }

            bool metadataUpdated = false;
            if (repairDeltas.Count > 0)
            {
                await assetStatesGate.WaitAsync();
                try
                {
                    using var tx = BeginConfigurationTransaction();
                    try
                    {
                        foreach (var delta in repairDeltas)
                        {
                            if (configuration.AddonMetadata.TryGetValue(delta.Key, out var live) &&
                                string.Equals(live.FolderPath, delta.Value.ExpectedFolderPath, StringComparison.Ordinal) &&
                                live.IsGmaFile == delta.Value.ExpectedIsGmaFile)
                            {
                                live.FolderPath = delta.Value.NewFolderPath;
                                live.IsGmaFile = delta.Value.NewIsGmaFile;
                                metadataUpdated = true;
                            }
                        }

                        if (metadataUpdated)
                        {
                            await SaveConfigurationFromTransactionAsync(tx);
                        }
                    }
                    catch
                    {
                        RollbackConfigurationTransaction(tx, nameof(RepairAddonMetadataAsync));
                        throw;
                    }
                }
                finally
                {
                    assetStatesGate.Release();
                }
            }

            if (metadataUpdated)
            {
                SafeLogInfo("Addon metadata repair completed - configuration saved", "RepairAddonMetadata");
            }
            else
            {
                SafeLogInfo("Addon metadata repair completed - no changes needed", "RepairAddonMetadata");
            }
        }
        
        /// <summary>
                // Steam URLスキームを使用してサブスクライブ
        public async Task CleanupDuplicateAddonsAsync()
        {
            errorHandler.HandleInfo("Starting duplicate addon cleanup...", "CleanupDuplicateAddons");
            
            var duplicatesFound = new List<string>();
            var cleanupOperations = new List<(string addonId, string action)>();
            var metadataSnapshot = await CloneAddonMetadataSnapshotAsync();
            var updatedAddons = new Dictionary<string, WorkshopAddon>(StringComparer.Ordinal);
            
            foreach (var kvp in metadataSnapshot)
            {
                var addonId = kvp.Key;
                var addon = kvp.Value;
                
                if (!addon.IsGmaFile)
                {
                    string? gmaPath = null;
                    
                    if (!string.IsNullOrEmpty(gmodCacheAddonsPath))
                    {
                        gmaPath = Path.Combine(gmodCacheAddonsPath, $"{addonId}.gma");
                        if (!File.Exists(gmaPath))
                        {
                            gmaPath = null;
                        }
                    }
                    
                    if (gmaPath == null && !string.IsNullOrEmpty(gmodCachePath))
                    {
                        gmaPath = Path.Combine(gmodCachePath, $"{addonId}.gma");
                        if (!File.Exists(gmaPath))
                        {
                            gmaPath = null;
                        }
                    }
                    
                    if (gmaPath != null)
                    {
                        duplicatesFound.Add(addonId);
                        
                        string directoryPath = addon.FolderPath;
                        if (!string.IsNullOrEmpty(directoryPath) && Directory.Exists(directoryPath))
                        {
                            try
                            {
                                if (addon.IsEnabled)
                                {
                                    string junctionPath = Path.Combine(workshopPath, addonId);
                                    if (Directory.Exists(junctionPath) && junctionService.IsJunction(junctionPath))
                                    {
                                        junctionService.RemoveJunction(junctionPath);
                                    }
                                }
                                
                                Directory.Delete(directoryPath, true);
                                cleanupOperations.Add((addonId, $"Deleted duplicate directory"));
                                
                                errorHandler.HandleInfo($"Deleted duplicate directory addon {addonId}", "CleanupDuplicateAddons");
                                
                                var updatedAddon = CloneWorkshopAddon(addon);
                                updatedAddon.IsGmaFile = true;
                                updatedAddon.FolderPath = gmaPath;
                                
                                ReadGmaMetadata(gmaPath, updatedAddon);
                                
                                if (updatedAddon.IsEnabled)
                                {
                                    EnableGmaAddon(addonId);
                                }
                                
                                updatedAddons[addonId] = updatedAddon;
                            }
                            catch (Exception ex)
                            {
                                errorHandler.HandleError(ex, $"Failed to cleanup duplicate addon {addonId}", ErrorSeverity.Error);
                            }
                        }
                    }
                }
            }
            
            if (updatedAddons.Count > 0)
            {
                await assetStatesGate.WaitAsync();
                try
                {
                    using var tx = BeginConfigurationTransaction();
                    try
                    {
                        foreach (var pair in updatedAddons)
                        {
                            if (configuration.AddonMetadata.TryGetValue(pair.Key, out var live))
                            {
                                metadataSnapshot.TryGetValue(pair.Key, out var baseline);
                                ApplyScannedAddonMetadataLocked(live, pair.Value, baseline);
                            }
                            else
                            {
                                configuration.AddonMetadata[pair.Key] = pair.Value;
                            }
                        }

                        await SaveConfigurationFromTransactionAsync(tx);
                    }
                    catch
                    {
                        RollbackConfigurationTransaction(tx, nameof(CleanupDuplicateAddonsAsync));
                        throw;
                    }
                }
                finally
                {
                    assetStatesGate.Release();
                }
            }

            if (duplicatesFound.Count > 0)
            {
                var summary = $"Cleanup completed. Found {duplicatesFound.Count} duplicate addons.";
                if (cleanupOperations.Count > 0)
                {
                    summary += "\nOperations performed:\n" + string.Join("\n", cleanupOperations.Select(op => $"- {op.addonId}: {op.action}"));
                }
                
                errorHandler.HandleInfo(summary, "CleanupDuplicateAddons");
            }
            else
            {
                errorHandler.HandleInfo("No duplicate addons found.", "CleanupDuplicateAddons");
            }
        }
        
        /// <summary>
        // Initialize WorkshopIconResolver
        public async Task MigrateToHardLinkSystemAsync()
        {
            errorHandler.HandleInfo("Starting migration from junction to hard link system...", "MigrateToHardLinkSystem");
            
            int migratedCount = 0;
            int failedCount = 0;
            var failedAddons = new List<string>();
            
            // Initialize WorkshopIconResolver
            foreach (var kvp in configuration.AddonMetadata.ToList())
            {
                var addonId = kvp.Key;
                var addon = kvp.Value;
                
                // Initialize WorkshopIconResolver
                if (addon.IsGmaFile)
                {
                    continue;
                }
                
                string workshopAddonPath = Path.Combine(workshopPath, addonId);
                string sourcePath = Path.Combine(addonsPath, addonId);
                string sourceGmaPath = Path.Combine(sourcePath, $"{addonId}.gma");
                
                // Initialize WorkshopIconResolver
                if (Directory.Exists(workshopAddonPath) && 
                    junctionService.IsJunction(workshopAddonPath) && 
                    File.Exists(sourceGmaPath))
                {
                    try
                    {
                        // Initialize WorkshopIconResolver
                        junctionService.RemoveJunction(workshopAddonPath);
                        
                        // Initialize WorkshopIconResolver
                        junctionService.CreateWorkshopAddonStructure(workshopPath, addonId, sourceGmaPath);
                        
                        migratedCount++;
                        errorHandler.HandleInfo($"Migrated addon {addonId} to hard link system", "MigrateToHardLinkSystem");
                    }
                    catch (Exception ex)
                    {
                        failedCount++;
                        failedAddons.Add(addonId);
                        errorHandler.HandleError(ex, $"Failed to migrate addon {addonId}", ErrorSeverity.Warning);
                        
                        // Initialize WorkshopIconResolver
                        try
                        {
                            if (!Directory.Exists(workshopAddonPath))
                            {
                                CreateJunctionWithMetrics(workshopAddonPath, sourcePath);
                            }
                        }
                        catch (Exception restoreEx)
                        {
                            errorHandler.HandleError(restoreEx, $"Failed to restore junction for addon {addonId}", ErrorSeverity.Error);
                        }
                    }
                }
            }
            
            // Initialize WorkshopIconResolver
            string summary = $"Migration completed. Migrated: {migratedCount}, Failed: {failedCount}";
            if (failedAddons.Count > 0)
            {
                summary += $"\nFailed addons: {string.Join(", ", failedAddons)}";
            }
            
            errorHandler.HandleInfo(summary, "MigrateToHardLinkSystem");
            
            if (migratedCount > 0)
            {
                await SaveConfigurationAsync();
            }
        }
        
        /// <summary>
        // Initialize WorkshopIconResolver
        /// </summary>
        private (HashSet<string> DeletedAddonIds, HashSet<string> MissingSubscribedAddonIds) MeasureDeletedWorkshopAddons(
            IReadOnlyDictionary<string, WorkshopAddon> metadataSnapshot,
            List<WorkshopAddon> currentAddons)
        {
            var deletedAddonIds = new HashSet<string>(StringComparer.Ordinal);
            var missingSubscribedAddonIds = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                var subscriptionTruthAvailable = TryGetSubscribedAddonIdSet(
                    "CleanupDeletedWorkshopAddons",
                    out var subscribedAddonIds);
                var currentAddonIds = new HashSet<string>(
                    currentAddons.Where(addon => !addon.IsLocal).Select(addon => addon.Id),
                    StringComparer.Ordinal);

                if (!PathOverrideResolver.IsDirectoryUsable(workshopPath))
                {
                    errorHandler.HandleWarning(
                        "Workshop root is unavailable; skipping deleted-addon cleanup.",
                        "CleanupDeletedWorkshopAddons");
                    return (deletedAddonIds, missingSubscribedAddonIds);
                }

                if (!subscriptionTruthAvailable)
                {
                    errorHandler.HandleWarning(
                        "Steam subscription state is not authoritative; skipping deleted-addon cleanup.",
                        "CleanupDeletedWorkshopAddons");
                    return (deletedAddonIds, missingSubscribedAddonIds);
                }

                foreach (var kvp in metadataSnapshot)
                {
                    var addonId = kvp.Key;
                    var addon = kvp.Value;

                    if (addon.IsLocal)
                    {
                        continue;
                    }

                    // The caller has already validated every item in the current inventory.
                    if (currentAddonIds.Contains(addonId))
                    {
                        continue;
                    }

                    bool fileExists = false;

                    if (addon.IsGmaFile)
                    {
                        string managedGmaPath = Path.Combine(addonsPath, $"{addonId}.gma");
                        string? cacheGmaPath = !string.IsNullOrEmpty(gmodCachePath)
                            ? Path.Combine(gmodCachePath, $"{addonId}.gma")
                            : null;
                        string? cacheManagerGmaPath = !string.IsNullOrEmpty(gmodCacheAddonsPath)
                            ? Path.Combine(gmodCacheAddonsPath, $"{addonId}.gma")
                            : null;

                        var cacheFileCountsAsCurrent = subscribedAddonIds.Contains(addonId);

                        fileExists = File.Exists(managedGmaPath) ||
                                     (cacheFileCountsAsCurrent && cacheGmaPath != null && File.Exists(cacheGmaPath)) ||
                                     (cacheManagerGmaPath != null && File.Exists(cacheManagerGmaPath));
                    }
                    else
                    {
                        string managedDirPath = Path.Combine(addonsPath, addonId);
                        string workshopDirPath = Path.Combine(workshopPath, addonId);

                        if (Directory.Exists(managedDirPath))
                        {
                            var hasFiles = Directory.GetFiles(managedDirPath, "*", SearchOption.AllDirectories).Any();
                            fileExists = hasFiles;
                        }
                        else
                        {
                            fileExists = Directory.Exists(workshopDirPath) &&
                                         !junctionService.IsJunction(workshopDirPath) &&
                                         DirectoryHasAddonPayload(workshopDirPath, "CleanupDeletedWorkshopAddons");
                        }
                    }

                    if (!fileExists)
                    {
                        if (subscribedAddonIds.Contains(addonId))
                        {
                            missingSubscribedAddonIds.Add(addonId);
                            continue;
                        }

                        deletedAddonIds.Add(addonId);
                        errorHandler.HandleInfo($"Detected deleted workshop addon: {addonId}", "CleanupDeletedWorkshopAddons");
                    }
                }
            }
            catch (Exception ex)
            {
                errorHandler.HandleError(ex, "Failed to cleanup deleted workshop addons", ErrorSeverity.Warning);
            }

            return (deletedAddonIds, missingSubscribedAddonIds);
        }

        internal const string CleanupQuarantineDirectoryName = ".cleanup-quarantine";

        private sealed class QuarantinedCleanupBatch
        {
            public static readonly QuarantinedCleanupBatch Empty = new QuarantinedCleanupBatch();
            public List<string> QuarantinedDirectories { get; } = new List<string>();
            public List<string> QuarantinedFiles { get; } = new List<string>();
            public HashSet<string> QuarantineRoots { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public int QuarantinedAddonCount { get; set; }
            public bool HasWork => QuarantinedDirectories.Count > 0 || QuarantinedFiles.Count > 0;
        }

        private static bool IsReparsePointPath(string path)
        {
            try
            {
                if (!File.Exists(path) && !Directory.Exists(path))
                {
                    return false;
                }

                return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
            }
            catch
            {
                // Treat unreadable/racing paths as unsafe reparse boundaries and skip quarantine.
                return true;
            }
        }

        private static bool IsUnsafeOrModifiedDirectory(string directoryPath, DateTime thresholdUtc)
        {
            try
            {
                if ((File.GetAttributes(directoryPath) & FileAttributes.ReparsePoint) != 0)
                {
                    return true;
                }

                if (Directory.GetLastWriteTimeUtc(directoryPath) > thresholdUtc)
                {
                    return true;
                }

                foreach (var entry in Directory.EnumerateFileSystemEntries(directoryPath, "*", SearchOption.AllDirectories))
                {
                    if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0)
                    {
                        return true;
                    }
                    if (File.GetLastWriteTimeUtc(entry) > thresholdUtc)
                    {
                        return true;
                    }
                }

                return false;
            }
            catch
            {
                // Treat unreadable/racing directories as uncertain and skip quarantine.
                return true;
            }
        }

        private static bool IsUnsafeOrModifiedFile(string filePath, DateTime thresholdUtc)
        {
            try
            {
                if ((File.GetAttributes(filePath) & FileAttributes.ReparsePoint) != 0)
                {
                    return true;
                }

                return File.GetLastWriteTimeUtc(filePath) > thresholdUtc;
            }
            catch
            {
                return true;
            }
        }

        /// <summary>
        /// Caller must hold <see cref="assetStatesGate"/> (L1).
        /// Revalidates every pruned candidate against authoritative live Steam subscriptions,
        /// live committed configuration, reparse-point boundaries, and filesystem write timestamps,
        /// then atomically moves verified orphan paths into a uniquely named same-volume quarantine
        /// directory while L1 is held so irreversible deletion can run safely outside all gates.
        /// </summary>
        private QuarantinedCleanupBatch QuarantineDeletedWorkshopAddonFilesLocked(
            IEnumerable<string> deletedAddonIds,
            DateTime scanStartedAtUtc)
        {
            var candidates = deletedAddonIds
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (candidates.Count == 0)
            {
                return QuarantinedCleanupBatch.Empty;
            }

            if (!TryGetSubscribedAddonIdSet(
                    "CleanupDeletedWorkshopAddons",
                    out var liveSubscribedIds))
            {
                return QuarantinedCleanupBatch.Empty;
            }

            var batch = new QuarantinedCleanupBatch();
            var addonsRootUnsafe = IsReparsePointPath(addonsPath);
            var addonsQuarantineRoot = Path.Combine(addonsPath, CleanupQuarantineDirectoryName);
            if (!addonsRootUnsafe && IsReparsePointPath(addonsQuarantineRoot))
            {
                addonsRootUnsafe = true;
            }
            var thumbnailCachePath = GetThumbnailCachePath();
            var thumbRootUnsafe = string.IsNullOrWhiteSpace(thumbnailCachePath) || IsReparsePointPath(thumbnailCachePath);
            var thumbQuarantineRoot = !string.IsNullOrWhiteSpace(thumbnailCachePath)
                ? Path.Combine(thumbnailCachePath, CleanupQuarantineDirectoryName)
                : null;
            if (!thumbRootUnsafe && thumbQuarantineRoot != null && IsReparsePointPath(thumbQuarantineRoot))
            {
                thumbRootUnsafe = true;
            }

            foreach (var addonId in candidates)
            {
                if (liveSubscribedIds.Contains(addonId))
                {
                    continue;
                }
                if (configuration.AddonMetadata.ContainsKey(addonId))
                {
                    continue;
                }
                if (configuration.Assets.Any(asset =>
                        asset.Addons.Contains(addonId) ||
                        asset.AddonStates.ContainsKey(addonId)))
                {
                    continue;
                }

                var quarantinedAnyForAddon = false;
                if (!addonsRootUnsafe)
                {
                    try
                    {
                        string managedDirPath = Path.Combine(addonsPath, addonId);
                        if (Directory.Exists(managedDirPath) &&
                            IsPathWithinRoot(Path.GetFullPath(managedDirPath), addonsPath) &&
                            !IsUnsafeOrModifiedDirectory(managedDirPath, scanStartedAtUtc))
                        {
                            Directory.CreateDirectory(addonsQuarantineRoot);
                            if (!IsReparsePointPath(addonsQuarantineRoot))
                            {
                                var destDir = Path.Combine(addonsQuarantineRoot, $"{addonId}_{Guid.NewGuid():N}_dir");
                                Directory.Move(managedDirPath, destDir);
                                batch.QuarantinedDirectories.Add(destDir);
                                batch.QuarantineRoots.Add(addonsQuarantineRoot);
                                quarantinedAnyForAddon = true;
                            }
                        }

                        string managedGmaPath = Path.Combine(addonsPath, $"{addonId}.gma");
                        if (File.Exists(managedGmaPath) &&
                            IsPathWithinRoot(Path.GetFullPath(managedGmaPath), addonsPath) &&
                            !IsUnsafeOrModifiedFile(managedGmaPath, scanStartedAtUtc))
                        {
                            Directory.CreateDirectory(addonsQuarantineRoot);
                            if (!IsReparsePointPath(addonsQuarantineRoot))
                            {
                                var destFile = Path.Combine(addonsQuarantineRoot, $"{addonId}_{Guid.NewGuid():N}.gma");
                                File.Move(managedGmaPath, destFile);
                                batch.QuarantinedFiles.Add(destFile);
                                batch.QuarantineRoots.Add(addonsQuarantineRoot);
                                quarantinedAnyForAddon = true;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        // Skip uncertain/locked entries rather than deleting blindly outside L1.
                        SafeHandlePostCommitError(ex, $"Failed to quarantine managed files for addon {addonId}", ErrorSeverity.Warning);
                    }
                }

                if (!thumbRootUnsafe &&
                    !string.IsNullOrWhiteSpace(thumbnailCachePath) &&
                    thumbQuarantineRoot != null &&
                    Directory.Exists(thumbnailCachePath))
                {
                    try
                    {
                        string[] thumbnailPatterns = { $"{addonId}_thumb.jpg", $"{addonId}_thumb.png", $"{addonId}.*" };
                        var matchedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var pattern in thumbnailPatterns)
                        {
                            foreach (var file in Directory.GetFiles(thumbnailCachePath, pattern))
                            {
                                matchedFiles.Add(file);
                            }
                        }

                        foreach (var file in matchedFiles)
                        {
                            if (!File.Exists(file) ||
                                !IsPathWithinRoot(Path.GetFullPath(file), thumbnailCachePath) ||
                                IsUnsafeOrModifiedFile(file, scanStartedAtUtc))
                            {
                                continue;
                            }

                            Directory.CreateDirectory(thumbQuarantineRoot);
                            if (IsReparsePointPath(thumbQuarantineRoot))
                            {
                                break;
                            }
                            var destThumb = Path.Combine(thumbQuarantineRoot, $"{Guid.NewGuid():N}_{Path.GetFileName(file)}");
                            File.Move(file, destThumb);
                            batch.QuarantinedFiles.Add(destThumb);
                            batch.QuarantineRoots.Add(thumbQuarantineRoot);
                            quarantinedAnyForAddon = true;
                        }
                    }
                    catch (Exception ex)
                    {
                        SafeHandlePostCommitError(ex, $"Failed to quarantine thumbnail cache for addon {addonId}", ErrorSeverity.Warning);
                    }
                }

                if (quarantinedAnyForAddon)
                {
                    batch.QuarantinedAddonCount++;
                }
            }

            return batch;
        }

        /// <summary>
        /// Deletes uniquely named paths previously quarantined under L1.
        /// Must run strictly outside L1, L2, and _workshopScanGate.
        /// </summary>
        private void DeleteQuarantinedWorkshopAddonFiles(QuarantinedCleanupBatch batch)
        {
            if (!batch.HasWork)
            {
                return;
            }

            foreach (var dir in batch.QuarantinedDirectories)
            {
                try
                {
                    if (Directory.Exists(dir))
                    {
                        Directory.Delete(dir, true);
                        SafeLogInfo($"Deleted quarantined managed directory: {dir}", "CleanupDeletedWorkshopAddons");
                    }
                }
                catch (Exception ex)
                {
                    SafeHandlePostCommitError(ex, $"Failed to delete quarantined managed directory {dir}", ErrorSeverity.Warning);
                }
            }

            foreach (var file in batch.QuarantinedFiles)
            {
                try
                {
                    if (File.Exists(file))
                    {
                        File.Delete(file);
                        SafeLogInfo($"Deleted quarantined file: {file}", "CleanupDeletedWorkshopAddons");
                    }
                }
                catch (Exception ex)
                {
                    SafeHandlePostCommitError(ex, $"Failed to delete quarantined file {file}", ErrorSeverity.Warning);
                }
            }

            foreach (var root in batch.QuarantineRoots)
            {
                try
                {
                    if (Directory.Exists(root) && !Directory.EnumerateFileSystemEntries(root).Any())
                    {
                        Directory.Delete(root, false);
                    }
                }
                catch
                {
                    // Best-effort cleanup of empty quarantine directory.
                }
            }

            if (batch.QuarantinedAddonCount > 0)
            {
                SafeLogInfo($"Cleaned up {batch.QuarantinedAddonCount} deleted workshop addons", "CleanupDeletedWorkshopAddons");
            }
        }
        
        /// <summary>
        // Initialize WorkshopIconResolver
        /// </summary>
        private async Task CleanupUnsubscribedAddonsAsync()
        {
            var toDelete = new List<string>();
            
            errorHandler.HandleInfo("Checking for unsubscribed addons...", "CleanupUnsubscribedAddons");

            if (!TryGetSubscribedAddonIdSet(
                    "CleanupUnsubscribedAddons",
                    out var subscribedAddonIds))
            {
                errorHandler.HandleWarning(
                    "Steam subscription state is not authoritative; skipping unsubscribed-addon cleanup.",
                    "CleanupUnsubscribedAddons");
                return;
            }
            
            foreach (var kvp in configuration.AddonMetadata)
            {
                var addonId = kvp.Key;
                var addon = kvp.Value;

                if (addon.IsLocal || subscribedAddonIds.Contains(addonId))
                {
                    continue;
                }
                var workshopPath = Path.Combine(this.workshopPath, addonId);
                
                // Initialize WorkshopIconResolver
                bool workshopExists = DirectoryHasAddonPayload(workshopPath, "CleanupUnsubscribedAddons") ||
                                    File.Exists(workshopPath) ||
                                    File.Exists(workshopPath + ".gma");
                
                if (!workshopExists)
                {
                    // Initialize WorkshopIconResolver
                    bool managedExists = false;
                    
                    if (addon.IsGmaFile)
                    {
                        // Initialize WorkshopIconResolver
                        string managedGmaPath = Path.Combine(addonsPath, $"{addonId}.gma");
                        string? cacheGmaPath = !string.IsNullOrEmpty(gmodCachePath) ? 
                            Path.Combine(gmodCachePath, $"{addonId}.gma") : null;
                        string? cacheManagerGmaPath = !string.IsNullOrEmpty(gmodCacheAddonsPath) ? 
                            Path.Combine(gmodCacheAddonsPath, $"{addonId}.gma") : null;
                        
                        managedExists = File.Exists(managedGmaPath) || 
                                      (cacheGmaPath != null && File.Exists(cacheGmaPath)) ||
                                      (cacheManagerGmaPath != null && File.Exists(cacheManagerGmaPath));
                    }
                    else
                    {
                        // Initialize WorkshopIconResolver
                        string managedDirPath = Path.Combine(addonsPath, addonId);
                        managedExists = DirectoryHasAddonPayload(managedDirPath, "CleanupUnsubscribedAddons");
                    }
                    
                    if (managedExists)
                    {
                        // Initialize WorkshopIconResolver
                        toDelete.Add(addonId);
                        errorHandler.HandleInfo($"Detected unsubscribed addon: {addonId}", "CleanupUnsubscribedAddons");
                    }
                }
            }
            
            // Check cache directory for .cache file (Garry's Mod sometimes uses .cache extension)
            foreach (var addonId in toDelete)
            {
                try
                {
            // Check managed cache directory for GMA file
                    if (configuration.AddonMetadata[addonId].IsGmaFile)
                    {
                        // Initialize WorkshopIconResolver
                        string managedGmaPath = Path.Combine(addonsPath, $"{addonId}.gma");
                        if (File.Exists(managedGmaPath))
                        {
                            File.Delete(managedGmaPath);
                            errorHandler.HandleInfo($"Deleted managed GMA file: {managedGmaPath}", "CleanupUnsubscribedAddons");
                        }
                        
                        // Initialize WorkshopIconResolver
                        if (!string.IsNullOrEmpty(gmodCacheAddonsPath))
                        {
                            string cacheGmaPath = Path.Combine(gmodCacheAddonsPath, $"{addonId}.gma");
                            if (File.Exists(cacheGmaPath))
                            {
                                File.Delete(cacheGmaPath);
                                errorHandler.HandleInfo($"Deleted cache GMA file: {cacheGmaPath}", "CleanupUnsubscribedAddons");
                            }
                        }
                    }
                    else
                    {
                        // Initialize WorkshopIconResolver
                        string managedDirPath = Path.Combine(addonsPath, addonId);
                        if (Directory.Exists(managedDirPath))
                        {
                            Directory.Delete(managedDirPath, true);
                            errorHandler.HandleInfo($"Deleted managed directory: {managedDirPath}", "CleanupUnsubscribedAddons");
                        }
                    }
                    
                    RemoveAddonFromCurrentInventory(addonId);
                    
                    // Initialize WorkshopIconResolver
                    try
                    {
                        string thumbnailCachePath = GetThumbnailCachePath();
                        string[] thumbnailPatterns = { $"{addonId}_thumb.jpg", $"{addonId}_thumb.png", $"{addonId}.*" };
                        
                        foreach (var pattern in thumbnailPatterns)
                        {
                            var files = Directory.GetFiles(thumbnailCachePath, pattern);
                            foreach (var file in files)
                            {
                                File.Delete(file);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        errorHandler.HandleError(ex, $"Failed to delete thumbnail cache for addon {addonId}", ErrorSeverity.Warning);
                    }
                }
                catch (Exception ex)
                {
                    errorHandler.HandleError(ex, $"Failed to cleanup unsubscribed addon {addonId}", ErrorSeverity.Warning);
                }
            }
            
            if (toDelete.Count > 0)
            {
                errorHandler.HandleInfo($"Cleaned up {toDelete.Count} unsubscribed addons", "CleanupUnsubscribedAddons");
                await SaveConfigurationAsync();
            }
        }
        
        /// <summary>
        // Initialize WorkshopIconResolver
        /// </summary>
        public async Task RepairCacheManagementAsync()
        {
            if (string.IsNullOrEmpty(gmodCachePath))
                return;

            errorHandler.HandleInfo("Starting cache management repair...", "RepairCacheManagement");

            // Initialize WorkshopIconResolver
            if (!Directory.Exists(gmodCacheAddonsPath))
            {
                try
                {
                    ValidatePath(gmodCacheManagerPath, "gmodCacheManagerPath");
                    ValidatePath(gmodCacheAddonsPath, "gmodCacheAddonsPath");
                    Directory.CreateDirectory(gmodCacheManagerPath);
                    Directory.CreateDirectory(gmodCacheAddonsPath);
                    errorHandler.HandleInfo("Created missing cache management folders", "RepairCacheManagement");
                }
                catch (Exception ex)
                {
                    errorHandler.HandleError(ex, "Failed to create cache management folders", ErrorSeverity.Error);
                    return;
                }
            }

            // Initialize WorkshopIconResolver
            var unmanagedGmaFiles = Directory.GetFiles(gmodCachePath, "*.gma")
                .Where(f => {
                    var id = Path.GetFileNameWithoutExtension(f);
                    return configuration.AddonMetadata.ContainsKey(id) && 
                           configuration.AddonMetadata[id].IsGmaFile;
                })
                .ToList();

            if (unmanagedGmaFiles.Any())
            {
                errorHandler.HandleInfo($"Found {unmanagedGmaFiles.Count} unmanaged GMA files, repairing...", "RepairCacheManagement");
                
                foreach (var gmaFile in unmanagedGmaFiles)
                {
                    try
                    {
                        string fileName = Path.GetFileNameWithoutExtension(gmaFile);
                        string targetPath = Path.Combine(gmodCacheAddonsPath, Path.GetFileName(gmaFile));
                        ValidatePath(gmaFile, "gmaFile");
                        ValidatePath(targetPath, "targetPath");
                        
                        // Initialize WorkshopIconResolver
                        if (!File.Exists(targetPath))
                        {
                            File.Move(gmaFile, targetPath);
                            errorHandler.HandleInfo($"Moved {fileName}.gma to managed folder", "RepairCacheManagement");
                        }
                        else
                        {
                            File.Delete(gmaFile);
                            errorHandler.HandleInfo($"Deleted duplicate {fileName}.gma from cache", "RepairCacheManagement");
                        }
                        
                        // Initialize WorkshopIconResolver
                        if (configuration.AddonMetadata[fileName].IsEnabled)
                        {
                            if (AreSameDrive(targetPath, gmaFile))
                            {
                                if (CreateHardLinkSafe(gmaFile, targetPath))
                                {
                                    errorHandler.HandleInfo($"Created hard link for {fileName}.gma", "RepairCacheManagement");
                                }
                                else
                                {
                                    CopyFileForLinkFallback(fileName, targetPath, gmaFile, "RepairCacheManagement");
                                    errorHandler.HandleInfo($"Copied {fileName}.gma back to cache", "RepairCacheManagement");
                                }
                            }
                            else
                            {
                                CopyFileForLinkFallback(fileName, targetPath, gmaFile, "RepairCacheManagement");
                                errorHandler.HandleInfo($"Copied {fileName}.gma back to cache (different drive)", "RepairCacheManagement");
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        if (ex is StrictLinkModeException)
                        {
                            throw;
                        }

                        errorHandler.HandleError(ex, $"Failed to repair GMA file: {Path.GetFileName(gmaFile)}", ErrorSeverity.Warning);
                    }
                }
                
                await SaveConfigurationAsync();
            }
            else
            {
                errorHandler.HandleInfo("No unmanaged GMA files found", "RepairCacheManagement");
            }
            
            errorHandler.HandleInfo("Cache management repair completed", "RepairCacheManagement");
        }
        
        /// <summary>
        /// Runtime check to determine if an addon is a GMA file
        /// </summary>
        private bool IsGmaAddonRuntime(string addonId)
        {
            if (string.IsNullOrEmpty(gmodCachePath))
                return false;
                
            // Check cache directory for GMA file
            string cacheGmaPath = Path.Combine(gmodCachePath, $"{addonId}.gma");
            if (LooksLikeGmaFile(cacheGmaPath))
                return true;
                
            // Check cache directory for .cache file (Garry's Mod sometimes uses .cache extension)
            string cacheCachePath = Path.Combine(gmodCachePath, $"{addonId}.cache");
            if (File.Exists(cacheCachePath) && LooksLikeGmaFile(cacheCachePath))
                return true;
                
            // Check managed cache directory for GMA file
            if (!string.IsNullOrEmpty(gmodCacheAddonsPath))
            {
                string managedGmaPath = Path.Combine(gmodCacheAddonsPath, $"{addonId}.gma");
                if (LooksLikeGmaFile(managedGmaPath))
                    return true;
            }

            // Check workshop manager directory for GMA file
            string managedWorkshopGmaPath = Path.Combine(addonsPath, addonId, $"{addonId}.gma");
            if (LooksLikeGmaFile(managedWorkshopGmaPath))
                return true;
            
            // Legacy managed GMA location
            string legacyManagedWorkshopGmaPath = Path.Combine(addonsPath, $"{addonId}.gma");
            if (LooksLikeGmaFile(legacyManagedWorkshopGmaPath))
                return true;
            
            // Check workshop directory for GMA file structure
            string workshopAddonPath = Path.Combine(workshopPath, addonId);
            if (Directory.Exists(workshopAddonPath))
            {
                string workshopGmaPath = Path.Combine(workshopAddonPath, $"{addonId}.gma");
                if (LooksLikeGmaFile(workshopGmaPath))
                    return true;
            }
            
            return false;
        }
        
        /// <summary>
        /// Force cleanup of cache files for disabled GMA addons
        /// </summary>
        public async Task ForceCleanupDisabledGmaCacheAsync()
        {
            if (string.IsNullOrEmpty(gmodCachePath))
                return;
                
            errorHandler.HandleInfo("Starting force cleanup of disabled GMA cache files...", "ForceCleanupCache");
            int cleanedCount = 0;
            
            // Get all disabled GMA addons
            var disabledGmaAddons = configuration.AddonMetadata
                .Where(kvp => kvp.Value.IsGmaFile && !kvp.Value.IsEnabled)
                .Select(kvp => kvp.Key)
                .ToList();
                
            foreach (var addonId in disabledGmaAddons)
            {
                try
                {
                    // Check for GMA file in cache
                    string cacheGmaPath = Path.Combine(gmodCachePath, $"{addonId}.gma");
                    if (File.Exists(cacheGmaPath))
                    {
                        try
                        {
                            File.SetAttributes(cacheGmaPath, FileAttributes.Normal);
                            File.Delete(cacheGmaPath);
                            cleanedCount++;
                            errorHandler.HandleInfo($"Force deleted cache GMA: {addonId}.gma", "ForceCleanupCache");
                        }
                        catch (Exception ex)
                        {
                            errorHandler.HandleWarning($"Failed to force delete {addonId}.gma: {ex.Message}", "ForceCleanupCache");
                        }
                    }
                    
                    // Check for .cache file
                    string cacheCachePath = Path.Combine(gmodCachePath, $"{addonId}.cache");
                    if (File.Exists(cacheCachePath))
                    {
                        try
                        {
                            File.SetAttributes(cacheCachePath, FileAttributes.Normal);
                            File.Delete(cacheCachePath);
                            cleanedCount++;
                            errorHandler.HandleInfo($"Force deleted cache file: {addonId}.cache", "ForceCleanupCache");
                        }
                        catch (Exception ex)
                        {
                            errorHandler.HandleWarning($"Failed to force delete {addonId}.cache: {ex.Message}", "ForceCleanupCache");
                        }
                    }
                }
                catch (Exception ex)
                {
                    errorHandler.HandleError(ex, $"Error processing addon {addonId}", ErrorSeverity.Warning);
                }
            }
            
            errorHandler.HandleInfo($"Force cleanup completed. Cleaned {cleanedCount} cache files.", "ForceCleanupCache");
            await Task.CompletedTask;
        }
        
    }
}
