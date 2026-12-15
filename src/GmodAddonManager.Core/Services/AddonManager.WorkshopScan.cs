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
        private List<WorkshopAddon>? TryGetScanCache()
        {
            if (_scanCacheTtl <= TimeSpan.Zero)
            {
                return null;
            }

            lock (_scanCacheLock)
            {
                if (_scanCache == null)
                {
                    return null;
                }

                var age = DateTime.UtcNow - _scanCacheTimestampUtc;
                if (age > _scanCacheTtl)
                {
                    return null;
                }

                return new List<WorkshopAddon>(_scanCache);
            }
        }

        private void StoreScanCache(List<WorkshopAddon> addons)
        {
            if (_scanCacheTtl <= TimeSpan.Zero)
            {
                return;
            }

            lock (_scanCacheLock)
            {
                _scanCache = new List<WorkshopAddon>(addons);
                _scanCacheTimestampUtc = DateTime.UtcNow;
            }
        }

        public void InvalidateWorkshopScanCache()
        {
            lock (_scanCacheLock)
            {
                _scanCache = null;
                _scanCacheTimestampUtc = DateTime.MinValue;
            }
        }

        public async Task<List<WorkshopAddon>> ScanWorkshopFolderAsync()
        {
            var cached = TryGetScanCache();
            if (cached != null)
            {
                return cached;
            }

            var result = await modeStrategy.ScanWorkshopFolderAsync(this);
            result = await FinalizeWorkshopInventoryAsync(result);
            StoreScanCache(result);
            return result;
        }

        private async Task<List<WorkshopAddon>> FinalizeWorkshopInventoryAsync(
            List<WorkshopAddon> scannedAddons)
        {
            var snapshot = GetWorkshopSnapshotFromCache();
            List<WorkshopAddon> visibleAddons;
            SubscriptionObservationResult observation;
            SmartAssetReconciliationResult? smartReconciliation = null;

            await assetStatesGate.WaitAsync();
            try
            {
                var rollback = CloneConfiguration(configuration);
                var previousPendingDownloadCount = PendingDownloadCount;
                try
                {
                    observation = ObserveSubscriptions(configuration, snapshot);
                    var changed = observation.Changed;

                    if (!snapshot.IsAuthoritative)
                    {
                        PendingDownloadCount = 0;
                        return scannedAddons;
                    }

                    var subscribedIds = new HashSet<string>(snapshot.SubscribedIds, StringComparer.Ordinal);
                    visibleAddons = scannedAddons
                        .Where(addon => addon.IsLocal || subscribedIds.Contains(addon.Id))
                        .GroupBy(addon => addon.Id, StringComparer.Ordinal)
                        .Select(group => group.First())
                        .ToList();
                    var visibleWorkshopIds = new HashSet<string>(
                        visibleAddons.Where(addon => !addon.IsLocal).Select(addon => addon.Id),
                        StringComparer.Ordinal);
                    var availableReferenceIds = new HashSet<string>(
                        subscribedIds,
                        StringComparer.Ordinal);
                    availableReferenceIds.UnionWith(visibleAddons
                        .Where(addon => addon.IsLocal && !string.IsNullOrWhiteSpace(addon.Id))
                        .Select(addon => addon.Id));

                    PendingDownloadCount = subscribedIds.Except(visibleWorkshopIds, StringComparer.Ordinal).Count();

                    foreach (var addon in visibleAddons.Where(addon => !addon.IsLocal))
                    {
                        addon.IsAvailable = true;
                        addon.IsDownloadPending = false;
                        if (configuration.SubscriptionFirstSeenAtUtc.TryGetValue(addon.Id, out var firstSeen))
                        {
                            addon.FirstSeenSubscribedAtUtc = firstSeen;
                        }
                    }

                    foreach (var asset in configuration.Assets.Where(asset => !IsSystemInventoryAsset(asset)))
                    {
                        var missingIds = asset.Addons
                            .Where(id => id != "*" && !availableReferenceIds.Contains(id))
                            .ToList();
                        if (missingIds.Count == 0)
                        {
                            continue;
                        }

                        if (configuration.RetainMissingAssetReferences ||
                            asset.RetainMissingReferences)
                        {
                            foreach (var addonId in missingIds)
                            {
                                if (configuration.AddonMetadata.TryGetValue(addonId, out var metadata))
                                {
                                    if (metadata.IsAvailable || metadata.IsDownloadPending)
                                    {
                                        changed = true;
                                    }
                                    metadata.IsAvailable = false;
                                    metadata.IsDownloadPending = false;
                                }
                                else
                                {
                                    configuration.AddonMetadata[addonId] = new WorkshopAddon(addonId, string.Empty)
                                    {
                                        Title = $"Workshop-{addonId}",
                                        NeedsTitleUpdate = true,
                                        IsAvailable = false,
                                        IsDownloadPending = false
                                    };
                                    changed = true;
                                }
                            }
                        }
                        else
                        {
                            foreach (var addonId in missingIds)
                            {
                                asset.RemoveAddon(addonId);
                            }
                            changed = true;
                        }
                    }

                    if (!configuration.RetainMissingAssetReferences)
                    {
                        var referencedIds = new HashSet<string>(
                            configuration.Assets
                                .Where(asset => !IsSystemInventoryAsset(asset))
                                .SelectMany(asset => asset.Addons)
                                .Where(id => id != "*"),
                            StringComparer.Ordinal);
                        var staleMetadataIds = configuration.AddonMetadata
                            .Where(kvp => !kvp.Value.IsLocal &&
                                          !subscribedIds.Contains(kvp.Key) &&
                                          !referencedIds.Contains(kvp.Key))
                            .Select(kvp => kvp.Key)
                            .ToList();
                        foreach (var addonId in staleMetadataIds)
                        {
                            configuration.AddonMetadata.Remove(addonId);
                            changed = true;
                        }
                    }

                    if (configuration.Assets.Any(asset => asset.IsSmart))
                    {
                        changed |= RefreshClassificationMetadataForIds(subscribedIds);
                        smartReconciliation = smartAssetReconciliationService.Reconcile(
                            configuration,
                            subscribedIds);
                        changed |= smartReconciliation.ConfigurationChanged;
                    }

                    if (changed)
                    {
                        await SaveConfigurationImmediatelyAsync();
                    }
                }
                catch
                {
                    RestoreConfigurationSafely(rollback, nameof(FinalizeWorkshopInventoryAsync));
                    PendingDownloadCount = previousPendingDownloadCount;
                    throw;
                }
            }
            finally
            {
                assetStatesGate.Release();
            }

            await ApplyMembershipChangesAsync(
                snapshot,
                "FinalizeWorkshopInventory",
                smartReconciliation,
                observation);

            return visibleAddons;
        }

        internal async Task<List<WorkshopAddon>> ScanWorkshopFolderHardAsync()
        {
            var addons = new List<WorkshopAddon>();
            var processedIds = new HashSet<string>();
            var config = configuration ?? throw new InvalidOperationException("Configuration not initialized.");
            
            errorHandler.HandleInfo($"Starting ScanWorkshopFolderAsync - gmodCacheAddonsPath: {gmodCacheAddonsPath ?? "null"}", "ScanWorkshopFolderAsync");
            
            // 1. 管理フォルダのアドオンをスキャン
            if (Directory.Exists(addonsPath))
            {
                var directories = Directory.GetDirectories(addonsPath);
                
                foreach (var directory in directories)
                {
                    string addonId = Path.GetFileName(directory);
                    processedIds.Add(addonId);
                    
                    
                    // 保存されているメタデータがある場合は優先的に使用
                    if (config.AddonMetadata.ContainsKey(addonId))
                    {
                        var savedAddon = config.AddonMetadata[addonId];
                        // フォルダパスと有効状態を更新
                        savedAddon.FolderPath = directory;
                        // IsGmaFileはメタデータから保持するか、実際のファイルをチェック
                        if (!savedAddon.IsGmaFile)
                        {
                            savedAddon.IsGmaFile = IsGmaAddonRuntime(addonId);
                        }
                        string junctionPath = Path.Combine(workshopPath, addonId);
                        savedAddon.IsEnabled = Directory.Exists(junctionPath) && junctionService.IsJunction(junctionPath);
                        addons.Add(savedAddon);
                    }
                    else
                    {
                        // メタデータがない場合は新規スキャン
                        var addon = await ScanAddonAsync(directory);
                        if (addon != null)
                        {
                            // 実際のファイルをチェックしてGMAかどうか判定
                            addon.IsGmaFile = IsGmaAddonRuntime(addonId);
                            // 新しいアドオンのメタデータを保存
                            config.AddonMetadata[addonId] = addon;
                            addons.Add(addon);
                        }
                    }
                }
            }
            
            // 2. メタデータに保存されているが、まだ処理されていないアドオン（主にGMAファイル）を追加
            foreach (var kvp in config.AddonMetadata)
            {
                if (!processedIds.Contains(kvp.Key))
                {
                    // アドオンが実際に存在するか確認
                    bool addonExists = false;
                    
                    // GMAファイルの有効状態を更新
                    if (kvp.Value.IsGmaFile)
                    {
                        string? gmaPath = null;
                            
                            // 管理フォルダを確認
                            string managedGmaPath = Path.Combine(addonsPath, $"{kvp.Key}.gma");
                            if (File.Exists(managedGmaPath))
                            {
                                gmaPath = managedGmaPath;
                                addonExists = true;
                            }
                            
                            // キャッシュマネージャーパスを確認
                            if (!addonExists && !string.IsNullOrEmpty(gmodCacheAddonsPath))
                            {
                                gmaPath = Path.Combine(gmodCacheAddonsPath, $"{kvp.Key}.gma");
                                if (File.Exists(gmaPath))
                                {
                                    addonExists = true;
                                }
                                else
                                {
                                    // キャッシュパスを確認
                                    if (!string.IsNullOrEmpty(gmodCachePath))
                                    {
                                        gmaPath = Path.Combine(gmodCachePath, $"{kvp.Key}.gma");
                                        if (File.Exists(gmaPath))
                                        {
                                            addonExists = true;
                                        }
                                        else
                                        {
                                            gmaPath = null;
                                        }
                                    }
                                }
                            }
                            
                        kvp.Value.IsEnabled = !string.IsNullOrEmpty(gmaPath) && File.Exists(gmaPath);
                    }
                    else
                    {
                // メタデータがある場合は使用
                        string managedDirPath = Path.Combine(addonsPath, kvp.Key);
                        if (Directory.Exists(managedDirPath))
                        {
                            addonExists = true;
                        }
                    }
                    
                    // メタデータを更新して保存
                    if (addonExists)
                    {
                        addons.Add(kvp.Value);
                        processedIds.Add(kvp.Key);
                    }
                }
            }
            
            // 削除されたアドオンをリストから除外
            errorHandler.HandleInfo($"Cache scan check - gmodCacheAddonsPath: {gmodCacheAddonsPath ?? "null"}, Exists: {(!string.IsNullOrEmpty(gmodCacheAddonsPath) && Directory.Exists(gmodCacheAddonsPath))}", "ScanWorkshopFolderAsync");
            
            if (!string.IsNullOrEmpty(gmodCacheAddonsPath) && Directory.Exists(gmodCacheAddonsPath))
            {
                errorHandler.HandleInfo($"Scanning cache directory: {gmodCacheAddonsPath}", "ScanWorkshopFolderAsync");
                var gmaFiles = Directory.GetFiles(gmodCacheAddonsPath, "*.gma");
                
                foreach (var gmaFile in gmaFiles)
                {
                    string addonId = Path.GetFileNameWithoutExtension(gmaFile);
                    
                    // すでに処理済みの場合はスキップ
                    if (processedIds.Contains(addonId))
                        continue;
                        
                    processedIds.Add(addonId);
                    
                    // メタデータがある場合は使用
                    if (config.AddonMetadata.ContainsKey(addonId))
                    {
                        var savedAddon = config.AddonMetadata[addonId];
                        savedAddon.FolderPath = gmaFile;
                        savedAddon.IsGmaFile = true;  // 必ずGMAファイルとしてマーク
                        savedAddon.IsEnabled = File.Exists(gmaFile);
                        
                        // メタデータを更新して保存
                        config.AddonMetadata[addonId] = savedAddon;
                        
                        addons.Add(savedAddon);
                    }
                    else
                    {
                        // 新規GMAファイルの場合
                        var addon = new WorkshopAddon(addonId, gmaFile);
                        addon.IsGmaFile = true;
                        addon.IsEnabled = true;
                        
                        // GMAファイルからメタデータを読み取る
                        ReadGmaMetadata(gmaFile, addon);
                        
                        if (string.IsNullOrWhiteSpace(addon.Title))
                        {
                            addon.Title = $"Workshop-{addonId}";
                        }
                        
                        var fileInfo = new FileInfo(gmaFile);
                        addon.Size = fileInfo.Length;
                        addon.LastUpdated = fileInfo.LastWriteTimeUtc;
                        
                        // メタデータに保存
                        config.AddonMetadata[addonId] = addon;
                        
                        addons.Add(addon);
                    }
                }
                
                errorHandler.HandleInfo($"Found {gmaFiles.Length} GMA files in cache directory", "ScanWorkshopFolderAsync");
            }

            // 4. Workshopから削除されたアドオンのクリーンアップ
            var deletedAddonIds = await CleanupDeletedWorkshopAddonsAsync(addons);
            
            // 削除されたアドオンをリストから除外
            if (deletedAddonIds.Count > 0)
            {
                addons = addons.Where(a => !deletedAddonIds.Contains(a.Id)).ToList();
            }

            var localAddons = await ScanLocalAddonsAsync();
            if (localAddons.Count > 0)
            {
                var addonMap = addons.ToDictionary(a => a.Id, a => a, StringComparer.Ordinal);
                foreach (var localAddon in localAddons)
                {
                    addonMap[localAddon.Id] = localAddon;
                }
                addons = addonMap.Values.ToList();
            }

            var updatedFromCache = ApplyWorkshopCacheTags(addons);
            if (updatedFromCache)
            {
                await SaveConfigurationAsync();
            }
            
            return addons;
        }

        internal async Task<List<WorkshopAddon>> ScanWorkshopFolderSoftAsync()
        {
            var addons = new List<WorkshopAddon>();
            var processedIds = new HashSet<string>(StringComparer.Ordinal);
            var config = configuration ?? throw new InvalidOperationException("Configuration not initialized.");
            var disabledAddonIds = CaptureDisabledAddonIdsForScan();
            var invalidWorkshopIds = new List<string>();
            var emptyCachePlaceholderCount = 0;

            bool IsEnabledForScan(string addonId) =>
                disabledAddonIds == null || !disabledAddonIds.Contains(addonId);

            if (Directory.Exists(workshopPath))
            {
                var workshopDirectories = GetVisibleWorkshopDirectoriesOrEmpty("ScanWorkshopFolderSoftAsync")
                    .Select(directory => (AddonId: Path.GetFileName(directory), Directory: directory))
                    .Where(entry => long.TryParse(entry.AddonId, out _))
                    .ToArray();
                var hasPayload = new bool[workshopDirectories.Length];
                Parallel.For(0, workshopDirectories.Length,
                    new ParallelOptions { MaxDegreeOfParallelism = _maxParallelWorkshopScans },
                    index =>
                    {
                        hasPayload[index] = DirectoryHasAddonPayload(
                            workshopDirectories[index].Directory,
                            "ScanWorkshopFolderSoftAsync",
                            logInvalidPayload: false);
                    });

                // Preserve the enumeration order and update shared scan state on the caller.
                var validWorkshopDirectories = new List<(string AddonId, string Directory)>();
                for (var index = 0; index < workshopDirectories.Length; index++)
                {
                    var entry = workshopDirectories[index];
                    if (!hasPayload[index])
                    {
                        invalidWorkshopIds.Add(entry.AddonId);
                        continue;
                    }

                    processedIds.Add(entry.AddonId);
                    validWorkshopDirectories.Add(entry);
                }

                using var scanSemaphore = new SemaphoreSlim(_maxParallelWorkshopScans);
                var scanTasks = validWorkshopDirectories.Select(async entry =>
                {
                    await scanSemaphore.WaitAsync();
                    try
                    {
                        if (config.AddonMetadata.TryGetValue(entry.AddonId, out var savedAddon))
                        {
                            savedAddon.FolderPath = entry.Directory;
                            savedAddon.IsGmaFile = IsGmaAddonRuntime(entry.AddonId);
                            savedAddon.IsEnabled = IsEnabledForScan(entry.AddonId);
                            try
                            {
                                var directoryInfo = new DirectoryInfo(entry.Directory);
                                var lastUpdatedUtc = directoryInfo.LastWriteTimeUtc;
                                if (savedAddon.Size <= 0 ||
                                    savedAddon.LastUpdated != lastUpdatedUtc)
                                {
                                    savedAddon.Size =
                                        await CalculateDirectorySizeAsync(directoryInfo);
                                    savedAddon.LastUpdated = lastUpdatedUtc;
                                }
                            }
                            catch (Exception ex)
                            {
                                errorHandler.HandleWarning(
                                    $"Failed to refresh addon size metadata for {entry.AddonId}: {ex.Message}",
                                    "ScanWorkshopFolderSoftAsync");
                            }

                            return (entry.AddonId, Addon: savedAddon, IsNew: false);
                        }

                        var addon = await ScanAddonAsyncCore(
                            entry.Directory,
                            payloadAlreadyValidated: true);
                        if (addon != null)
                        {
                            addon.IsGmaFile = IsGmaAddonRuntime(entry.AddonId);
                            addon.IsEnabled = IsEnabledForScan(entry.AddonId);
                        }

                        return (entry.AddonId, Addon: addon, IsNew: addon != null);
                    }
                    finally
                    {
                        scanSemaphore.Release();
                    }
                }).ToList();

                var scannedWorkshopAddons = await Task.WhenAll(scanTasks);
                foreach (var result in scannedWorkshopAddons)
                {
                    if (result.Addon == null)
                    {
                        continue;
                    }

                    if (result.IsNew)
                    {
                        config.AddonMetadata[result.AddonId] = result.Addon;
                    }

                    addons.Add(result.Addon);
                }
            }

            foreach (var kvp in config.AddonMetadata)
            {
                if (processedIds.Contains(kvp.Key))
                {
                    continue;
                }

                    bool addonExists = false;

                    if (kvp.Value.IsGmaFile)
                    {
                        string? gmaPath = null;

                        if (!string.IsNullOrEmpty(gmodCachePath))
                        {
                            gmaPath = Path.Combine(gmodCachePath, $"{kvp.Key}.gma");
                            if (AddonPayloadValidator.HasGmaHeader(gmaPath))
                            {
                                addonExists = true;
                            }
                            else
                            {
                                gmaPath = null;
                            }
                        }

                        if (!addonExists)
                        {
                        var workshopDirPath = Path.Combine(workshopPath, kvp.Key);
                        var workshopGmaPath = Path.Combine(workshopDirPath, $"{kvp.Key}.gma");
                        if (AddonPayloadValidator.HasGmaHeader(workshopGmaPath))
                            {
                                gmaPath = workshopGmaPath;
                                addonExists = true;
                            }
                        }

                        kvp.Value.IsEnabled = IsEnabledForScan(kvp.Key);
                        if (addonExists && gmaPath != null)
                        {
                            kvp.Value.FolderPath = gmaPath;
                        }
                    }
                    else
                    {
                        var workshopDirPath = Path.Combine(workshopPath, kvp.Key);
                        if (DirectoryHasAddonPayload(
                                workshopDirPath,
                                "ScanWorkshopFolderSoftAsync",
                                logInvalidPayload: false))
                        {
                            addonExists = true;
                            kvp.Value.FolderPath = workshopDirPath;
                            kvp.Value.IsEnabled = IsEnabledForScan(kvp.Key);
                        }
                    }

                if (addonExists)
                {
                    addons.Add(kvp.Value);
                    processedIds.Add(kvp.Key);
                }
            }

            if (!string.IsNullOrEmpty(gmodCachePath) && Directory.Exists(gmodCachePath))
            {
                var gmaFiles = Directory.GetFiles(gmodCachePath, "*.gma");
                foreach (var gmaFile in gmaFiles)
                {
                    var addonId = Path.GetFileNameWithoutExtension(gmaFile);
                    if (!long.TryParse(addonId, out _))
                    {
                        continue;
                    }

                    if (!AddonPayloadValidator.HasGmaHeader(gmaFile))
                    {
                        emptyCachePlaceholderCount++;
                        continue;
                    }

                    if (processedIds.Contains(addonId))
                    {
                        continue;
                    }

                    processedIds.Add(addonId);

                    if (configuration?.AddonMetadata != null && configuration.AddonMetadata.ContainsKey(addonId))
                    {
                        var savedAddon = configuration.AddonMetadata[addonId];
                        savedAddon.FolderPath = gmaFile;
                        savedAddon.IsGmaFile = true;
                        savedAddon.IsEnabled = IsEnabledForScan(addonId);
                        var fileInfo = new FileInfo(gmaFile);
                        savedAddon.Size = fileInfo.Length;
                        savedAddon.LastUpdated = fileInfo.LastWriteTimeUtc;
                        configuration.AddonMetadata[addonId] = savedAddon;
                        addons.Add(savedAddon);
                    }
                    else
                    {
                        var addon = new WorkshopAddon(addonId, gmaFile)
                        {
                            IsGmaFile = true,
                            IsEnabled = IsEnabledForScan(addonId)
                        };

                        ReadGmaMetadata(gmaFile, addon);

                        if (string.IsNullOrWhiteSpace(addon.Title))
                        {
                            addon.Title = $"Workshop-{addonId}";
                        }

                        var fileInfo = new FileInfo(gmaFile);
                        addon.Size = fileInfo.Length;
                        addon.LastUpdated = fileInfo.LastWriteTimeUtc;

                        if (configuration != null)
                        {
                            configuration.AddonMetadata[addonId] = addon;
                        }

                        addons.Add(addon);
                    }
                }
            }

            if (invalidWorkshopIds.Count > 0)
            {
                errorHandler.HandleInfo(
                    $"Skipped {invalidWorkshopIds.Count} empty or invalid Workshop folders. " +
                    $"Example IDs: {string.Join(", ", invalidWorkshopIds.Take(5))}",
                    "ScanWorkshopFolderSoftAsync");
            }

            if (emptyCachePlaceholderCount > 0)
            {
                errorHandler.HandleInfo(
                    $"Skipped {emptyCachePlaceholderCount} empty GMA cache placeholders.",
                    "ScanWorkshopFolderSoftAsync");
            }

            var deletedAddonIds = await CleanupDeletedWorkshopAddonsAsync(addons);
            if (deletedAddonIds.Count > 0)
            {
                addons = addons.Where(a => !deletedAddonIds.Contains(a.Id)).ToList();
            }

            var localAddons = await ScanLocalAddonsAsync();
            if (localAddons.Count > 0)
            {
                var addonMap = addons.ToDictionary(a => a.Id, a => a, StringComparer.Ordinal);
                foreach (var localAddon in localAddons)
                {
                    addonMap[localAddon.Id] = localAddon;
                }
                addons = addonMap.Values.ToList();
            }

            await EnsureAllAddonsInSubscribeAssetAsync();

            var updatedFromCache = ApplyWorkshopCacheTags(addons);
            if (updatedFromCache)
            {
                await SaveConfigurationAsync();
            }

            return addons;
        }


                // Check if we already know about this addon
        private List<string> GetSubscribedAddonIdsFromCache()
        {
            return GetWorkshopSnapshotFromCache().SubscribedIds.ToList();
        }

        private SteamWorkshopSnapshot GetWorkshopSnapshotFromCache()
        {
            return customWorkshopCacheFilePaths != null
                ? SteamWorkshopCacheReader.GetWorkshopSnapshot(customWorkshopCacheFilePaths)
                : SteamWorkshopCacheReader.GetWorkshopSnapshot();
        }

        private Dictionary<string, WorkshopItemInfo> GetAddonDetailsFromCache()
        {
            return customWorkshopCacheFilePaths != null
                ? SteamWorkshopCacheReader.GetAddonDetails(customWorkshopCacheFilePaths)
                : SteamWorkshopCacheReader.GetAddonDetails();
        }

        private bool TryGetSubscribedAddonIdSet(string operationName, out HashSet<string> subscribedAddonIds)
        {
            subscribedAddonIds = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                var snapshot = GetWorkshopSnapshotFromCache();
                PendingDownloadCount = snapshot.SubscribedIds
                    .Except(snapshot.InstalledIds, StringComparer.Ordinal)
                    .Count();
                if (!snapshot.IsAuthoritative)
                {
                    return false;
                }

                subscribedAddonIds.UnionWith(snapshot.SubscribedIds);
                return true;
            }
            catch (Exception ex)
            {
                errorHandler.HandleWarning($"Failed to read Steam Workshop subscription cache: {ex.Message}", operationName);
                return false;
            }
        }

        private bool IsCurrentInventoryAddon(
            string addonId,
            HashSet<string>? subscribedAddonIds,
            bool subscriptionTruthAvailable,
            string operationName)
        {
            if (subscriptionTruthAvailable)
            {
                return subscribedAddonIds != null && subscribedAddonIds.Contains(addonId);
            }

            var workshopDirPath = Path.Combine(workshopPath, addonId);
            if (DirectoryHasAddonPayload(workshopDirPath, operationName))
            {
                return true;
            }

            var managedDirPath = Path.Combine(addonsPath, addonId);
            if (DirectoryHasAddonPayload(managedDirPath, operationName))
            {
                return true;
            }

            var managedGmaPath = Path.Combine(addonsPath, $"{addonId}.gma");
            if (File.Exists(managedGmaPath))
            {
                return true;
            }

            if (!subscriptionTruthAvailable && IsGmodCacheAddonFilePresent(addonId))
            {
                return true;
            }

            return false;
        }

        private bool IsGmodCacheAddonFilePresent(string addonId)
        {
            if (string.IsNullOrEmpty(gmodCachePath))
            {
                return false;
            }

            var cacheGmaPath = Path.Combine(gmodCachePath, $"{addonId}.gma");
            if (File.Exists(cacheGmaPath))
            {
                return true;
            }

            var cacheCachePath = Path.Combine(gmodCachePath, $"{addonId}.cache");
            return File.Exists(cacheCachePath) && LooksLikeGmaFile(cacheCachePath);
        }

        private bool RemoveAddonFromCurrentInventory(string addonId)
        {
            var changed = false;

            foreach (var asset in configuration.Assets.Where(IsSystemInventoryAsset))
            {
                if (asset.Addons.Contains(addonId) || asset.AddonStates.ContainsKey(addonId))
                {
                    asset.RemoveAddon(addonId);
                    changed = true;
                }
            }

            if (!IsReferencedByUserAsset(addonId))
            {
                changed |= configuration.AddonMetadata.Remove(addonId);
                changed |= configuration.JunctionHistory.Remove(addonId);
            }

            return changed;
        }

        private bool IsReferencedByUserAsset(string addonId)
        {
            return configuration.Assets.Any(asset =>
                !IsSystemInventoryAsset(asset) &&
                (asset.Addons.Contains(addonId) || asset.AddonStates.ContainsKey(addonId)));
        }

        private static bool IsSystemInventoryAsset(Asset asset)
        {
            return asset.IsSystem ||
                   string.Equals(asset.Id, SubscribeSystemAssetId, StringComparison.Ordinal) ||
                   string.Equals(asset.Id, JunctionSystemAssetId, StringComparison.Ordinal);
        }

        /// Scans for truly new addons in the workshop folder that haven't been migrated yet
        /// </summary>
        public async Task<List<WorkshopAddon>> ScanForNewAddonsAsync()
        {
            var newAddons = new List<WorkshopAddon>();
            var config = configuration ?? throw new InvalidOperationException("Configuration not initialized.");

            var workshopSnapshot = GetWorkshopSnapshotFromCache();
            var subscriptionTruthAvailable = workshopSnapshot.IsAuthoritative;
            var cachedAddonIds = new HashSet<string>(
                workshopSnapshot.SubscribedIds,
                StringComparer.Ordinal);
            if (subscriptionTruthAvailable && cachedAddonIds.Count > 0)
            {
                errorHandler.HandleInfo($"Found {cachedAddonIds.Count} addon IDs in Steam Workshop cache", "ScanForNewAddonsAsync");
            }
            
            // Scan actual workshop folder for directories
            var workshopDirs = GetVisibleWorkshopDirectoriesOrEmpty("ScanForNewAddonsAsync");
            var downloadedAddonIds = new HashSet<string>(StringComparer.Ordinal);
            
            foreach (var dir in workshopDirs)
            {
                string dirName = Path.GetFileName(dir);
                if (string.IsNullOrWhiteSpace(dirName))
                    continue;
                
                // Check if it's a valid addon ID
                if (!long.TryParse(dirName, out _))
                    continue;

                if (!DirectoryHasAddonPayload(dir, "ScanForNewAddonsAsync"))
                {
                    errorHandler?.HandleInfo($"Skipping empty workshop directory: {dir}", "ScanForNewAddonsAsync");
                    continue;
                }

                downloadedAddonIds.Add(dirName);
                    
                // Check if we already know about this addon
                if (config.AddonMetadata.ContainsKey(dirName))
                    continue;
                    
            // Check for addon IDs from Steam cache that don't have directories yet
                if (junctionService.IsJunction(dir))
                    continue;
                    
                // This is a new, unmanaged addon
                var addon = new WorkshopAddon
                {
                    Id = dirName,
                    Title = $"Workshop-{dirName}",
                    IsEnabled = true, // It's in the workshop folder, so it's enabled
                    IsGmaFile = IsGmaAddonRuntime(dirName), // 実際のファイルをチェック
                    IsAvailable = true,
                    IsDownloadPending = false,
                    FirstSeenSubscribedAtUtc =
                        config.SubscriptionFirstSeenAtUtc.TryGetValue(dirName, out var firstSeen)
                            ? firstSeen
                            : (DateTime?)null
                };
                
                // Try to get more info
                try
                {
                    var dirInfo = new DirectoryInfo(dir);
                    addon.Size = await CalculateDirectorySizeAsync(dirInfo);
                    addon.LastUpdated = dirInfo.LastWriteTimeUtc;
                    
                    // Look for GMA files to get metadata
                    var gmaFiles = Directory.GetFiles(dir, "*.gma");
                    if (gmaFiles.Length > 0)
                    {
                        ReadGmaMetadata(gmaFiles[0], addon);
                    }
                }
                catch (Exception)
                {
                    // Failed to read GMA metadata - continue with basic addon info
                    errorHandler?.HandleWarning($"Failed to read GMA metadata for addon {addon.Id}", "ReadGmaMetadata");
                }
                
                newAddons.Add(addon);
            }
            
            // Also scan cache folder for new GMA files
            if (!string.IsNullOrEmpty(gmodCachePath) && Directory.Exists(gmodCachePath))
            {
                var gmaFiles = Directory.GetFiles(gmodCachePath, "*.gma");
                
                foreach (var gmaFile in gmaFiles)
                {
                    string addonId = Path.GetFileNameWithoutExtension(gmaFile);
                    
                    // Check if it's a valid addon ID
                    if (!long.TryParse(addonId, out _))
                        continue;

                    if (subscriptionTruthAvailable && !cachedAddonIds.Contains(addonId))
                        continue;

                    if (!AddonPayloadValidator.HasGmaHeader(gmaFile))
                        continue;

                    downloadedAddonIds.Add(addonId);
                        
                    // Check if we already know about this addon
                    if (config.AddonMetadata.ContainsKey(addonId))
                        continue;
                        
                    // This is a new GMA addon
                    var addon = new WorkshopAddon
                    {
                        Id = addonId,
                        Title = addonId,
                        Size = new FileInfo(gmaFile).Length,
                        LastUpdated = File.GetLastWriteTime(gmaFile),
                        IsGmaFile = true,
                        IsEnabled = true,
                        IsAvailable = true,
                        IsDownloadPending = false,
                        FirstSeenSubscribedAtUtc =
                            config.SubscriptionFirstSeenAtUtc.TryGetValue(addonId, out var firstSeen)
                                ? firstSeen
                                : (DateTime?)null
                    };
                    
                    // Try to read metadata
                    ReadGmaMetadata(gmaFile, addon);
                    
                    newAddons.Add(addon);
                }
            }
            
            SubscriptionObservationResult observation;
            SmartAssetReconciliationResult? smartReconciliation = null;

            await assetStatesGate.WaitAsync();
            try
            {
                var rollback = CloneConfiguration(config);
                var previousPendingDownloadCount = PendingDownloadCount;
                try
                {
                    observation = ObserveSubscriptions(config, workshopSnapshot);
                    PendingDownloadCount = subscriptionTruthAvailable
                        ? cachedAddonIds.Except(downloadedAddonIds, StringComparer.Ordinal).Count()
                        : 0;
                    foreach (var addon in newAddons)
                    {
                        config.AddonMetadata[addon.Id] = addon;
                    }

                    var metadataChanged = false;
                    if (subscriptionTruthAvailable &&
                        config.Assets.Any(asset => asset.IsSmart))
                    {
                        metadataChanged = RefreshClassificationMetadataForIds(
                            cachedAddonIds);
                        smartReconciliation = smartAssetReconciliationService.Reconcile(
                            config,
                            cachedAddonIds);
                    }

                    if (observation.Changed ||
                        newAddons.Count > 0 ||
                        metadataChanged ||
                        smartReconciliation?.ConfigurationChanged == true)
                    {
                        await SaveConfigurationImmediatelyAsync();
                    }
                }
                catch
                {
                    RestoreConfigurationSafely(rollback, nameof(ScanForNewAddonsAsync));
                    PendingDownloadCount = previousPendingDownloadCount;
                    throw;
                }
            }
            finally
            {
                assetStatesGate.Release();
            }

            await ApplyMembershipChangesAsync(
                workshopSnapshot,
                "ScanForNewAddons",
                smartReconciliation,
                observation);

            return newAddons;
        }

        public Task<WorkshopAddon?> ScanAddonAsync(string addonPath)
        {
            return ScanAddonAsyncCore(addonPath, payloadAlreadyValidated: false);
        }

        private async Task<WorkshopAddon?> ScanAddonAsyncCore(
            string addonPath,
            bool payloadAlreadyValidated)
        {
            string addonId = Path.GetFileName(addonPath);
            
            if (!long.TryParse(addonId, out _))
            {
                return null;
            }

            if (!payloadAlreadyValidated &&
                !DirectoryHasAddonPayload(addonPath, "ScanAddonAsync"))
            {
                return null;
            }

            var addon = new WorkshopAddon(addonId, addonPath);
            
            string junctionPath = Path.Combine(workshopPath, addonId);
            addon.IsEnabled = Directory.Exists(junctionPath) && junctionService.IsJunction(junctionPath);

            string gmaPath = Path.Combine(addonPath, "*.gma");
            var gmaFiles = await Task.Run(() => Directory.GetFiles(addonPath, "*.gma"));
            
            if (gmaFiles.Length > 0)
            {
                ReadGmaMetadata(gmaFiles[0], addon);
            }
            else
            {
                // GMAファイルがない場合はSteam APIからタイトルを取得してみる
                // No GMA file found - will try Steam API
            }
            
            // タイトルが空の場合はWorkshop IDを使用
            if (string.IsNullOrWhiteSpace(addon.Title))
            {
                addon.Title = $"Workshop-{addonId}";
            }

            var dirInfo = new DirectoryInfo(addonPath);
            addon.Size = await CalculateDirectorySizeAsync(dirInfo);
            addon.LastUpdated = dirInfo.LastWriteTimeUtc;

            return addon;
        }

        private void ReadGmaMetadata(string gmaPath, WorkshopAddon addon)
        {
            try
            {
                using (var stream = new FileStream(gmaPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var reader = new BinaryReader(stream, System.Text.Encoding.UTF8))
                {
                    // ファイルが最小限のサイズを持っているか確認
                    if (stream.Length < 22) // GMAD(4) + version(1) + steamId(8) + timestamp(8) + requiredContentCount(1) = 22 bytes minimum
                    {
                        errorHandler.HandleWarning($"GMA file {gmaPath} is too small to be valid", "ReadGmaMetadata");
                        return;
                    }

                    // マジックナンバーをバイト配列として読み取り
                    var magicBytes = reader.ReadBytes(4);
                    var magic = System.Text.Encoding.ASCII.GetString(magicBytes);
                    if (!magic.Equals("GMAD", StringComparison.Ordinal))
                    {
                        return;
                    }

                    byte version = reader.ReadByte();
                    
                    ulong steamId = reader.ReadUInt64();
                    ulong timestamp = reader.ReadUInt64();
                    
                    // タイムスタンプをDateTimeに変換
                    if (timestamp > 0)
                    {
                        addon.LastUpdated = DateTimeOffset.FromUnixTimeSeconds((long)timestamp).DateTime;
                    }
                    
                    // Required content の個数を読み取り、各要素をスキップ
                    byte requiredContentCount = reader.ReadByte();
                    for (int i = 0; i < requiredContentCount; i++)
                    {
                        ReadNullTerminatedString(reader); // 読み捨て
                    }

                    string name = ReadNullTerminatedString(reader);
                    // タイトルが短すぎる場合や特定のプレフィックスの場合は無効とみなす
                    if (!string.IsNullOrEmpty(name) && !name.StartsWith("tag", StringComparison.OrdinalIgnoreCase))
                    {
                        addon.Title = name;
                    }

                    string description = ReadNullTerminatedString(reader);
                    if (!string.IsNullOrEmpty(description))
                    {
                        addon.Description = description;
                    }
                    
                    string author = ReadNullTerminatedString(reader);
                    if (!string.IsNullOrEmpty(author))
                    {
                        addon.Author = author;
                    }
                }
            }
            catch (Exception ex)
            {
                errorHandler.HandleWarning($"Failed to read GMA metadata from {gmaPath}: {ex.Message}", "ReadGmaMetadata");
                string gmaName = Path.GetFileNameWithoutExtension(gmaPath);
                addon.Title = gmaName;
            }
            
            // タイトルが空の場合はGMAファイル名を使用
            if (string.IsNullOrWhiteSpace(addon.Title))
            {
                addon.Title = Path.GetFileNameWithoutExtension(gmaPath);
            }
        }

        /// <summary>
        /// Refreshes classification metadata from local payloads and the local
        /// Steam manifest cache. No network request is performed. Payload files
        /// are parsed only when their classification source timestamp changed or
        /// the previous result is unknown.
        /// </summary>
        private bool RefreshClassificationMetadataForIds(
            IEnumerable<string> addonIds,
            Configuration? targetConfiguration = null)
        {
            targetConfiguration ??= configuration;
            if (addonIds == null)
            {
                return false;
            }

            Dictionary<string, WorkshopItemInfo> cachedDetails;
            try
            {
                cachedDetails = GetAddonDetailsFromCache();
            }
            catch
            {
                cachedDetails = new Dictionary<string, WorkshopItemInfo>(
                    StringComparer.Ordinal);
            }

            var changed = false;
            foreach (var addonId in addonIds
                         .Where(IsWorkshopNumericId)
                         .Select(id => id.Trim())
                         .Distinct(StringComparer.Ordinal))
            {
                targetConfiguration.AddonMetadata.TryGetValue(addonId, out var addon);
                var sourcePath = ResolveClassificationSourcePath(addonId, addon);
                cachedDetails.TryGetValue(addonId, out var cachedInfo);
                if (addon == null && sourcePath == null && cachedInfo == null)
                {
                    continue;
                }

                if (addon == null)
                {
                    addon = new WorkshopAddon(addonId, sourcePath ?? string.Empty)
                    {
                        Title = $"Workshop-{addonId}",
                        NeedsTitleUpdate = true,
                        IsAvailable = sourcePath != null,
                        IsDownloadPending = sourcePath == null
                    };
                    targetConfiguration.AddonMetadata[addonId] = addon;
                    changed = true;
                }

                if (!string.IsNullOrWhiteSpace(addon.Type) &&
                    addon.TypeMetadataStatus != AddonClassificationMetadataStatus.Known)
                {
                    addon.TypeMetadataStatus = AddonClassificationMetadataStatus.Known;
                    changed = true;
                }
                if ((addon.Tags?.Length ?? 0) > 0 &&
                    addon.TagsMetadataStatus != AddonClassificationMetadataStatus.Known)
                {
                    addon.TagsMetadataStatus = AddonClassificationMetadataStatus.Known;
                    changed = true;
                }

                var payloadClassificationSucceeded = false;
                if (sourcePath != null)
                {
                    DateTime sourceTimestampUtc;
                    try
                    {
                        sourceTimestampUtc = GetClassificationSourceTimestampUtc(
                            sourcePath);
                    }
                    catch
                    {
                        sourceTimestampUtc = DateTime.MinValue;
                    }

                    var needsPayloadRead =
                        addon.ClassificationSourceLastWriteTimeUtc != sourceTimestampUtc ||
                        addon.TypeMetadataStatus == AddonClassificationMetadataStatus.Unknown ||
                        addon.TagsMetadataStatus == AddonClassificationMetadataStatus.Unknown;
                    if (needsPayloadRead &&
                        TryReadClassificationFromPayload(
                            sourcePath,
                            out var type,
                            out var tags,
                            out var typeClassificationCompleted,
                            out var tagClassificationCompleted))
                    {
                        payloadClassificationSucceeded = true;
                        if (typeClassificationCompleted)
                        {
                            var normalizedType = type?.Trim() ?? string.Empty;
                            if (!string.Equals(
                                    addon.Type,
                                    normalizedType,
                                    StringComparison.Ordinal))
                            {
                                addon.Type = normalizedType;
                                changed = true;
                            }
                            if (addon.TypeMetadataStatus !=
                                AddonClassificationMetadataStatus.Known)
                            {
                                addon.TypeMetadataStatus =
                                    AddonClassificationMetadataStatus.Known;
                                changed = true;
                            }
                        }

                        if (tagClassificationCompleted)
                        {
                            var normalizedTags = (tags ?? Array.Empty<string>())
                                .Where(tag => !string.IsNullOrWhiteSpace(tag))
                                .Select(tag => tag.Trim())
                                .Distinct(StringComparer.OrdinalIgnoreCase)
                                .ToArray();
                            if (!(addon.Tags ?? Array.Empty<string>())
                                .SequenceEqual(
                                    normalizedTags,
                                    StringComparer.OrdinalIgnoreCase))
                            {
                                addon.Tags = normalizedTags;
                                changed = true;
                            }
                            if (addon.TagsMetadataStatus !=
                                AddonClassificationMetadataStatus.Known)
                            {
                                addon.TagsMetadataStatus =
                                    AddonClassificationMetadataStatus.Known;
                                changed = true;
                            }
                        }

                        if (addon.ClassificationSourceLastWriteTimeUtc !=
                            sourceTimestampUtc)
                        {
                            addon.ClassificationSourceLastWriteTimeUtc =
                                sourceTimestampUtc;
                            changed = true;
                        }
                    }
                    else if (!needsPayloadRead &&
                             addon.ClassificationSourceLastWriteTimeUtc.HasValue)
                    {
                        payloadClassificationSucceeded = true;
                    }
                }

                // addon.json/GMA is the higher-priority classification source.
                // Steam cache tags supplement only when the payload did not
                // provide a fresh result.
                if (!payloadClassificationSucceeded &&
                    cachedInfo != null &&
                    !string.IsNullOrWhiteSpace(cachedInfo.Tags))
                {
                    var cachedTags = SplitTagsFromCache(cachedInfo.Tags);
                    if (cachedTags.Length > 0)
                    {
                        if (!(addon.Tags ?? Array.Empty<string>())
                            .SequenceEqual(
                                cachedTags,
                                StringComparer.OrdinalIgnoreCase))
                        {
                            addon.Tags = cachedTags;
                            changed = true;
                        }
                        if (addon.TagsMetadataStatus !=
                            AddonClassificationMetadataStatus.Known)
                        {
                            addon.TagsMetadataStatus =
                                AddonClassificationMetadataStatus.Known;
                            changed = true;
                        }
                    }
                }
            }

            return changed;
        }

        private string? ResolveClassificationSourcePath(
            string addonId,
            WorkshopAddon? addon)
        {
            var configuredPath = addon?.FolderPath;
            if (!string.IsNullOrWhiteSpace(configuredPath) &&
                (File.Exists(configuredPath) || Directory.Exists(configuredPath)))
            {
                return configuredPath;
            }

            var workshopDirectory = Path.Combine(workshopPath, addonId);
            if (Directory.Exists(workshopDirectory))
            {
                return workshopDirectory;
            }

            if (!string.IsNullOrWhiteSpace(gmodCachePath))
            {
                var cacheGma = Path.Combine(gmodCachePath, $"{addonId}.gma");
                if (AddonPayloadValidator.HasGmaHeader(cacheGma))
                {
                    return cacheGma;
                }
            }

            return null;
        }

        private static bool TryReadClassificationFromPayload(
            string sourcePath,
            out string? type,
            out string[]? tags,
            out bool typeClassificationCompleted,
            out bool tagClassificationCompleted)
        {
            type = null;
            tags = null;
            typeClassificationCompleted = false;
            tagClassificationCompleted = false;

            try
            {
                if (File.Exists(sourcePath))
                {
                    var succeeded = sourcePath.EndsWith(
                                        ".gma",
                                        StringComparison.OrdinalIgnoreCase) &&
                                    AddonJsonReader.TryReadFromGma(
                                        sourcePath,
                                        out type,
                                        out tags);
                    if (succeeded)
                    {
                        typeClassificationCompleted = true;
                        tagClassificationCompleted = true;
                    }
                    return succeeded;
                }

                if (!Directory.Exists(sourcePath))
                {
                    return false;
                }

                var addonJsonPath = Path.Combine(sourcePath, "addon.json");
                if (AddonJsonReader.TryReadClassificationDocumentFromFile(
                        addonJsonPath,
                        out type,
                        out tags))
                {
                    typeClassificationCompleted = true;
                    tagClassificationCompleted = true;
                    return true;
                }

                var gmaPath = Directory.EnumerateFiles(sourcePath, "*.gma")
                    .FirstOrDefault();
                if (gmaPath != null &&
                    AddonJsonReader.TryReadFromGma(gmaPath, out type, out tags))
                {
                    typeClassificationCompleted = true;
                    tagClassificationCompleted = true;
                    return true;
                }

                type = InferTypeFromAddonFolder(sourcePath);
                typeClassificationCompleted = !string.IsNullOrWhiteSpace(type);
                tagClassificationCompleted = typeClassificationCompleted;
                return typeClassificationCompleted;
            }
            catch (IOException)
            {
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
        }

        private static DateTime GetClassificationSourceTimestampUtc(string sourcePath)
        {
            if (File.Exists(sourcePath))
            {
                return File.GetLastWriteTimeUtc(sourcePath);
            }

            var addonJsonPath = Path.Combine(sourcePath, "addon.json");
            if (File.Exists(addonJsonPath))
            {
                return File.GetLastWriteTimeUtc(addonJsonPath);
            }

            var gmaPath = Directory.Exists(sourcePath)
                ? Directory.EnumerateFiles(sourcePath, "*.gma").FirstOrDefault()
                : null;
            return gmaPath != null
                ? File.GetLastWriteTimeUtc(gmaPath)
                : Directory.GetLastWriteTimeUtc(sourcePath);
        }

        private static string? InferTypeFromAddonFolder(string folderPath)
        {
            if (Directory.Exists(Path.Combine(folderPath, "gamemodes")))
            {
                return "Gamemode";
            }
            var mapsPath = Path.Combine(folderPath, "maps");
            if (Directory.Exists(mapsPath) &&
                Directory.EnumerateFiles(mapsPath, "*.bsp").Any())
            {
                return "Map";
            }
            if (Directory.Exists(Path.Combine(folderPath, "lua", "weapons")))
            {
                return "Weapon";
            }
            if (Directory.Exists(Path.Combine(folderPath, "lua", "vehicles")))
            {
                return "Vehicle";
            }
            if (Directory.Exists(Path.Combine(folderPath, "lua", "npc")))
            {
                return "NPC";
            }
            if (Directory.Exists(Path.Combine(folderPath, "lua", "tools")))
            {
                return "Tool";
            }
            if (Directory.Exists(Path.Combine(folderPath, "lua", "entities")))
            {
                return "Entity";
            }
            if (Directory.Exists(Path.Combine(folderPath, "lua", "effects")))
            {
                return "Effects";
            }
            if (Directory.Exists(Path.Combine(folderPath, "models")))
            {
                return "Model";
            }
            return null;
        }

        private bool ApplyWorkshopCacheTags(IEnumerable<WorkshopAddon> addons)
        {
            if (addons == null)
            {
                return false;
            }

            Dictionary<string, WorkshopItemInfo> cachedDetails;
            try
            {
                cachedDetails = GetAddonDetailsFromCache();
            }
            catch
            {
                return false;
            }

            if (cachedDetails == null || cachedDetails.Count == 0)
            {
                return false;
            }

            var updated = false;
            foreach (var addon in addons)
            {
                if (addon == null || addon.IsLocal)
                {
                    continue;
                }

                if (!cachedDetails.TryGetValue(addon.Id, out var info))
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(addon.Type) &&
                    addon.TypeMetadataStatus != AddonClassificationMetadataStatus.Known)
                {
                    addon.TypeMetadataStatus = AddonClassificationMetadataStatus.Known;
                    updated = true;
                }
                if ((addon.Tags?.Length ?? 0) > 0 &&
                    addon.TagsMetadataStatus != AddonClassificationMetadataStatus.Known)
                {
                    addon.TagsMetadataStatus = AddonClassificationMetadataStatus.Known;
                    updated = true;
                }

                if (info.TimeUpdated.HasValue)
                {
                    var workshopUpdatedAtUtc =
                        NormalizeWorkshopTimestampUtc(info.TimeUpdated.Value);
                    if (addon.WorkshopUpdatedAtUtc != workshopUpdatedAtUtc)
                    {
                        addon.WorkshopUpdatedAtUtc = workshopUpdatedAtUtc;
                        updated = true;
                    }
                }

                if ((addon.Tags != null && addon.Tags.Length > 0) ||
                    string.IsNullOrWhiteSpace(info.Tags))
                {
                    continue;
                }

                var tags = SplitTagsFromCache(info.Tags);
                if (tags.Length > 0)
                {
                    addon.Tags = tags;
                    addon.TagsMetadataStatus = AddonClassificationMetadataStatus.Known;
                    updated = true;
                }
            }

            return updated;
        }

        private static DateTime NormalizeWorkshopTimestampUtc(DateTime value)
        {
            return value.Kind switch
            {
                DateTimeKind.Utc => value,
                DateTimeKind.Local => value.ToUniversalTime(),
                _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
            };
        }

        private static string[] SplitTagsFromCache(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return Array.Empty<string>();
            }

            var separators = (raw.Contains(',') || raw.Contains(';'))
                ? new[] { ',', ';' }
                : new[] { ' ', '\t', '\r', '\n' };

            return raw
                .Split(separators, StringSplitOptions.RemoveEmptyEntries)
                .Select(part => part.Trim())
                .Where(part => !string.IsNullOrWhiteSpace(part))
                .ToArray();
        }

        private string ReadNullTerminatedString(BinaryReader reader)
        {
            var bytes = new List<byte>();
            try
            {
                byte b;
                while ((b = reader.ReadByte()) != 0)
                {
                    bytes.Add(b);
                    // 安全のため、文字列が長すぎる場合は中断
                    if (bytes.Count > 1024)
                    {
                        break;
                    }
                }
            }
            catch (EndOfStreamException)
            {
                // ストリームの終端に達した場合は、これまでに読み取ったバイトを返す
                // GMAファイルが不完全な場合やフォーマットが異なる場合に発生する可能性がある
                }
            return System.Text.Encoding.UTF8.GetString(bytes.ToArray());
        }

        // GMAファイルからタイトルのみを高速に読み取る専用メソッド
        private async Task<string?> ReadGmaTitleOnlyAsync(string gmaPath)
        {
            await Task.CompletedTask;
            try
            {
                // FileShare.Readで他のプロセスとの競合を回避
                using (var fs = new FileStream(gmaPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var br = new BinaryReader(fs, System.Text.Encoding.UTF8))
                {
                    // ファイルが最小限のサイズを持っているか確認
                    if (fs.Length < 22) // GMAD(4) + version(1) + steamId(8) + timestamp(8) + requiredContentCount(1) = 22 bytes minimum
                    {
                        return null;
                    }

                    // タイトルが特定のプレフィックスの場合は無効とみなす
                    var magicBytes = br.ReadBytes(4);
                    var magic = System.Text.Encoding.ASCII.GetString(magicBytes);
                    if (!magic.Equals("GMAD", StringComparison.Ordinal))
                        return null;
                    
                    var version = br.ReadByte();
                    br.ReadUInt64(); // SteamID
                    br.ReadUInt64(); // Timestamp
                    var requiredContentCount = br.ReadByte();
                    
                    // Skip required content if exists
                    for (int i = 0; i < requiredContentCount; i++)
                    {
                        ReadNullTerminatedString(br); // 読み捨て
                    }
                    
        /// <summary>
                    var bytes = new List<byte>();
                    try
                    {
                        byte b;
                        while ((b = br.ReadByte()) != 0)
                        {
                            bytes.Add(b);
                            if (bytes.Count > 1024) break;
                        }
                    }
                    catch (EndOfStreamException)
                    {
                        // ストリームの終端に達した場合は、これまでに読み取ったバイトを返す
                    }
                    
                    var title = System.Text.Encoding.UTF8.GetString(bytes.ToArray());
                    
                    // タイトルが特定のプレフィックスの場合は無効とみなす
                    if (!string.IsNullOrWhiteSpace(title) && !title.StartsWith("tag", StringComparison.OrdinalIgnoreCase))
                    {
                        return title;
                    }
                    
                    return null;
                }
            }
            catch (Exception ex)
            {
                errorHandler.HandleWarning($"Failed to read GMA title from {gmaPath}: {ex.Message}", "ReadGmaTitleOnly");
                return null;
            }
        }
        
        // キャッシュアドオンの名前のみを高速に取得する新メソッド
        /// <summary>
        /// バックグラウンドでアドオンのタイトルを更新する
        /// </summary>
        public async Task UpdateAddonTitlesInBackgroundAsync()
        {
            await Task.Run(async () =>
            {
                List<string> candidateIds;
                await assetStatesGate.WaitAsync();
                try
                {
                    candidateIds = configuration.AddonMetadata
                        .Where(kvp => !kvp.Value.IsLocal &&
                               kvp.Value.IsGmaFile &&
                               (kvp.Value.NeedsTitleUpdate ||
                                kvp.Value.Title.StartsWith("Workshop-")))
                        .Select(kvp => kvp.Key)
                        .ToList();
                }
                finally
                {
                    assetStatesGate.Release();
                }

                var discoveredTitles = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var addonId in candidateIds)
                {
                    try
                    {
                        var gmaPath = Path.Combine(gmodCachePath, addonId, $"{addonId}.gma");
                        if (File.Exists(gmaPath))
                        {
                            var title = await ReadGmaTitleOnlyAsync(gmaPath);
                            if (!string.IsNullOrWhiteSpace(title) && !title.StartsWith("Workshop-"))
                            {
                                discoveredTitles[addonId] = title;
                            }
                        }
                    }
                    catch
                    {
                        // エラーは無視して続行
                    }

                    // 少し待機して負荷を分散
                    await Task.Delay(50);
                }

                if (discoveredTitles.Count == 0)
                {
                    return;
                }

                var updated = false;
                await assetStatesGate.WaitAsync();
                try
                {
                    foreach (var pair in discoveredTitles)
                    {
                        if (configuration.AddonMetadata.TryGetValue(pair.Key, out var live) &&
                            !live.IsLocal &&
                            live.IsGmaFile)
                        {
                            live.Title = pair.Value;
                            live.NeedsTitleUpdate = false;
                            updated = true;
                        }
                    }

                    if (updated)
                    {
                        await SaveConfigurationAsync();
                    }
                }
                finally
                {
                    assetStatesGate.Release();
                }
            });
        }
        
	        public async Task UpdateCacheAddonTitlesAsync(IProgress<(int current, int total, string message)>? progress = null)
	        {
            var cacheAddons = configuration.AddonMetadata
                .Where(kvp => !kvp.Value.IsLocal &&
                       kvp.Value.IsGmaFile && 
                       (kvp.Value.Title == kvp.Key || kvp.Value.Title.StartsWith("Workshop-")))
                .ToList();
            
            if (cacheAddons.Count == 0)
                return;
            
            int processed = 0;
            int total = cacheAddons.Count;
            
            // 並列処理でタイトルを読み取る
            var titleTasks = cacheAddons.Select(async kvp =>
            {
                var addonId = kvp.Key;
                var addon = kvp.Value;
                
                // GMAファイルのパスを構築
                string? gmaPath = null;
                
                // まずキャッシュマネージャーパスを確認
                if (!string.IsNullOrEmpty(gmodCacheAddonsPath))
                {
                    gmaPath = Path.Combine(gmodCacheAddonsPath, $"{addonId}.gma");
                    if (!File.Exists(gmaPath))
                        gmaPath = null;
                }
                
                // 次にキャッシュパスを確認
                if (gmaPath == null && !string.IsNullOrEmpty(gmodCachePath))
                {
                    gmaPath = Path.Combine(gmodCachePath, $"{addonId}.gma");
                    if (!File.Exists(gmaPath))
                        gmaPath = null;
                }
                
                if (gmaPath != null && File.Exists(gmaPath))
                {
                    // タイトルのみを高速に読み取る
                    string? title = await ReadGmaTitleOnlyAsync(gmaPath);
                    
                    if (!string.IsNullOrEmpty(title) && title != addonId && 
                        title.Length > 3 && !title.Equals("tag", StringComparison.OrdinalIgnoreCase))
                    {
                        return (addonId, title);
                    }
                }
                
                return (addonId, (string?)null);
            });
            
            var results = await Task.WhenAll(titleTasks);
            
            // 結果を適用してプログレスを更新
            foreach (var (addonId, title) in results)
            {
                if (!string.IsNullOrEmpty(title))
                {
                    var addon = configuration.AddonMetadata[addonId];
                    addon.Title = title;
                    addon.NeedsTitleUpdate = false; // タイトル更新完了フラグをクリア
                }
                
                processed++;
                var currentAddon = configuration.AddonMetadata[addonId];
                progress?.Report((processed, total, $"Processing: {currentAddon.Title}"));
            }
            
            // 設定を保存
            await SaveConfigurationAsync();
        }

        private async Task<long> CalculateDirectorySizeAsync(DirectoryInfo directory)
        {
            return await Task.Run(() => CalculateDirectorySizeSafely(directory.FullName));
        }

        private static long CalculateDirectorySizeSafely(string rootPath)
        {
            long totalSize = 0;
            var pendingDirectories = new Stack<string>();
            pendingDirectories.Push(rootPath);

            while (pendingDirectories.Count > 0)
            {
                var currentDirectory = pendingDirectories.Pop();
                if (!TryGetFileAttributes(currentDirectory, out var directoryAttributes) ||
                    (directoryAttributes & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }

                IEnumerator<string>? entries = null;
                try
                {
                    entries = Directory
                        .EnumerateFileSystemEntries(currentDirectory)
                        .GetEnumerator();
                }
                catch (Exception ex) when (
                    ex is IOException ||
                    ex is UnauthorizedAccessException ||
                    ex is System.Security.SecurityException)
                {
                    continue;
                }

                using (entries)
                {
                    while (true)
                    {
                        string entryPath;
                        try
                        {
                            if (!entries.MoveNext())
                            {
                                break;
                            }

                            entryPath = entries.Current;
                        }
                        catch (Exception ex) when (
                            ex is IOException ||
                            ex is UnauthorizedAccessException ||
                            ex is System.Security.SecurityException)
                        {
                            break;
                        }

                        if (!TryGetFileAttributes(entryPath, out var attributes) ||
                            (attributes & FileAttributes.ReparsePoint) != 0)
                        {
                            continue;
                        }

                        if ((attributes & FileAttributes.Directory) != 0)
                        {
                            pendingDirectories.Push(entryPath);
                            continue;
                        }

                        try
                        {
                            var length = new FileInfo(entryPath).Length;
                            totalSize = length > long.MaxValue - totalSize
                                ? long.MaxValue
                                : totalSize + length;
                        }
                        catch (Exception ex) when (
                            ex is IOException ||
                            ex is UnauthorizedAccessException ||
                            ex is System.Security.SecurityException)
                        {
                            // One raced or unreadable file must not discard the
                            // sizes already collected from the rest of the addon.
                        }
                    }
                }
            }

            return totalSize;
        }

        private static bool TryGetFileAttributes(
            string path,
            out FileAttributes attributes)
        {
            try
            {
                attributes = File.GetAttributes(path);
                return true;
            }
            catch (Exception ex) when (
                ex is IOException ||
                ex is UnauthorizedAccessException ||
                ex is System.Security.SecurityException)
            {
                attributes = default;
                return false;
            }
        }

        private HashSet<string>? CaptureDisabledAddonIdsForScan()
        {
            if (gmodAddonStateStore == null)
            {
                return null;
            }

            try
            {
                var snapshot = gmodAddonStateStore.ReadSnapshot();
                return snapshot.IsValidFormat
                    ? new HashSet<string>(snapshot.DisabledIds, StringComparer.Ordinal)
                    : null;
            }
            catch (Exception ex)
            {
                errorHandler.HandleWarning(
                    $"Failed to read addonnomount.txt once for Workshop scan: {ex.Message}",
                    "ScanWorkshopFolderSoftAsync");
                return null;
            }
        }

        private bool DirectoryHasAddonPayload(
            string directoryPath,
            string operationName,
            bool logInvalidPayload = true)
        {
            var result = AddonPayloadValidator.Validate(directoryPath);
            if (result.IsValid)
            {
                return true;
            }

            if (logInvalidPayload &&
                !string.IsNullOrWhiteSpace(directoryPath) &&
                Directory.Exists(directoryPath))
            {
                errorHandler.HandleInfo(
                    $"Skipping invalid addon payload at {directoryPath}: {string.Join("; ", result.Reasons)}",
                    operationName);
            }

            return false;
        }

        internal void ValidatePath(string? path, string paramName)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                throw new ArgumentException("Path cannot be null or empty.", paramName);
            }

            // Check for invalid characters
            char[] invalidChars = Path.GetInvalidPathChars();
            if (path.IndexOfAny(invalidChars) >= 0)
            {
                throw new ArgumentException($"Path contains invalid characters: {path}", paramName);
            }

            // Prevent path traversal attacks - enhanced check
            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(path);
            }
            catch (Exception ex)
            {
                throw new ArgumentException($"Invalid path format: {path}", paramName, ex);
            }
            
            // Check for Windows special paths
            if (path.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith(@"\\.\", StringComparison.OrdinalIgnoreCase) ||
                (path.StartsWith(@"\\", StringComparison.OrdinalIgnoreCase) && path.Length > 1 && path[1] == '\\'))
            {
                throw new ArgumentException($"Special path format not allowed: {path}", paramName);
            }

            // Ensure the path is within expected boundaries
            if (!string.IsNullOrEmpty(workshopPath) && !string.IsNullOrEmpty(managerPath))
            {
                bool isInWorkshop = IsPathWithinRoot(fullPath, workshopPath);
                bool isInManager = IsPathWithinRoot(fullPath, managerPath);
                bool isInGmodCache = IsPathWithinRoot(fullPath, gmodCachePath);
                bool isInAppDirectory = IsPathWithinRoot(
                    fullPath,
                    AppDomain.CurrentDomain.BaseDirectory);
                bool isInGmodRoot = IsPathWithinRoot(fullPath, gmodRootPath);
                
                if (!isInWorkshop && !isInManager && !isInGmodCache && !isInAppDirectory && !isInGmodRoot)
                {
                    throw new ArgumentException($"Path is outside allowed directories: {path}", paramName);
                }
            }
        }

        private static bool GetStrictLinkModeFromEnvironment()
        {
            var value = Environment.GetEnvironmentVariable("GAM_STRICT_LINK_MODE");
            if (string.IsNullOrWhiteSpace(value))
            {
                return false;
            }

            return value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase);
        }

    }
}
