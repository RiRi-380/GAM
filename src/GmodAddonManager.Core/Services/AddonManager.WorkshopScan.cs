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

            FinalizeWorkshopInventoryOutcome outcome;
            await _workshopScanGate.WaitAsync();
            try
            {
                cached = TryGetScanCache();
                if (cached != null)
                {
                    return cached;
                }

                var scanResult = await modeStrategy.ScanWorkshopFolderAsync(this);
                outcome = await FinalizeWorkshopInventoryCoreAsync(scanResult);
                StoreScanCache(outcome.VisibleAddons);
            }
            finally
            {
                _workshopScanGate.Release();
            }

            // Perform irreversible quarantined file deletion and external runtime/membership
            // callbacks strictly outside _workshopScanGate, L1, and L2.
            if (outcome.QuarantinedCleanup.HasWork)
            {
                DeleteQuarantinedWorkshopAddonFiles(outcome.QuarantinedCleanup);
            }

            if (outcome.Snapshot.IsAuthoritative)
            {
                await ApplyMembershipChangesAsync(
                    outcome.Snapshot,
                    "FinalizeWorkshopInventory",
                    outcome.SmartReconciliation,
                    outcome.Observation);
            }

            return outcome.VisibleAddons;
        }

        private sealed class FinalizeWorkshopInventoryOutcome
        {
            public FinalizeWorkshopInventoryOutcome(
                List<WorkshopAddon> visibleAddons,
                SteamWorkshopSnapshot snapshot,
                SubscriptionObservationResult observation,
                SmartAssetReconciliationResult? smartReconciliation,
                QuarantinedCleanupBatch quarantinedCleanup)
            {
                VisibleAddons = visibleAddons;
                Snapshot = snapshot;
                Observation = observation;
                SmartReconciliation = smartReconciliation;
                QuarantinedCleanup = quarantinedCleanup;
            }

            public List<WorkshopAddon> VisibleAddons { get; }
            public SteamWorkshopSnapshot Snapshot { get; }
            public SubscriptionObservationResult Observation { get; }
            public SmartAssetReconciliationResult? SmartReconciliation { get; }
            public QuarantinedCleanupBatch QuarantinedCleanup { get; }
        }

        private static bool HasSamePruneIdentity(WorkshopAddon live, WorkshopAddon baseline)
        {
            return live.IsLocal == baseline.IsLocal &&
                   live.IsGmaFile == baseline.IsGmaFile &&
                   live.IsAvailable == baseline.IsAvailable &&
                   live.Size == baseline.Size &&
                   live.LastUpdated == baseline.LastUpdated &&
                   live.WorkshopUpdatedAtUtc == baseline.WorkshopUpdatedAtUtc &&
                   string.Equals(live.FolderPath, baseline.FolderPath, StringComparison.Ordinal) &&
                   string.Equals(live.Title, baseline.Title, StringComparison.Ordinal) &&
                   string.Equals(live.LocalMountPath, baseline.LocalMountPath, StringComparison.Ordinal) &&
                   string.Equals(live.LocalManagedPath, baseline.LocalManagedPath, StringComparison.Ordinal);
        }

        private bool HasNewAssetReferenceSinceBaseline(
            string addonId,
            IReadOnlyDictionary<string, HashSet<string>> baselineAssetReferences)
        {
            baselineAssetReferences.TryGetValue(addonId, out var baselineAssets);
            foreach (var asset in configuration.Assets)
            {
                if (asset.Addons.Contains(addonId) || asset.AddonStates.ContainsKey(addonId))
                {
                    if (baselineAssets == null || !baselineAssets.Contains(asset.Id))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        private bool ShouldPreserveConcurrentEntry(
            string addonId,
            DetachedWorkshopScanResult scanResult,
            Asset? referencingAsset = null)
        {
            if (referencingAsset != null)
            {
                if (!scanResult.BaselineAssetReferences.TryGetValue(addonId, out var baselineAssets) ||
                    !baselineAssets.Contains(referencingAsset.Id))
                {
                    return true;
                }
            }

            if (configuration.AddonMetadata.TryGetValue(addonId, out var liveMetadata))
            {
                if (!scanResult.BaselineSnapshot.TryGetValue(addonId, out var baselineMetadata) ||
                    !scanResult.BaselineRefs.TryGetValue(addonId, out var baselineRef))
                {
                    return true;
                }

                if (!ReferenceEquals(liveMetadata, baselineRef) ||
                    !HasSamePruneIdentity(liveMetadata, baselineMetadata))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsPlaceholderAddonTitle(string addonId, string? title)
        {
            return string.IsNullOrWhiteSpace(title) ||
                   string.Equals(title, addonId, StringComparison.Ordinal) ||
                   string.Equals(title, $"Workshop-{addonId}", StringComparison.Ordinal);
        }

        private static bool ApplyScannedAddonMetadataLocked(
            WorkshopAddon live,
            WorkshopAddon scanned,
            WorkshopAddon? baseline)
        {
            var changed = false;
            var insertedConcurrently = baseline == null;

            if (!insertedConcurrently || string.IsNullOrWhiteSpace(live.FolderPath))
            {
                if (!string.Equals(live.FolderPath, scanned.FolderPath, StringComparison.Ordinal))
                {
                    live.FolderPath = scanned.FolderPath;
                    changed = true;
                }
            }
            if (!insertedConcurrently)
            {
                if (live.IsGmaFile != scanned.IsGmaFile)
                {
                    live.IsGmaFile = scanned.IsGmaFile;
                    changed = true;
                }
                if (live.IsEnabled != scanned.IsEnabled)
                {
                    live.IsEnabled = scanned.IsEnabled;
                    changed = true;
                }
            }
            if (!insertedConcurrently || live.Size <= 0)
            {
                if (live.Size != scanned.Size)
                {
                    live.Size = scanned.Size;
                    changed = true;
                }
                if (live.LastUpdated != scanned.LastUpdated)
                {
                    live.LastUpdated = scanned.LastUpdated;
                    changed = true;
                }
            }
            if (!insertedConcurrently || live.WorkshopUpdatedAtUtc == null)
            {
                if (live.WorkshopUpdatedAtUtc != scanned.WorkshopUpdatedAtUtc)
                {
                    live.WorkshopUpdatedAtUtc = scanned.WorkshopUpdatedAtUtc;
                    changed = true;
                }
            }
            if (!insertedConcurrently)
            {
                if (live.IsLocal != scanned.IsLocal)
                {
                    live.IsLocal = scanned.IsLocal;
                    changed = true;
                }
                if (!string.Equals(live.LocalMountPath, scanned.LocalMountPath, StringComparison.Ordinal))
                {
                    live.LocalMountPath = scanned.LocalMountPath;
                    changed = true;
                }
                if (!string.Equals(live.LocalManagedPath, scanned.LocalManagedPath, StringComparison.Ordinal))
                {
                    live.LocalManagedPath = scanned.LocalManagedPath;
                    changed = true;
                }
            }
            if (!insertedConcurrently || string.IsNullOrWhiteSpace(live.Author))
            {
                if (!string.Equals(live.Author, scanned.Author, StringComparison.Ordinal))
                {
                    live.Author = scanned.Author;
                    changed = true;
                }
            }
            if (!insertedConcurrently || string.IsNullOrWhiteSpace(live.Description))
            {
                if (!string.Equals(live.Description, scanned.Description, StringComparison.Ordinal))
                {
                    live.Description = scanned.Description;
                    changed = true;
                }
            }
            if (!insertedConcurrently || string.IsNullOrWhiteSpace(live.ThumbnailUrl))
            {
                if (!string.Equals(live.ThumbnailUrl, scanned.ThumbnailUrl, StringComparison.Ordinal))
                {
                    live.ThumbnailUrl = scanned.ThumbnailUrl;
                    changed = true;
                }
            }

            var typeUnchangedSinceBaseline = baseline != null &&
                string.Equals(live.Type, baseline.Type, StringComparison.Ordinal) &&
                live.TypeMetadataStatus == baseline.TypeMetadataStatus;
            if (typeUnchangedSinceBaseline ||
                (insertedConcurrently && string.IsNullOrWhiteSpace(live.Type)))
            {
                if (!string.Equals(live.Type, scanned.Type, StringComparison.Ordinal))
                {
                    live.Type = scanned.Type;
                    changed = true;
                }
                if (live.TypeMetadataStatus != scanned.TypeMetadataStatus)
                {
                    live.TypeMetadataStatus = scanned.TypeMetadataStatus;
                    changed = true;
                }
            }

            var liveTags = live.Tags ?? Array.Empty<string>();
            var baselineTags = baseline?.Tags ?? Array.Empty<string>();
            var scannedTags = scanned.Tags ?? Array.Empty<string>();
            var tagsUnchangedSinceBaseline = baseline != null &&
                liveTags.SequenceEqual(baselineTags, StringComparer.Ordinal) &&
                live.TagsMetadataStatus == baseline.TagsMetadataStatus;
            if (tagsUnchangedSinceBaseline ||
                (insertedConcurrently && liveTags.Length == 0 && scannedTags.Length > 0))
            {
                if (!liveTags.SequenceEqual(scannedTags, StringComparer.Ordinal))
                {
                    live.Tags = scannedTags.ToArray();
                    changed = true;
                }
                if (live.TagsMetadataStatus != scanned.TagsMetadataStatus)
                {
                    live.TagsMetadataStatus = scanned.TagsMetadataStatus;
                    changed = true;
                }
            }

            // Never overwrite a title concurrently inserted or updated while scan I/O was in flight.
            var canUpdateTitle = baseline != null
                ? string.Equals(live.Title, baseline.Title, StringComparison.Ordinal) &&
                  live.NeedsTitleUpdate == baseline.NeedsTitleUpdate
                : IsPlaceholderAddonTitle(live.Id, live.Title) &&
                  !IsPlaceholderAddonTitle(scanned.Id, scanned.Title);
            if (canUpdateTitle)
            {
                if (!string.Equals(live.Title, scanned.Title, StringComparison.Ordinal))
                {
                    live.Title = scanned.Title;
                    changed = true;
                }
                if (live.NeedsTitleUpdate != scanned.NeedsTitleUpdate)
                {
                    live.NeedsTitleUpdate = scanned.NeedsTitleUpdate;
                    changed = true;
                }
            }

            return changed;
        }

        private async Task<FinalizeWorkshopInventoryOutcome> FinalizeWorkshopInventoryCoreAsync(
            DetachedWorkshopScanResult scanResult)
        {
            var snapshot = GetWorkshopSnapshotFromCache();
            List<WorkshopAddon> visibleAddons;
            SubscriptionObservationResult observation;
            SmartAssetReconciliationResult? smartReconciliation = null;
            var prunedDeletedWorkshopIds = new List<string>();
            var quarantinedCleanup = QuarantinedCleanupBatch.Empty;

            await assetStatesGate.WaitAsync();
            try
            {
                int computedPendingDownloadCount;
                using (var tx = BeginConfigurationTransaction())
                {
                    try
                    {
                        var changed = scanResult.CacheTagsUpdated;

                        if (scanResult.EnsureSubscribeAssetNormalized)
                        {
                            var subscribeAsset = configuration.Assets.FirstOrDefault(a => a.Id == SubscribeSystemAssetId);
                            if (subscribeAsset == null)
                            {
                                subscribeAsset = new Asset("Subscribe Asset", true)
                                {
                                    Id = SubscribeSystemAssetId
                                };
                                configuration.Assets.Insert(0, subscribeAsset);
                                changed = true;
                            }

                            var needsSubscribeFix =
                                subscribeAsset.Name != "Subscribe Asset" ||
                                !subscribeAsset.IsSystem ||
                                subscribeAsset.IsFavorite ||
                                !subscribeAsset.ContainsAllAddons() ||
                                subscribeAsset.Addons.Count != 1 ||
                                subscribeAsset.AddonStates.Count > 0;
                            if (needsSubscribeFix)
                            {
                                subscribeAsset.Name = "Subscribe Asset";
                                subscribeAsset.IsSystem = true;
                                subscribeAsset.IsFavorite = false;
                                subscribeAsset.SetAllAddons();
                                subscribeAsset.AddonStates.Clear();
                                changed = true;
                            }
                        }

                        var authoritativeSubscribedIds = snapshot.IsAuthoritative
                            ? new HashSet<string>(snapshot.SubscribedIds, StringComparer.Ordinal)
                            : null;

                        if (authoritativeSubscribedIds != null)
                        {
                            foreach (var deletedId in scanResult.DeletedWorkshopIds)
                            {
                                // Never prune an addon that re-subscribed, was replaced/updated
                                // concurrently, or gained a new asset reference during detached scan I/O.
                                if (authoritativeSubscribedIds.Contains(deletedId))
                                {
                                    continue;
                                }
                                if (!scanResult.BaselineSnapshot.TryGetValue(deletedId, out var baselineAddon) ||
                                    !scanResult.BaselineRefs.TryGetValue(deletedId, out var baselineRef))
                                {
                                    continue;
                                }
                                if (configuration.AddonMetadata.TryGetValue(deletedId, out var liveAddon))
                                {
                                    if (!ReferenceEquals(liveAddon, baselineRef) ||
                                        !HasSamePruneIdentity(liveAddon, baselineAddon))
                                    {
                                        continue;
                                    }
                                }
                                if (HasNewAssetReferenceSinceBaseline(deletedId, scanResult.BaselineAssetReferences))
                                {
                                    continue;
                                }

                                if (configuration.AddonMetadata.ContainsKey(deletedId) ||
                                    configuration.Assets.Any(a => a.Addons.Contains(deletedId) || a.AddonStates.ContainsKey(deletedId)))
                                {
                                    RemoveAddonFromCurrentInventory(deletedId);
                                    prunedDeletedWorkshopIds.Add(deletedId);
                                    changed = true;
                                }
                            }
                        }

                        foreach (var missingSubscribedId in scanResult.MissingSubscribedWorkshopIds)
                        {
                            if (configuration.AddonMetadata.TryGetValue(missingSubscribedId, out var liveMissing))
                            {
                                if (liveMissing.IsEnabled || !liveMissing.NeedsTitleUpdate)
                                {
                                    liveMissing.IsEnabled = false;
                                    liveMissing.NeedsTitleUpdate = true;
                                    changed = true;
                                }
                            }
                        }

                        foreach (var removedLocalId in scanResult.RemovedLocalAddonIds)
                        {
                            if (!scanResult.BaselineSnapshot.TryGetValue(removedLocalId, out var baselineLocal) ||
                                !scanResult.BaselineRefs.TryGetValue(removedLocalId, out var baselineLocalRef))
                            {
                                continue;
                            }
                            if (configuration.AddonMetadata.TryGetValue(removedLocalId, out var liveLocal))
                            {
                                if (!ReferenceEquals(liveLocal, baselineLocalRef) ||
                                    !liveLocal.IsLocal ||
                                    !HasSamePruneIdentity(liveLocal, baselineLocal) ||
                                    LocalAddonExistsOnDisk(liveLocal))
                                {
                                    continue;
                                }
                            }
                            if (HasNewAssetReferenceSinceBaseline(removedLocalId, scanResult.BaselineAssetReferences))
                            {
                                continue;
                            }

                            if (configuration.AddonMetadata.Remove(removedLocalId))
                            {
                                changed = true;
                            }
                            foreach (var asset in configuration.Assets)
                            {
                                if (asset.ContainsAllAddons() || asset.Addons.Contains(removedLocalId))
                                {
                                    asset.RemoveAddon(removedLocalId);
                                    asset.AddonStates.Remove(removedLocalId);
                                    changed = true;
                                }
                            }
                            if (configuration.JunctionHistory.Remove(removedLocalId))
                            {
                                changed = true;
                            }
                        }

                        var appliedAddons = new List<WorkshopAddon>(scanResult.Addons.Count);
                        foreach (var scannedAddon in scanResult.Addons)
                        {
                            if (configuration.AddonMetadata.TryGetValue(scannedAddon.Id, out var liveAddon))
                            {
                                scanResult.BaselineSnapshot.TryGetValue(scannedAddon.Id, out var baselineAddon);
                                changed |= ApplyScannedAddonMetadataLocked(liveAddon, scannedAddon, baselineAddon);
                                appliedAddons.Add(liveAddon);
                            }
                            else
                            {
                                configuration.AddonMetadata[scannedAddon.Id] = scannedAddon;
                                changed = true;
                                appliedAddons.Add(scannedAddon);
                            }
                        }

                        observation = ObserveSubscriptions(configuration, snapshot);
                        changed |= observation.Changed;

                        if (!snapshot.IsAuthoritative)
                        {
                            computedPendingDownloadCount = 0;
                            if (changed)
                            {
                                await SaveConfigurationFromTransactionAsync(tx);
                            }
                            visibleAddons = appliedAddons;
                        }
                        else
                        {
                            var subscribedIds = authoritativeSubscribedIds!;
                            visibleAddons = appliedAddons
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

                            computedPendingDownloadCount = subscribedIds.Except(visibleWorkshopIds, StringComparer.Ordinal).Count();

                            foreach (var addon in visibleAddons.Where(addon => !addon.IsLocal))
                            {
                                if (!addon.IsAvailable || addon.IsDownloadPending)
                                {
                                    addon.IsAvailable = true;
                                    addon.IsDownloadPending = false;
                                    changed = true;
                                }
                                if (configuration.SubscriptionFirstSeenAtUtc.TryGetValue(addon.Id, out var firstSeen) &&
                                    addon.FirstSeenSubscribedAtUtc != firstSeen)
                                {
                                    addon.FirstSeenSubscribedAtUtc = firstSeen;
                                    changed = true;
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
                                        if (ShouldPreserveConcurrentEntry(addonId, scanResult, asset))
                                        {
                                            continue;
                                        }
                                        asset.RemoveAddon(addonId);
                                        changed = true;
                                    }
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
                                    if (ShouldPreserveConcurrentEntry(addonId, scanResult) ||
                                        HasNewAssetReferenceSinceBaseline(addonId, scanResult.BaselineAssetReferences))
                                    {
                                        continue;
                                    }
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
                                await SaveConfigurationFromTransactionAsync(tx);
                            }
                        }

                        // Publish PendingDownloadCount only after durable commit succeeds so a
                        // rolled-back scan can never overwrite a concurrent observation.
                        PublishPendingDownloadCount(computedPendingDownloadCount);
                    }
                    catch
                    {
                        RollbackConfigurationTransaction(tx, nameof(FinalizeWorkshopInventoryCoreAsync));
                        throw;
                    }
                }

                // Atomically quarantine only actually-pruned orphan paths while L1 is still held.
                if (prunedDeletedWorkshopIds.Count > 0)
                {
                    quarantinedCleanup = QuarantineDeletedWorkshopAddonFilesLocked(
                        prunedDeletedWorkshopIds,
                        scanResult.ScanStartedAtUtc);
                }
            }
            finally
            {
                assetStatesGate.Release();
            }

            return new FinalizeWorkshopInventoryOutcome(
                visibleAddons,
                snapshot,
                observation,
                smartReconciliation,
                quarantinedCleanup);
        }

        internal async Task<DetachedWorkshopScanResult> ScanWorkshopFolderHardAsync()
        {
            var addons = new List<WorkshopAddon>();
            var processedIds = new HashSet<string>(StringComparer.Ordinal);
            if (configuration == null)
            {
                throw new InvalidOperationException("Configuration not initialized.");
            }

            var scanBaseline = await CaptureScanBaselineSnapshotAsync();
            var metadataSnapshot = scanBaseline.WorkingMetadata;
            
            errorHandler.HandleInfo($"Starting ScanWorkshopFolderAsync - gmodCacheAddonsPath: {gmodCacheAddonsPath ?? "null"}", "ScanWorkshopFolderAsync");
            
            // 1. 管理フォルダのアドオンをスキャン
            if (Directory.Exists(addonsPath))
            {
                var directories = Directory.GetDirectories(addonsPath);
                
                foreach (var directory in directories)
                {
                    string addonId = Path.GetFileName(directory);
                    if (string.IsNullOrWhiteSpace(addonId) ||
                        addonId.StartsWith(".", StringComparison.Ordinal) ||
                        string.Equals(addonId, CleanupQuarantineDirectoryName, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    processedIds.Add(addonId);
                    
                    // 保存されているメタデータがある場合は優先的に使用（デタッチ済みクローンを編集）
                    if (metadataSnapshot.TryGetValue(addonId, out var savedAddon))
                    {
                        savedAddon.FolderPath = directory;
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
                        var addon = await ScanAddonAsync(directory);
                        if (addon != null)
                        {
                            addon.IsGmaFile = IsGmaAddonRuntime(addonId);
                            metadataSnapshot[addonId] = addon;
                            addons.Add(addon);
                        }
                    }
                }
            }
            
            // 2. メタデータに保存されているが、まだ処理されていないアドオン（主にGMAファイル）を追加
            foreach (var kvp in metadataSnapshot)
            {
                if (!processedIds.Contains(kvp.Key))
                {
                    bool addonExists = false;
                    
                    if (kvp.Value.IsGmaFile)
                    {
                        string? gmaPath = null;
                            
                            string managedGmaPath = Path.Combine(addonsPath, $"{kvp.Key}.gma");
                            if (File.Exists(managedGmaPath))
                            {
                                gmaPath = managedGmaPath;
                                addonExists = true;
                            }
                            
                            if (!addonExists && !string.IsNullOrEmpty(gmodCacheAddonsPath))
                            {
                                gmaPath = Path.Combine(gmodCacheAddonsPath, $"{kvp.Key}.gma");
                                if (File.Exists(gmaPath))
                                {
                                    addonExists = true;
                                }
                                else
                                {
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
                        string managedDirPath = Path.Combine(addonsPath, kvp.Key);
                        if (Directory.Exists(managedDirPath))
                        {
                            addonExists = true;
                        }
                    }
                    
                    if (addonExists)
                    {
                        addons.Add(kvp.Value);
                        processedIds.Add(kvp.Key);
                    }
                }
            }
            
            errorHandler.HandleInfo($"Cache scan check - gmodCacheAddonsPath: {gmodCacheAddonsPath ?? "null"}, Exists: {(!string.IsNullOrEmpty(gmodCacheAddonsPath) && Directory.Exists(gmodCacheAddonsPath))}", "ScanWorkshopFolderAsync");
            
            if (!string.IsNullOrEmpty(gmodCacheAddonsPath) && Directory.Exists(gmodCacheAddonsPath))
            {
                errorHandler.HandleInfo($"Scanning cache directory: {gmodCacheAddonsPath}", "ScanWorkshopFolderAsync");
                var gmaFiles = Directory.GetFiles(gmodCacheAddonsPath, "*.gma");
                
                foreach (var gmaFile in gmaFiles)
                {
                    string addonId = Path.GetFileNameWithoutExtension(gmaFile);
                    
                    if (processedIds.Contains(addonId))
                        continue;
                        
                    processedIds.Add(addonId);
                    
                    if (metadataSnapshot.TryGetValue(addonId, out var savedAddon))
                    {
                        savedAddon.FolderPath = gmaFile;
                        savedAddon.IsGmaFile = true;
                        savedAddon.IsEnabled = File.Exists(gmaFile);
                        addons.Add(savedAddon);
                    }
                    else
                    {
                        var addon = new WorkshopAddon(addonId, gmaFile);
                        addon.IsGmaFile = true;
                        addon.IsEnabled = true;
                        
                        ReadGmaMetadata(gmaFile, addon);
                        
                        if (string.IsNullOrWhiteSpace(addon.Title))
                        {
                            addon.Title = $"Workshop-{addonId}";
                        }
                        
                        var fileInfo = new FileInfo(gmaFile);
                        addon.Size = fileInfo.Length;
                        addon.LastUpdated = fileInfo.LastWriteTimeUtc;
                        
                        metadataSnapshot[addonId] = addon;
                        addons.Add(addon);
                    }
                }
                
                errorHandler.HandleInfo($"Found {gmaFiles.Length} GMA files in cache directory", "ScanWorkshopFolderAsync");
            }

            // 4. Workshopから削除されたアドオンの計測（適用・ファイル削除はFinalizeトランザクションで実施）
            var (deletedAddonIds, missingSubscribedIds) = MeasureDeletedWorkshopAddons(metadataSnapshot, addons);
            if (deletedAddonIds.Count > 0)
            {
                addons = addons.Where(a => !deletedAddonIds.Contains(a.Id)).ToList();
            }

            var (localAddons, removedLocalIds) = await ScanLocalAddonsDetachedAsync(metadataSnapshot);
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
            return new DetachedWorkshopScanResult(
                addons,
                scanBaseline.BaselineClones,
                scanBaseline.BaselineRefs,
                scanBaseline.BaselineAssetReferences,
                scanBaseline.ScanStartedAtUtc,
                deletedAddonIds,
                missingSubscribedIds,
                removedLocalIds,
                ensureSubscribeAssetNormalized: false,
                cacheTagsUpdated: updatedFromCache);
        }

        internal async Task<DetachedWorkshopScanResult> ScanWorkshopFolderSoftAsync()
        {
            var addons = new List<WorkshopAddon>();
            var processedIds = new HashSet<string>(StringComparer.Ordinal);
            if (configuration == null)
            {
                throw new InvalidOperationException("Configuration not initialized.");
            }

            var scanBaseline = await CaptureScanBaselineSnapshotAsync();
            var metadataSnapshot = scanBaseline.WorkingMetadata;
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
                        if (metadataSnapshot.TryGetValue(entry.AddonId, out var savedAddon))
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
                        metadataSnapshot[result.AddonId] = result.Addon;
                    }

                    addons.Add(result.Addon);
                }
            }

            foreach (var kvp in metadataSnapshot)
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

                    if (metadataSnapshot.TryGetValue(addonId, out var savedAddon))
                    {
                        savedAddon.FolderPath = gmaFile;
                        savedAddon.IsGmaFile = true;
                        savedAddon.IsEnabled = IsEnabledForScan(addonId);
                        var fileInfo = new FileInfo(gmaFile);
                        savedAddon.Size = fileInfo.Length;
                        savedAddon.LastUpdated = fileInfo.LastWriteTimeUtc;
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

                        metadataSnapshot[addonId] = addon;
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

            var (deletedAddonIds, missingSubscribedIds) = MeasureDeletedWorkshopAddons(metadataSnapshot, addons);
            if (deletedAddonIds.Count > 0)
            {
                addons = addons.Where(a => !deletedAddonIds.Contains(a.Id)).ToList();
            }

            var (localAddons, removedLocalIds) = await ScanLocalAddonsDetachedAsync(metadataSnapshot);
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
            return new DetachedWorkshopScanResult(
                addons,
                scanBaseline.BaselineClones,
                scanBaseline.BaselineRefs,
                scanBaseline.BaselineAssetReferences,
                scanBaseline.ScanStartedAtUtc,
                deletedAddonIds,
                missingSubscribedIds,
                removedLocalIds,
                ensureSubscribeAssetNormalized: true,
                cacheTagsUpdated: updatedFromCache);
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
                if (!snapshot.IsAuthoritative)
                {
                    return false;
                }

                subscribedAddonIds.UnionWith(snapshot.SubscribedIds);
                return true;
            }
            catch (Exception ex)
            {
                SafeLogWarning($"Failed to read Steam Workshop subscription cache: {ex.Message}", operationName);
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
            (List<WorkshopAddon> Added, SteamWorkshopSnapshot Snapshot, SmartAssetReconciliationResult? SmartReconciliation, SubscriptionObservationResult Observation) scanOutcome;
            await _workshopScanGate.WaitAsync();
            try
            {
                scanOutcome = await ScanForNewAddonsCoreAsync();
            }
            finally
            {
                _workshopScanGate.Release();
            }

            // Apply membership/runtime follow-up strictly outside _workshopScanGate so
            // external callbacks can never deadlock by re-entering a scan.
            await ApplyMembershipChangesAsync(
                scanOutcome.Snapshot,
                "ScanForNewAddons",
                scanOutcome.SmartReconciliation,
                scanOutcome.Observation);

            return scanOutcome.Added;
        }

        private async Task<(List<WorkshopAddon> Added, SteamWorkshopSnapshot Snapshot, SmartAssetReconciliationResult? SmartReconciliation, SubscriptionObservationResult Observation)> ScanForNewAddonsCoreAsync()
        {
            const int maxReloadRetries = 2;
            for (var attempt = 0; attempt <= maxReloadRetries; attempt++)
            {
            var newAddons = new List<WorkshopAddon>();
            Configuration config;

            HashSet<string> knownMetadataIds;
            Dictionary<string, DateTime> firstSeenSnapshot;
            await assetStatesGate.WaitAsync();
            try
            {
                config = configuration ?? throw new InvalidOperationException("Configuration not initialized.");
                knownMetadataIds = new HashSet<string>(config.AddonMetadata.Keys, StringComparer.Ordinal);
                firstSeenSnapshot = new Dictionary<string, DateTime>(
                    config.SubscriptionFirstSeenAtUtc,
                    StringComparer.Ordinal);
            }
            finally
            {
                assetStatesGate.Release();
            }

            var workshopSnapshot = GetWorkshopSnapshotFromCache();
            var subscriptionTruthAvailable = workshopSnapshot.IsAuthoritative;
            var cachedAddonIds = new HashSet<string>(
                workshopSnapshot.SubscribedIds,
                StringComparer.Ordinal);
            if (subscriptionTruthAvailable && cachedAddonIds.Count > 0)
            {
                errorHandler?.HandleInfo($"Found {cachedAddonIds.Count} addon IDs in Steam Workshop cache", "ScanForNewAddonsAsync");
            }
            
            // Scan actual workshop folder for directories
            var workshopDirs = GetVisibleWorkshopDirectoriesOrEmpty("ScanForNewAddonsAsync");
            var downloadedAddonIds = new HashSet<string>(StringComparer.Ordinal);
            
            foreach (var dir in workshopDirs)
            {
                string dirName = Path.GetFileName(dir);
                if (string.IsNullOrWhiteSpace(dirName))
                    continue;
                
                if (!long.TryParse(dirName, out _))
                    continue;

                if (!DirectoryHasAddonPayload(dir, "ScanForNewAddonsAsync"))
                {
                    errorHandler?.HandleInfo($"Skipping empty workshop directory: {dir}", "ScanForNewAddonsAsync");
                    continue;
                }

                downloadedAddonIds.Add(dirName);
                    
                if (knownMetadataIds.Contains(dirName))
                    continue;
                    
                if (junctionService.IsJunction(dir))
                    continue;
                    
                var addon = new WorkshopAddon
                {
                    Id = dirName,
                    Title = $"Workshop-{dirName}",
                    IsEnabled = true,
                    IsGmaFile = IsGmaAddonRuntime(dirName),
                    IsAvailable = true,
                    IsDownloadPending = false,
                    FirstSeenSubscribedAtUtc =
                        firstSeenSnapshot.TryGetValue(dirName, out var firstSeen)
                            ? firstSeen
                            : (DateTime?)null
                };
                
                try
                {
                    var dirInfo = new DirectoryInfo(dir);
                    addon.Size = await CalculateDirectorySizeAsync(dirInfo);
                    addon.LastUpdated = dirInfo.LastWriteTimeUtc;
                    
                    var gmaFiles = Directory.GetFiles(dir, "*.gma");
                    if (gmaFiles.Length > 0)
                    {
                        ReadGmaMetadata(gmaFiles[0], addon);
                    }
                }
                catch (Exception)
                {
                    errorHandler?.HandleWarning($"Failed to read GMA metadata for addon {addon.Id}", "ReadGmaMetadata");
                }
                
                newAddons.Add(addon);
                knownMetadataIds.Add(dirName);
            }
            
            // Also scan cache folder for new GMA files
            if (!string.IsNullOrEmpty(gmodCachePath) && Directory.Exists(gmodCachePath))
            {
                var gmaFiles = Directory.GetFiles(gmodCachePath, "*.gma");
                
                foreach (var gmaFile in gmaFiles)
                {
                    string addonId = Path.GetFileNameWithoutExtension(gmaFile);
                    
                    if (!long.TryParse(addonId, out _))
                        continue;

                    if (subscriptionTruthAvailable && !cachedAddonIds.Contains(addonId))
                        continue;

                    if (!AddonPayloadValidator.HasGmaHeader(gmaFile))
                        continue;

                    downloadedAddonIds.Add(addonId);
                        
                    if (knownMetadataIds.Contains(addonId))
                        continue;
                        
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
                            firstSeenSnapshot.TryGetValue(addonId, out var firstSeen)
                                ? firstSeen
                                : (DateTime?)null
                    };
                    
                    ReadGmaMetadata(gmaFile, addon);
                    
                    newAddons.Add(addon);
                    knownMetadataIds.Add(addonId);
                }
            }
            
            SubscriptionObservationResult observation;
            SmartAssetReconciliationResult? smartReconciliation = null;
            var addedInTransaction = new List<WorkshopAddon>();

            var reloadedDuringScan = false;
            await assetStatesGate.WaitAsync();
            try
            {
                var liveConfig = configuration ?? throw new InvalidOperationException("Configuration not initialized.");
                if (!ReferenceEquals(liveConfig, config))
                {
                    if (attempt < maxReloadRetries)
                    {
                        reloadedDuringScan = true;
                    }
                    else
                    {
                        throw new InvalidOperationException(
                            "Configuration was reloaded repeatedly during workshop scan; scan aborted without mutating configuration.");
                    }
                }

                if (!reloadedDuringScan)
                {
                    using var tx = BeginConfigurationTransaction();
                    try
                    {
                        observation = ObserveSubscriptions(config, workshopSnapshot);
                        var computedPendingDownloadCount = subscriptionTruthAvailable
                            ? cachedAddonIds.Except(downloadedAddonIds, StringComparer.Ordinal).Count()
                            : 0;
                        foreach (var addon in newAddons)
                        {
                            if (!config.AddonMetadata.ContainsKey(addon.Id))
                            {
                                if (config.SubscriptionFirstSeenAtUtc.TryGetValue(addon.Id, out var liveFirstSeen))
                                {
                                    addon.FirstSeenSubscribedAtUtc = liveFirstSeen;
                                }
                                config.AddonMetadata[addon.Id] = addon;
                                addedInTransaction.Add(addon);
                            }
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
                            addedInTransaction.Count > 0 ||
                            metadataChanged ||
                            smartReconciliation?.ConfigurationChanged == true)
                        {
                            await SaveConfigurationFromTransactionAsync(tx);
                        }

                        PublishPendingDownloadCount(computedPendingDownloadCount);
                    }
                    catch
                    {
                        RollbackConfigurationTransaction(tx, nameof(ScanForNewAddonsAsync));
                        throw;
                    }
                }
                else
                {
                    observation = new SubscriptionObservationResult();
                }
            }
            finally
            {
                assetStatesGate.Release();
            }

            if (reloadedDuringScan)
            {
                continue;
            }

            return (addedInTransaction, workshopSnapshot, smartReconciliation, observation);
            }

            throw new InvalidOperationException("Failed to complete workshop scan after configuration reload.");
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
                List<(string AddonId, string OriginalTitle, bool OriginalNeedsTitleUpdate)> candidates;
                await assetStatesGate.WaitAsync();
                try
                {
                    candidates = configuration.AddonMetadata
                        .Where(kvp => !kvp.Value.IsLocal &&
                               kvp.Value.IsGmaFile &&
                               (kvp.Value.NeedsTitleUpdate ||
                                kvp.Value.Title.StartsWith("Workshop-")))
                        .Select(kvp => (kvp.Key, kvp.Value.Title, kvp.Value.NeedsTitleUpdate))
                        .ToList();
                }
                finally
                {
                    assetStatesGate.Release();
                }

                var discoveredTitles = new List<(string AddonId, string OriginalTitle, bool OriginalNeedsTitleUpdate, string DiscoveredTitle)>();
                foreach (var candidate in candidates)
                {
                    try
                    {
                        var gmaPath = Path.Combine(gmodCachePath, candidate.AddonId, $"{candidate.AddonId}.gma");
                        if (File.Exists(gmaPath))
                        {
                            var title = await ReadGmaTitleOnlyAsync(gmaPath);
                            if (!string.IsNullOrWhiteSpace(title) && !title.StartsWith("Workshop-"))
                            {
                                discoveredTitles.Add((candidate.AddonId, candidate.OriginalTitle, candidate.OriginalNeedsTitleUpdate, title));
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

                await assetStatesGate.WaitAsync();
                try
                {
                    using var tx = BeginConfigurationTransaction();
                    var updated = false;
                    try
                    {
                        foreach (var item in discoveredTitles)
                        {
                            if (configuration.AddonMetadata.TryGetValue(item.AddonId, out var live) &&
                                !live.IsLocal &&
                                live.IsGmaFile &&
                                string.Equals(live.Title, item.OriginalTitle, StringComparison.Ordinal) &&
                                live.NeedsTitleUpdate == item.OriginalNeedsTitleUpdate)
                            {
                                live.Title = item.DiscoveredTitle;
                                live.NeedsTitleUpdate = false;
                                updated = true;
                            }
                        }

                        if (updated)
                        {
                            await SaveConfigurationFromTransactionAsync(tx);
                        }
                    }
                    catch
                    {
                        RollbackConfigurationTransaction(tx, nameof(UpdateAddonTitlesInBackgroundAsync));
                        throw;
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
            List<(string AddonId, string OriginalTitle, bool OriginalNeedsTitleUpdate)> candidates;
            await assetStatesGate.WaitAsync();
            try
            {
                candidates = configuration.AddonMetadata
                    .Where(kvp => !kvp.Value.IsLocal &&
                           kvp.Value.IsGmaFile &&
                           (kvp.Value.Title == kvp.Key || kvp.Value.Title.StartsWith("Workshop-")))
                    .Select(kvp => (kvp.Key, kvp.Value.Title, kvp.Value.NeedsTitleUpdate))
                    .ToList();
            }
            finally
            {
                assetStatesGate.Release();
            }

            if (candidates.Count == 0)
                return;

            var titleTasks = candidates.Select(async candidate =>
            {
                var addonId = candidate.AddonId;
                string? gmaPath = null;

                if (!string.IsNullOrEmpty(gmodCacheAddonsPath))
                {
                    gmaPath = Path.Combine(gmodCacheAddonsPath, $"{addonId}.gma");
                    if (!File.Exists(gmaPath))
                        gmaPath = null;
                }

                if (gmaPath == null && !string.IsNullOrEmpty(gmodCachePath))
                {
                    gmaPath = Path.Combine(gmodCachePath, $"{addonId}.gma");
                    if (!File.Exists(gmaPath))
                        gmaPath = null;
                }

                if (gmaPath != null && File.Exists(gmaPath))
                {
                    string? title = await ReadGmaTitleOnlyAsync(gmaPath);

                    if (!string.IsNullOrEmpty(title) && title != addonId &&
                        title.Length > 3 && !title.Equals("tag", StringComparison.OrdinalIgnoreCase))
                    {
                        return (candidate, DiscoveredTitle: (string?)title);
                    }
                }

                return (candidate, DiscoveredTitle: (string?)null);
            });

            var results = await Task.WhenAll(titleTasks);
            var progressTitles = new List<string>(results.Length);

            await assetStatesGate.WaitAsync();
            try
            {
                using var tx = BeginConfigurationTransaction();
                var updated = false;
                try
                {
                    foreach (var (candidate, discoveredTitle) in results)
                    {
                        if (configuration.AddonMetadata.TryGetValue(candidate.AddonId, out var live))
                        {
                            if (!string.IsNullOrEmpty(discoveredTitle) &&
                                !live.IsLocal &&
                                live.IsGmaFile &&
                                string.Equals(live.Title, candidate.OriginalTitle, StringComparison.Ordinal) &&
                                live.NeedsTitleUpdate == candidate.OriginalNeedsTitleUpdate)
                            {
                                live.Title = discoveredTitle;
                                live.NeedsTitleUpdate = false;
                                updated = true;
                            }
                            progressTitles.Add(live.Title);
                        }
                        else
                        {
                            progressTitles.Add(discoveredTitle ?? candidate.OriginalTitle);
                        }
                    }

                    if (updated)
                    {
                        await SaveConfigurationFromTransactionAsync(tx);
                    }
                }
                catch
                {
                    RollbackConfigurationTransaction(tx, nameof(UpdateCacheAddonTitlesAsync));
                    throw;
                }
            }
            finally
            {
                assetStatesGate.Release();
            }

            if (progress != null)
            {
                var total = progressTitles.Count;
                for (var index = 0; index < total; index++)
                {
                    ReportProgressBestEffort(
                        progress,
                        (index + 1, total, $"Processing: {progressTitles[index]}"),
                        nameof(UpdateCacheAddonTitlesAsync));
                }
            }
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

    internal sealed class ScanBaselineSnapshot
    {
        public ScanBaselineSnapshot(
            Dictionary<string, WorkshopAddon> workingMetadata,
            Dictionary<string, WorkshopAddon> baselineClones,
            Dictionary<string, WorkshopAddon> baselineRefs,
            Dictionary<string, HashSet<string>> baselineAssetReferences,
            DateTime scanStartedAtUtc)
        {
            WorkingMetadata = workingMetadata;
            BaselineClones = baselineClones;
            BaselineRefs = baselineRefs;
            BaselineAssetReferences = baselineAssetReferences;
            ScanStartedAtUtc = scanStartedAtUtc;
        }

        public Dictionary<string, WorkshopAddon> WorkingMetadata { get; }
        public Dictionary<string, WorkshopAddon> BaselineClones { get; }
        public Dictionary<string, WorkshopAddon> BaselineRefs { get; }
        public Dictionary<string, HashSet<string>> BaselineAssetReferences { get; }
        public DateTime ScanStartedAtUtc { get; }
    }

    internal sealed class DetachedWorkshopScanResult
    {
        public DetachedWorkshopScanResult(
            List<WorkshopAddon> addons,
            Dictionary<string, WorkshopAddon> baselineSnapshot,
            Dictionary<string, WorkshopAddon> baselineRefs,
            Dictionary<string, HashSet<string>> baselineAssetReferences,
            DateTime scanStartedAtUtc,
            HashSet<string> deletedWorkshopIds,
            HashSet<string> missingSubscribedWorkshopIds,
            List<string> removedLocalAddonIds,
            bool ensureSubscribeAssetNormalized,
            bool cacheTagsUpdated)
        {
            Addons = addons;
            BaselineSnapshot = baselineSnapshot;
            BaselineRefs = baselineRefs;
            BaselineAssetReferences = baselineAssetReferences;
            ScanStartedAtUtc = scanStartedAtUtc;
            DeletedWorkshopIds = deletedWorkshopIds;
            MissingSubscribedWorkshopIds = missingSubscribedWorkshopIds;
            RemovedLocalAddonIds = removedLocalAddonIds;
            EnsureSubscribeAssetNormalized = ensureSubscribeAssetNormalized;
            CacheTagsUpdated = cacheTagsUpdated;
        }

        public List<WorkshopAddon> Addons { get; }
        public Dictionary<string, WorkshopAddon> BaselineSnapshot { get; }
        public Dictionary<string, WorkshopAddon> BaselineRefs { get; }
        public Dictionary<string, HashSet<string>> BaselineAssetReferences { get; }
        public DateTime ScanStartedAtUtc { get; }
        public HashSet<string> DeletedWorkshopIds { get; }
        public HashSet<string> MissingSubscribedWorkshopIds { get; }
        public List<string> RemovedLocalAddonIds { get; }
        public bool EnsureSubscribeAssetNormalized { get; }
        public bool CacheTagsUpdated { get; }
    }
}
