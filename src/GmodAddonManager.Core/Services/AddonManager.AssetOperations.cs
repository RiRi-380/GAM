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
        /// <summary>
        /// In-memory staged asset deletion. Callers are responsible for persisting
        /// via SaveConfigurationAsync / SaveConfigurationImmediatelyAsync.
        /// </summary>
        public void DeleteAsset(string assetId)
        {
            if (GmodDisabledAddonReconciliationService.IsProtectedSystemAsset(assetId))
            {
                return;
            }

            assetStatesGate.Wait();
            try
            {
                var asset = configuration.Assets.FirstOrDefault(a => a.Id == assetId && !a.IsSystem);
                if (asset != null)
                {
                    // Undo記録
                    undoManager.RecordAction(new UndoAction(UndoActionType.AssetDeleted, $"Asset '{asset.Name}' deleted")
                    {
                        AssetId = assetId,
                        AssetName = asset.Name,
                        DeletedAsset = asset,
                        AffectedAddonIds = new List<string>(asset.Addons),
                        PreviousAddonStates = new Dictionary<string, AddonState>(asset.AddonStates)
                    });

                    configuration.Assets.Remove(asset);
                    Interlocked.Increment(ref _configMutationVersion);
                }
            }
            finally
            {
                assetStatesGate.Release();
            }
        }

        public async Task<bool> DeleteAssetAsync(string assetId)
        {
            RequireNoActiveTrial();
            if (GmodDisabledAddonReconciliationService.IsProtectedSystemAsset(assetId))
            {
                return false;
            }

            await assetStatesGate.WaitAsync();
            try
            {
                RequireNoActiveTrial();
                var asset = configuration.Assets.FirstOrDefault(a => a.Id == assetId && !a.IsSystem);
                if (asset == null)
                {
                    return false;
                }

                var assetIndex = configuration.Assets.IndexOf(asset);
                var undoAction = new UndoAction(UndoActionType.AssetDeleted, $"Asset '{asset.Name}' deleted")
                {
                    AssetId = asset.Id,
                    AssetName = asset.Name,
                    DeletedAsset = asset,
                    AffectedAddonIds = new List<string>(asset.Addons),
                    PreviousAddonStates = new Dictionary<string, AddonState>(asset.AddonStates)
                };

                using var tx = BeginConfigurationTransaction();
                configuration.Assets.RemoveAt(assetIndex);
                try
                {
                    await SaveConfigurationFromTransactionAsync(tx);
                }
                catch
                {
                    RollbackConfigurationTransaction(
                        tx,
                        nameof(DeleteAssetAsync),
                        () =>
                        {
                            if (configuration.Assets.All(current => current.Id != asset.Id))
                            {
                                configuration.Assets.Insert(
                                    Math.Min(assetIndex, configuration.Assets.Count),
                                    asset);
                            }
                        });
                    throw;
                }

                undoManager.RecordAction(undoAction);
            }
            finally
            {
                assetStatesGate.Release();
            }

            try
            {
                await UpdateAddonStatesAsync();
            }
            catch (Exception ex)
            {
                QueueRuntimeApplyOrRemember("DeleteAssetAsync");
                SafeHandlePostCommitError(
                    ex,
                    "Asset deletion was saved; runtime reconciliation was queued",
                    ErrorSeverity.Warning);
            }
            return true;
        }

        public Task SetAllOffAsync() => TrySetAllOffAsync(expected: null);

        public async Task<AssetVersion> CreateAssetVersionAsync(string assetId, string? note = null)
        {
            ThrowIfProtectedSystemAsset(assetId);
            await assetStatesGate.WaitAsync();
            try
            {
                var asset = configuration.Assets.FirstOrDefault(a => a.Id == assetId && !a.IsSystem);
                if (asset == null)
                {
                    throw new InvalidOperationException($"Custom asset not found: {assetId}");
                }

                ThrowIfSmartAssetMembershipOwned(asset);

                var previousCurrentVersion = asset.CurrentVersion;
                var previousHighestVersion = asset.HighestIssuedVersion;
                using var tx = BeginConfigurationTransaction();
                var snapshot = assetVersionService.CreateSnapshot(asset, note);
                try
                {
                    await SaveConfigurationFromTransactionAsync(tx);
                }
                catch
                {
                    RollbackConfigurationTransaction(
                        tx,
                        nameof(CreateAssetVersionAsync),
                        () =>
                        {
                            asset.VersionHistory.Remove(snapshot);
                            asset.CurrentVersion = previousCurrentVersion;
                            if (asset.HighestIssuedVersion == snapshot.Version)
                            {
                                asset.HighestIssuedVersion = previousHighestVersion;
                            }
                        });
                    throw;
                }
                return snapshot;
            }
            finally
            {
                assetStatesGate.Release();
            }
        }

        public async Task<bool> RestoreAssetVersionAsync(string assetId, int version)
        {
            RequireNoActiveTrial();
            if (GmodDisabledAddonReconciliationService.IsProtectedSystemAsset(assetId))
            {
                return false;
            }

            await assetStatesGate.WaitAsync();
            try
            {
                RequireNoActiveTrial();
                var asset = configuration.Assets.FirstOrDefault(a => a.Id == assetId && !a.IsSystem);
                if (asset == null)
                {
                    return false;
                }

                ThrowIfSmartAssetMembershipOwned(asset);

                var previousMembership = asset.Addons.ToList();
                var previousCurrentVersion = asset.CurrentVersion;
                using var tx = BeginConfigurationTransaction();
                if (!assetVersionService.RestoreSnapshot(asset, version))
                {
                    return false;
                }

                var undoAction = new UndoAction(
                    UndoActionType.AssetVersionRestored,
                    $"Restored version {version} of asset '{asset.Name}'")
                {
                    AssetId = asset.Id,
                    AssetName = asset.Name,
                    PreviousMembership = previousMembership,
                    PreviousCurrentVersion = previousCurrentVersion
                };

                try
                {
                    await SaveConfigurationFromTransactionAsync(tx);
                }
                catch
                {
                    RollbackConfigurationTransaction(
                        tx,
                        nameof(RestoreAssetVersionAsync),
                        () =>
                        {
                            asset.Addons = previousMembership;
                            asset.CurrentVersion = previousCurrentVersion;
                        });
                    throw;
                }

                undoManager.RecordAction(undoAction);
            }
            finally
            {
                assetStatesGate.Release();
            }

            try
            {
                await UpdateAddonStatesAsync();
            }
            catch (Exception ex)
            {
                QueueRuntimeApplyOrRemember("RestoreAssetVersionAsync");
                SafeHandlePostCommitError(
                    ex,
                    "Version restore was saved; runtime reconciliation was queued",
                    ErrorSeverity.Warning);
            }
            return true;
        }

        public async Task<bool> DeleteAssetVersionAsync(string assetId, int version)
        {
            if (GmodDisabledAddonReconciliationService.IsProtectedSystemAsset(assetId))
            {
                return false;
            }

            await assetStatesGate.WaitAsync();
            try
            {
                var asset = configuration.Assets.FirstOrDefault(a => a.Id == assetId && !a.IsSystem);
                var snapshot = asset?.VersionHistory
                    .FirstOrDefault(item => item.Version == version);
                if (asset == null || snapshot == null)
                {
                    return false;
                }

                ThrowIfSmartAssetMembershipOwned(asset);

                var snapshotIndex = asset.VersionHistory.IndexOf(snapshot);
                var previousCurrentVersion = asset.CurrentVersion;
                using var tx = BeginConfigurationTransaction();
                if (!assetVersionService.DeleteSnapshot(asset, version))
                {
                    return false;
                }

                try
                {
                    await SaveConfigurationFromTransactionAsync(tx);
                }
                catch
                {
                    RollbackConfigurationTransaction(
                        tx,
                        nameof(DeleteAssetVersionAsync),
                        () =>
                        {
                            asset.VersionHistory.Insert(
                                Math.Min(snapshotIndex, asset.VersionHistory.Count),
                                snapshot);
                            asset.CurrentVersion = previousCurrentVersion;
                        });
                    throw;
                }
                return true;
            }
            finally
            {
                assetStatesGate.Release();
            }
        }

        public async Task<int> ClearAssetVersionHistoryAsync(string assetId)
        {
            if (GmodDisabledAddonReconciliationService.IsProtectedSystemAsset(assetId))
            {
                return 0;
            }

            await assetStatesGate.WaitAsync();
            try
            {
                var asset = configuration.Assets.FirstOrDefault(a => a.Id == assetId && !a.IsSystem);
                if (asset == null)
                {
                    return 0;
                }

                ThrowIfSmartAssetMembershipOwned(asset);

                var previousHistory = asset.VersionHistory.ToList();
                var previousCurrentVersion = asset.CurrentVersion;
                using var tx = BeginConfigurationTransaction();
                var removed = assetVersionService.ClearHistory(asset);
                if (removed > 0)
                {
                    try
                    {
                        await SaveConfigurationFromTransactionAsync(tx);
                    }
                    catch
                    {
                        RollbackConfigurationTransaction(
                            tx,
                            nameof(ClearAssetVersionHistoryAsync),
                            () =>
                            {
                                asset.VersionHistory = previousHistory;
                                asset.CurrentVersion = previousCurrentVersion;
                            });
                        throw;
                    }
                }
                return removed;
            }
            finally
            {
                assetStatesGate.Release();
            }
        }

        public bool AssetVersionHasMembershipChanges(string assetId, int version)
        {
            var asset = configuration.Assets.FirstOrDefault(a => a.Id == assetId && !a.IsSystem);
            var snapshot = asset?.VersionHistory.FirstOrDefault(item => item.Version == version);
            return asset != null &&
                   !asset.IsSmart &&
                   snapshot != null &&
                   assetVersionService.HasMembershipChanges(asset, snapshot);
        }

        public void AddAddonToAsset(string assetId, string addonId, AddonState state = AddonState.Enabled)
        {
            RequireNoActiveTrial();
            if (GmodDisabledAddonReconciliationService.IsProtectedSystemAsset(assetId))
            {
                return;
            }

            string? addedAddonId = null;
            string? operationId = null;
            string? beforeHash = null;
            Stopwatch? stopwatch = null;

            assetStatesGate.Wait();
            try
            {
                RequireNoActiveTrial();
                var asset = configuration.Assets.FirstOrDefault(a => a.Id == assetId);
                if (asset != null)
                {
                    ThrowIfSmartAssetMembershipOwned(asset);
                }
                var normalizedAddonId = addonId?.Trim();
                if (asset != null &&
                    !asset.ContainsAllAddons() &&
                    !string.IsNullOrWhiteSpace(normalizedAddonId) &&
                    !asset.Addons.Contains(normalizedAddonId))
                {
                    addedAddonId = normalizedAddonId;
                    operationId = eventLogger.NewOperationId();
                    var beforeSnapshot = CaptureState();
                    beforeHash = ComputeStateHash(beforeSnapshot);
                    stopwatch = Stopwatch.StartNew();

                    // Undo記録
                    var addonInfo = configuration.AddonMetadata.ContainsKey(addedAddonId)
                        ? configuration.AddonMetadata[addedAddonId]
                        : null;
                    var addonName = addonInfo?.Title ?? addedAddonId;

                    using var tx = BeginConfigurationTransaction();
                    var undoAction = new UndoAction(
                        UndoActionType.AddonAddedToAsset,
                        $"Added '{addonName}' to asset '{asset.Name}'")
                    {
                        AssetId = assetId,
                        AssetName = asset.Name,
                        AddonId = addedAddonId,
                        AddonName = addonName,
                        AffectedAddonIds = new List<string> { addedAddonId },
                        AddonState = state
                    };

                    try
                    {
                        // Initialize WorkshopIconResolver
                        if (assetId == "junction-system-asset")
                        {
                            // Initialize WorkshopIconResolver
                            var sourceAssets = new List<string>();
                            foreach (var sourceAsset in configuration.Assets)
                            {
                                if (sourceAsset.Id != "junction-system-asset" &&
                                    (sourceAsset.Addons.Contains(addedAddonId) || sourceAsset.ContainsAllAddons()))
                                {
                                    sourceAssets.Add(sourceAsset.Id);
                                }
                            }

                            if (sourceAssets.Count > 0)
                            {
                                configuration.JunctionHistory[addedAddonId] = sourceAssets;
                            }

                            // Initialize WorkshopIconResolver
                            foreach (var otherAsset in configuration.Assets)
                            {
                                if (otherAsset.Id != "junction-system-asset")
                                {
                                    if (otherAsset.ContainsAllAddons())
                                    {
                                        // Initialize WorkshopIconResolver
                                        otherAsset.AddonStates[addedAddonId] = AddonState.Excluded;
                                    }
                                    else
                                    {
                                        otherAsset.RemoveAddon(addedAddonId);
                                    }
                                }
                            }
                        }

                        asset.AddAddon(addedAddonId, state);
                        SaveConfigurationFromTransactionSynchronously(tx);
                    }
                    catch
                    {
                        RollbackConfigurationTransaction(tx, nameof(AddAddonToAsset));
                        throw;
                    }

                    undoManager.RecordAction(undoAction);
                }
            }
            finally
            {
                assetStatesGate.Release();
            }

            if (addedAddonId == null)
            {
                return;
            }

            try
            {
                UpdateAddonStates();

                stopwatch!.Stop();
                var afterSnapshot = CaptureState();
                var afterHash = ComputeStateHash(afterSnapshot);

                LogExperimentEvent(
                    "AssetAddAddon",
                    eventScope: "user",
                    targetId: addedAddonId,
                    result: "success",
                    durationMs: stopwatch.ElapsedMilliseconds,
                    beforeHash: beforeHash,
                    afterHash: afterHash,
                    operationId: operationId,
                    assetId: assetId);
            }
            catch (Exception ex)
            {
                stopwatch!.Stop();
                var afterSnapshot = CaptureState();
                var afterHash = ComputeStateHash(afterSnapshot);
                var errorCode = FindStrictLinkModeException(ex) != null
                    ? "strict_link_copy_blocked"
                    : "asset_add_failed";

                LogExperimentEvent(
                    "AssetAddAddon",
                    eventScope: "user",
                    targetId: addedAddonId,
                    result: "fail",
                    durationMs: stopwatch.ElapsedMilliseconds,
                    beforeHash: beforeHash,
                    afterHash: afterHash,
                    errorCode: errorCode,
                    operationId: operationId,
                    assetId: assetId);

                throw;
            }
        }

        // Initialize WorkshopIconResolver
        public void AddAddonsToAssetBatch(string assetId, List<string> addonIds, AddonState state = AddonState.Enabled, IProgress<(int current, int total)>? progress = null)
        {
            Task.Run(() => AddAddonsToAssetBatchAsync(assetId, addonIds, state, progress))
                .GetAwaiter().GetResult();
        }

        public async Task<IReadOnlyList<string>> AddAddonsToAssetBatchAsync(
            string assetId,
            List<string> addonIds,
            AddonState state = AddonState.Enabled,
            IProgress<(int current, int total)>? progress = null)
        {
            RequireNoActiveTrial();
            if (GmodDisabledAddonReconciliationService.IsProtectedSystemAsset(assetId))
            {
                return Array.Empty<string>();
            }

            List<string> addedAddonIds;
            await assetStatesGate.WaitAsync();
            try
            {
                RequireNoActiveTrial();
                var asset = configuration.Assets.FirstOrDefault(a => a.Id == assetId);
                if (asset != null)
                {
                    ThrowIfSmartAssetMembershipOwned(asset);
                }
                if (asset == null ||
                    asset.ContainsAllAddons() ||
                    addonIds == null ||
                    addonIds.Count == 0)
                {
                    return Array.Empty<string>();
                }

                var existingIds = new HashSet<string>(asset.Addons, StringComparer.Ordinal);
                addedAddonIds = addonIds
                    .Where(id => !string.IsNullOrWhiteSpace(id))
                    .Select(id => id.Trim())
                    .Where(existingIds.Add)
                    .ToList();
                if (addedAddonIds.Count == 0)
                {
                    return Array.Empty<string>();
                }

                // Record only IDs whose membership actually changes. Otherwise Undo
                // could remove a member that existed before this operation.
                var undoAction = new UndoAction(
                    UndoActionType.AddonAddedToAsset,
                    $"Added {addedAddonIds.Count} addons to asset '{asset.Name}'")
                {
                    AssetId = assetId,
                    AssetName = asset.Name,
                    AffectedAddonIds = new List<string>(addedAddonIds),
                    AddonState = state
                };

                var originalAddons = asset.Addons.ToList();
                var originalAddonStates = new Dictionary<string, AddonState>(asset.AddonStates);
                using var tx = BeginConfigurationTransaction();
                try
                {
                    foreach (var id in addedAddonIds)
                    {
                        asset.AddAddon(id, state);
                    }

                    await Task.Run(() => SaveConfigurationFromTransactionAsync(tx));
                }
                catch
                {
                    RollbackConfigurationTransaction(
                        tx,
                        nameof(AddAddonsToAssetBatchAsync),
                        () =>
                        {
                            asset.Addons = originalAddons;
                            asset.AddonStates = originalAddonStates;
                        });
                    throw;
                }

                undoManager.RecordAction(undoAction);
            }
            finally
            {
                assetStatesGate.Release();
            }

            if (progress != null)
            {
                var total = addedAddonIds.Count;
                ReportProgressBestEffort(progress, (0, total), nameof(AddAddonsToAssetBatchAsync));
                for (var current = 1; current <= total; current++)
                {
                    ReportProgressBestEffort(progress, (current, total), nameof(AddAddonsToAssetBatchAsync));
                }
            }

            try
            {
                await Task.Run(EnsureAddonStatesUpdatedAsync);
            }
            catch (Exception ex)
            {
                QueueRuntimeApplyOrRemember("AddAddonsToAsset");
                SafeHandlePostCommitError(
                    ex,
                    "Asset membership was saved; runtime reconciliation was queued",
                    ErrorSeverity.Warning);
            }

            return addedAddonIds;
        }

        /// <summary>
        /// Completes an Asset-created workflow without recording a second Undo unit.
        /// Undoing the existing AssetCreated action removes the new Asset together
        /// with every member added by this batch.
        /// </summary>
        public void AddAddonsToNewAssetBatch(
            string assetId,
            List<string> addonIds,
            AddonState state = AddonState.Enabled,
            IProgress<(int current, int total)>? progress = null)
        {
            RequireNoActiveTrial();
            var latestAction = undoManager.PeekLastAction();
            var canFoldIntoCreation =
                latestAction?.Type == UndoActionType.AssetCreated &&
                string.Equals(
                    latestAction.AssetId,
                    assetId,
                    StringComparison.Ordinal);
            if (!canFoldIntoCreation)
            {
                AddAddonsToAssetBatch(assetId, addonIds, state, progress);
                return;
            }

            using (undoManager.SuppressRecording())
            {
                AddAddonsToAssetBatch(assetId, addonIds, state, progress);
            }
        }

        public void RemoveAddonFromAsset(string assetId, string addonId)
        {
            RemoveAddonsFromAssetBatch(assetId, new List<string> { addonId });
        }

        // Batch removal to avoid per-addon full state updates
        public void RemoveAddonsFromAssetBatch(string assetId, List<string> addonIds, IProgress<(int current, int total)>? progress = null)
        {
            RequireNoActiveTrial();
            if (GmodDisabledAddonReconciliationService.IsProtectedSystemAsset(assetId))
            {
                return;
            }

            string? operationId = null;
            string? beforeHash = null;
            Stopwatch? stopwatch = null;
            string? singleAddonId = null;
            var removedCount = 0;

            var progressTotal = 0;

            assetStatesGate.Wait();
            try
            {
                RequireNoActiveTrial();
                var asset = configuration.Assets.FirstOrDefault(a => a.Id == assetId);
                if (asset != null)
                {
                    ThrowIfSmartAssetMembershipOwned(asset);
                }
                if (asset == null || asset.ContainsAllAddons() || addonIds == null || addonIds.Count == 0)
                {
                    return;
                }

                var normalizedAddonIds = addonIds
                    .Where(id => !string.IsNullOrWhiteSpace(id))
                    .Select(id => id.Trim())
                    .Distinct(StringComparer.Ordinal)
                    .ToList();

                if (normalizedAddonIds.Count == 0)
                {
                    return;
                }

                operationId = eventLogger.NewOperationId();
                var beforeSnapshot = CaptureState();
                beforeHash = ComputeStateHash(beforeSnapshot);
                stopwatch = Stopwatch.StartNew();

                var previousStates = new Dictionary<string, AddonState>(StringComparer.Ordinal);
                var removedAddonIds = new List<string>();
                var removedAddonIdSet = new HashSet<string>(StringComparer.Ordinal);

                foreach (var addonId in normalizedAddonIds)
                {
                    if (!asset.Addons.Contains(addonId) && !asset.AddonStates.ContainsKey(addonId))
                    {
                        continue;
                    }

                    var currentState = asset.GetAddonState(addonId);
                    previousStates[addonId] = currentState;
                    removedAddonIds.Add(addonId);
                    removedAddonIdSet.Add(addonId);
                }

                if (removedAddonIds.Count == 0)
                {
                    return;
                }

                removedCount = removedAddonIds.Count;
                progressTotal = normalizedAddonIds.Count;
                string description;
                string? addonName = null;
                AddonState? singleAddonState = null;

                if (removedAddonIds.Count == 1)
                {
                    singleAddonId = removedAddonIds[0];
                    var addonInfo = configuration.AddonMetadata.ContainsKey(singleAddonId)
                        ? configuration.AddonMetadata[singleAddonId]
                        : null;
                    addonName = addonInfo?.Title ?? singleAddonId;
                    singleAddonState = previousStates.TryGetValue(singleAddonId, out var state) ? state : null;
                    description = $"Removed '{addonName}' from asset '{asset.Name}'";
                }
                else
                {
                    description = $"Removed {removedAddonIds.Count} addons from asset '{asset.Name}'";
                }

                var originalAddons = asset.Addons.ToList();
                var originalAddonStates =
                    new Dictionary<string, AddonState>(asset.AddonStates);
                var undoAction = new UndoAction(
                    UndoActionType.AddonRemovedFromAsset,
                    description)
                {
                    AssetId = assetId,
                    AssetName = asset.Name,
                    AddonId = singleAddonId,
                    AddonName = addonName,
                    AddonState = singleAddonState,
                    AffectedAddonIds = removedAddonIds,
                    PreviousAddonStates = previousStates
                };

                using var tx = BeginConfigurationTransaction();
                try
                {
                    foreach (var addonId in normalizedAddonIds)
                    {
                        if (removedAddonIdSet.Contains(addonId))
                        {
                            asset.RemoveAddon(addonId);
                        }
                    }

                    SaveConfigurationFromTransactionSynchronously(tx);
                    undoManager.RecordAction(undoAction);
                }
                catch (Exception ex)
                {
                    RollbackConfigurationTransaction(
                        tx,
                        nameof(RemoveAddonsFromAssetBatch),
                        () =>
                        {
                            asset.Addons = originalAddons;
                            asset.AddonStates = originalAddonStates;
                        });
                    stopwatch.Stop();
                    var afterSnapshot = CaptureState();
                    var afterHash = ComputeStateHash(afterSnapshot);
                    var errorCode = FindStrictLinkModeException(ex) != null
                        ? "strict_link_copy_blocked"
                        : "asset_remove_failed";

                    LogExperimentEvent(
                        "AssetRemoveAddon",
                        eventScope: "user",
                        targetId: singleAddonId ?? "batch",
                        result: "fail",
                        durationMs: stopwatch.ElapsedMilliseconds,
                        beforeHash: beforeHash,
                        afterHash: afterHash,
                        errorCode: errorCode,
                        operationId: operationId,
                        assetId: assetId,
                        note: removedCount > 1 ? $"batch_count={removedCount}" : null);

                    throw;
                }
            }
            finally
            {
                assetStatesGate.Release();
            }

            if (progress != null && progressTotal > 0)
            {
                ReportProgressBestEffort(progress, (0, progressTotal), nameof(RemoveAddonsFromAssetBatch));
                for (var current = 1; current <= progressTotal; current++)
                {
                    ReportProgressBestEffort(progress, (current, progressTotal), nameof(RemoveAddonsFromAssetBatch));
                }
            }

            try
            {
                UpdateAddonStates();
            }
            catch (Exception ex)
            {
                QueueRuntimeApplyOrRemember("RemoveAddonsFromAssetBatch");
                SafeHandlePostCommitError(
                    ex,
                    "Asset membership was saved; runtime reconciliation was queued",
                    ErrorSeverity.Warning);
            }

            stopwatch!.Stop();
            var finalSnapshot = CaptureState();
            var finalHash = ComputeStateHash(finalSnapshot);

            LogExperimentEvent(
                "AssetRemoveAddon",
                eventScope: "user",
                targetId: singleAddonId ?? "batch",
                result: "success",
                durationMs: stopwatch.ElapsedMilliseconds,
                beforeHash: beforeHash,
                afterHash: finalHash,
                operationId: operationId,
                assetId: assetId,
                note: removedCount > 1 ? $"batch_count={removedCount}" : null);
        }

        public async Task EnableAssetAsync(string assetId, IProgress<(int current, int total)>? progress = null)
        {
            RequireNoActiveTrial();
            if (GmodDisabledAddonReconciliationService.IsProtectedSystemAsset(assetId))
            {
                return;
            }

            await assetStatesGate.WaitAsync();
            try
            {
                RequireNoActiveTrial();
                var asset = configuration.Assets.FirstOrDefault(a => a.Id == assetId);
                if (asset == null) return;

                var addonIds = asset.ContainsAllAddons()
                    ? configuration.AddonMetadata.Keys.Where(id => id != "*").ToList()
                    : asset.Addons.Where(id => id != "*").ToList();

                var previousEnabled = asset.Enabled;
                var previousRawAddonStates = new Dictionary<string, AddonState>(asset.AddonStates, StringComparer.Ordinal);
                var previousAddonStates = new Dictionary<string, AddonState>();
                foreach (var addonId in addonIds)
                {
                    previousAddonStates[addonId] = asset.GetAddonState(addonId);
                }
                var undoAction = new UndoAction(UndoActionType.AssetEnabled, $"Enabled asset '{asset.Name}'")
                {
                    AssetId = assetId,
                    AssetName = asset.Name,
                    PreviousEnabledState = asset.Enabled,
                    PreviousDefaultAddonState = asset.DefaultAddonState,
                    PreviousAddonStates = previousAddonStates,
                    AffectedAddonIds = addonIds,
                    IsAssetToggle = true,
                    NewAddonState = AddonState.Enabled
                };

                using var tx = BeginConfigurationTransaction();
                try
                {
                    asset.Enabled = true;
                    foreach (var addonId in addonIds)
                    {
                        if (asset.GetAddonState(addonId) != AddonState.Excluded)
                        {
                            asset.SetAddonState(addonId, AddonState.Enabled);
                        }
                    }

                    await SaveConfigurationFromTransactionAsync(tx);
                }
                catch
                {
                    RollbackConfigurationTransaction(
                        tx,
                        nameof(EnableAssetAsync),
                        () =>
                        {
                            asset.Enabled = previousEnabled;
                            asset.AddonStates = previousRawAddonStates;
                        });
                    throw;
                }

                undoManager.RecordAction(undoAction);
            }
            finally
            {
                assetStatesGate.Release();
            }

            using var suppressRecording = undoManager.SuppressRecording();
            await UpdateAddonStatesAsync(progress);
        }

        public async Task DisableAssetAsync(string assetId, IProgress<(int current, int total)>? progress = null)
        {
            RequireNoActiveTrial();
            if (GmodDisabledAddonReconciliationService.IsProtectedSystemAsset(assetId))
            {
                return;
            }

            await assetStatesGate.WaitAsync();
            try
            {
                RequireNoActiveTrial();
                var asset = configuration.Assets.FirstOrDefault(a => a.Id == assetId);
                if (asset == null) return;

                var addonIds = asset.ContainsAllAddons()
                    ? configuration.AddonMetadata.Keys.Where(id => id != "*").ToList()
                    : asset.Addons.Where(id => id != "*").ToList();

                var previousEnabled = asset.Enabled;
                var previousRawAddonStates = new Dictionary<string, AddonState>(asset.AddonStates, StringComparer.Ordinal);
                var previousAddonStates = new Dictionary<string, AddonState>();
                foreach (var addonId in addonIds)
                {
                    previousAddonStates[addonId] = asset.GetAddonState(addonId);
                }
                var undoAction = new UndoAction(UndoActionType.AssetDisabled, $"Disabled asset '{asset.Name}'")
                {
                    AssetId = assetId,
                    AssetName = asset.Name,
                    PreviousEnabledState = asset.Enabled,
                    PreviousDefaultAddonState = asset.DefaultAddonState,
                    PreviousAddonStates = previousAddonStates,
                    AffectedAddonIds = addonIds,
                    IsAssetToggle = true,
                    NewAddonState = AddonState.Disabled
                };

                using var tx = BeginConfigurationTransaction();
                try
                {
                    asset.Enabled = true;
                    foreach (var addonId in addonIds)
                    {
                        if (asset.GetAddonState(addonId) != AddonState.Excluded)
                        {
                            asset.SetAddonState(addonId, AddonState.Disabled);
                        }
                    }

                    await SaveConfigurationFromTransactionAsync(tx);
                }
                catch
                {
                    RollbackConfigurationTransaction(
                        tx,
                        nameof(DisableAssetAsync),
                        () =>
                        {
                            asset.Enabled = previousEnabled;
                            asset.AddonStates = previousRawAddonStates;
                        });
                    throw;
                }

                undoManager.RecordAction(undoAction);
            }
            finally
            {
                assetStatesGate.Release();
            }

            using var suppressRecording = undoManager.SuppressRecording();
            await UpdateAddonStatesAsync(progress);
        }

        public async Task SetAssetEnabledAsync(
            string assetId,
            bool enabled,
            IProgress<(int current, int total)>? progress = null,
            bool updateAddonStates = true)
        {
            RequireNoActiveTrial();
            if (GmodDisabledAddonReconciliationService.IsProtectedSystemAsset(assetId))
            {
                return;
            }

            await assetStatesGate.WaitAsync();
            try
            {
                RequireNoActiveTrial();
                var asset = configuration.Assets.FirstOrDefault(a => a.Id == assetId);
                if (asset == null || asset.Enabled == enabled)
                {
                    return;
                }

                var previousEnabled = asset.Enabled;
                var undoAction = new UndoAction(
                    enabled ? UndoActionType.AssetEnabled : UndoActionType.AssetDisabled,
                    $"{(enabled ? "Activated" : "Deactivated")} asset '{asset.Name}'")
                {
                    AssetId = assetId,
                    AssetName = asset.Name,
                    PreviousEnabledState = previousEnabled,
                    PreviousDefaultAddonState = asset.DefaultAddonState,
                    IsAssetToggle = true,
                    NewAddonState = asset.DefaultAddonState
                };

                if (updateAddonStates)
                {
                    using var tx = BeginConfigurationTransaction();
                    asset.Enabled = enabled;
                    try
                    {
                        await SaveConfigurationFromTransactionAsync(tx);
                    }
                    catch
                    {
                        RollbackConfigurationTransaction(
                            tx,
                            nameof(SetAssetEnabledAsync),
                            () => asset.Enabled = previousEnabled);
                        throw;
                    }
                }
                else
                {
                    asset.Enabled = enabled;
                    Interlocked.Increment(ref _configMutationVersion);
                }

                undoManager.RecordAction(undoAction);
            }
            finally
            {
                assetStatesGate.Release();
            }

            if (!updateAddonStates)
            {
                return;
            }

            using var suppressRecording = undoManager.SuppressRecording();
            await UpdateAddonStatesAsync(progress);
        }

        public async Task ApplyAssetDefaultStateAsync(string assetId, AddonState newDefaultState, IProgress<(int current, int total)>? progress = null)
        {
            RequireNoActiveTrial();
            if (!Enum.IsDefined(typeof(AddonState), newDefaultState))
            {
                throw new ArgumentOutOfRangeException(
                    nameof(newDefaultState),
                    newDefaultState,
                    "Unknown Asset state.");
            }

            await assetStatesGate.WaitAsync();
            try
            {
                RequireNoActiveTrial();
                var asset = configuration.Assets.FirstOrDefault(a => a.Id == assetId);
                if (asset == null) return;
                if (asset.GetWholeState() == newDefaultState)
                {
                    return;
                }

                var addonIds = asset.ContainsAllAddons()
                    ? configuration.AddonMetadata.Keys.Where(id => id != "*").ToList()
                    : asset.Addons.Where(id => id != "*").ToList();

                var previousAddonStates = new Dictionary<string, AddonState>();
                foreach (var addonId in addonIds)
                {
                    previousAddonStates[addonId] = asset.GetAddonState(addonId);
                }

                var actionType = newDefaultState switch
                {
                    AddonState.Enabled => UndoActionType.AssetEnabled,
                    AddonState.Disabled => UndoActionType.AssetDisabled,
                    AddonState.Excluded => UndoActionType.AssetExcluded,
                    _ => UndoActionType.AssetEnabled
                };

                var description = newDefaultState switch
                {
                    AddonState.Enabled => $"Enabled asset '{asset.Name}'",
                    AddonState.Disabled => $"Disabled asset '{asset.Name}'",
                    AddonState.Excluded => $"Excluded asset '{asset.Name}'",
                    _ => $"Updated asset '{asset.Name}' state"
                };

                var previousState = asset.State;
                var previousRawAddonStates = new Dictionary<string, AddonState>(
                    asset.AddonStates,
                    StringComparer.Ordinal);
                var undoAction = new UndoAction(actionType, description)
                {
                    AssetId = assetId,
                    AssetName = asset.Name,
                    PreviousEnabledState = asset.Enabled,
                    PreviousDefaultAddonState = asset.DefaultAddonState,
                    PreviousAddonStates = previousAddonStates,
                    AffectedAddonIds = addonIds,
                    IsAssetToggle = false,
                    NewAddonState = newDefaultState
                };

                using var tx = BeginConfigurationTransaction();
                asset.SetWholeState(newDefaultState);

                try
                {
                    await SaveConfigurationFromTransactionAsync(tx);
                }
                catch
                {
                    RollbackConfigurationTransaction(
                        tx,
                        nameof(ApplyAssetDefaultStateAsync),
                        () =>
                        {
                            asset.State = previousState;
                            asset.AddonStates.Clear();
                            foreach (var pair in previousRawAddonStates)
                            {
                                asset.AddonStates[pair.Key] = pair.Value;
                            }
                        });
                    throw;
                }

                undoManager.RecordAction(undoAction);
            }
            finally
            {
                assetStatesGate.Release();
            }

            try
            {
                await UpdateAddonStatesAsync(progress);
            }
            catch (Exception ex)
            {
                QueueRuntimeApplyOrRemember("ApplyAssetDefaultStateAsync");
                SafeHandlePostCommitError(
                    ex,
                    "Asset state was saved; runtime reconciliation was queued",
                    ErrorSeverity.Warning);
            }
        }

        public async Task<AssetApplyResult> ApplyAssetExclusiveAsync(string assetId, IProgress<(int current, int total)>? progress = null)
        {
            RequireNoActiveTrial();
            var result = new AssetApplyResult { AssetId = assetId };
            var operationId = eventLogger.NewOperationId();
            string beforeHash;
            string? beforeHashScope;
            List<string> fromAssetIds;
            List<string> fromAssetLabels;
            List<string> fromAssetDisplayNames;
            string? toAssetLabel;
            string? toAssetDisplayName;

            await assetStatesGate.WaitAsync();
            try
            {
                RequireNoActiveTrial();
                var beforeSnapshot = CaptureState();
                beforeHash = ComputeStateHash(beforeSnapshot);
                beforeHashScope = beforeSnapshot.Source;
                result.BeforeHash = beforeHash;

                var asset = configuration.Assets.FirstOrDefault(a =>
                    a.Id == assetId &&
                    !GmodDisabledAddonReconciliationService.IsProtectedSystemAsset(a.Id));
                var fromAssets = configuration.Assets
                    .Where(a => !a.IsSystem && a.Enabled)
                    .ToList();
                fromAssetIds = fromAssets.Select(a => a.Id).ToList();
                fromAssetLabels = fromAssets.Select(a => GetAssetLabelCode(a.Name)).ToList();
                fromAssetDisplayNames = fromAssets.Select(a => a.Name).ToList();
                toAssetLabel = asset != null ? GetAssetLabelCode(asset.Name) : null;
                toAssetDisplayName = asset?.Name;

                LogExperimentEvent(
                    "AssetApplyExclusiveStart",
                    eventScope: "user",
                    targetId: assetId,
                    result: "start",
                    beforeHash: beforeHash,
                    operationId: operationId,
                    assetId: assetId,
                    assetLabel: toAssetLabel,
                    assetDisplayName: toAssetDisplayName,
                    fromAssetIds: fromAssetIds,
                    fromAssetLabels: fromAssetLabels,
                    fromAssetDisplayNames: fromAssetDisplayNames,
                    toAssetId: assetId,
                    toAssetLabel: toAssetLabel,
                    toAssetDisplayName: toAssetDisplayName,
                    stateHashScope: beforeHashScope);
                if (asset == null)
                {
                    result.Success = false;
                    result.ErrorCode = "asset_not_found";
                    result.AfterHash = beforeHash;
                    result.ExpectedHash = beforeHash;
                    LogExperimentEvent(
                        "AssetApplyExclusiveEnd",
                        eventScope: "system",
                        targetId: assetId,
                        result: "fail",
                        durationMs: 0,
                        beforeHash: result.BeforeHash,
                        afterHash: result.AfterHash,
                        expectedHash: result.ExpectedHash,
                        errorCode: result.ErrorCode,
                        operationId: operationId,
                        assetId: assetId,
                        assetLabel: toAssetLabel,
                        assetDisplayName: toAssetDisplayName,
                        fromAssetIds: fromAssetIds,
                        fromAssetLabels: fromAssetLabels,
                        fromAssetDisplayNames: fromAssetDisplayNames,
                        toAssetId: assetId,
                        toAssetLabel: toAssetLabel,
                        toAssetDisplayName: toAssetDisplayName,
                        stateHashScope: beforeHashScope);
                    return result;
                }

                var previousEnabledStates = configuration.Assets.ToDictionary(
                    item => item.Id,
                    item => item.Enabled,
                    StringComparer.Ordinal);
                using var tx = BeginConfigurationTransaction();
                foreach (var item in configuration.Assets)
                {
                    item.Enabled = item.Id == assetId;
                }

                asset.Enabled = true;
                try
                {
                    await SaveConfigurationFromTransactionAsync(tx);
                }
                catch
                {
                    RollbackConfigurationTransaction(
                        tx,
                        nameof(ApplyAssetExclusiveAsync),
                        () =>
                        {
                            foreach (var item in configuration.Assets)
                            {
                                if (previousEnabledStates.TryGetValue(item.Id, out var wasEnabled))
                                {
                                    item.Enabled = wasEnabled;
                                }
                            }
                        });
                    throw;
                }
            }
            finally
            {
                assetStatesGate.Release();
            }

            var stopwatch = Stopwatch.StartNew();
            StateMatchResult? matchResult = null;
            StrictLinkModeException? strictFailure = null;
            string? errorCode = null;
            AddonStateSnapshot? afterSnapshot = null;
            AddonStateSnapshot? expectedSnapshot = null;

            try
            {
                matchResult = await UpdateAddonStatesInternalAsync(logEvents: true, parentOperationId: operationId, progress: progress);

                result.Success = matchResult.Succeeded;
                afterSnapshot = matchResult.Snapshot;
                expectedSnapshot = matchResult.ExpectedSnapshot;
                result.AfterHash = ComputeStateHash(afterSnapshot);
                result.ExpectedHash = ComputeStateHash(expectedSnapshot);
                errorCode = matchResult.Succeeded
                    ? null
                    : matchResult.FailureCode ??
                      (matchResult.RuntimeWriteSucceeded
                          ? "state_mismatch"
                          : "runtime_write_failed");
            }
            catch (StrictLinkModeException ex)
            {
                strictFailure = ex;
                result.Success = false;
                errorCode = "strict_link_copy_blocked";
            }
            catch (Exception ex)
            {
                result.Success = false;
                errorCode = "apply_failed";
                errorHandler.HandleError(ex, $"ApplyAssetExclusive failed for asset {assetId}", ErrorSeverity.Warning);
            }
            finally
            {
                stopwatch.Stop();
                result.DurationMs = stopwatch.ElapsedMilliseconds;

                if (matchResult == null)
                {
                    afterSnapshot = CaptureState();
                    expectedSnapshot = CaptureExpectedStateSnapshot();
                    result.AfterHash = ComputeStateHash(afterSnapshot);
                    result.ExpectedHash = ComputeStateHash(expectedSnapshot);
                }

                LogExperimentEvent(
                    "AssetApplyExclusiveEnd",
                    eventScope: "system",
                    targetId: assetId,
                    result: result.Success ? "success" : "fail",
                    durationMs: result.DurationMs,
                    beforeHash: result.BeforeHash,
                    afterHash: result.AfterHash,
                    expectedHash: result.ExpectedHash,
                    errorCode: errorCode,
                    operationId: operationId,
                    metrics: matchResult?.Metrics,
                    assetId: assetId,
                    assetLabel: toAssetLabel,
                    assetDisplayName: toAssetDisplayName,
                    fromAssetIds: fromAssetIds,
                    fromAssetLabels: fromAssetLabels,
                    fromAssetDisplayNames: fromAssetDisplayNames,
                    toAssetId: assetId,
                    toAssetLabel: toAssetLabel,
                    toAssetDisplayName: toAssetDisplayName,
                    stateHashScope: afterSnapshot?.Source ?? beforeHashScope,
                    expectedHashScope: expectedSnapshot?.Source);
            }

            if (strictFailure != null)
            {
                throw strictFailure;
            }

            return result;
        }

    }
}
