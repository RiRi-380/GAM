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
        // Initialize WorkshopIconResolver
        public UndoManager GetUndoManager() => undoManager;
        
        /// <summary>
        // Initialize WorkshopIconResolver
        public Task<bool> UndoLastActionAsync() => UndoLastActionAsync(expectedAction: null);

        public async Task<bool> UndoLastActionAsync(UndoAction? expectedAction)
        {
            RequireNoActiveTrial();
            Func<Task>? postCommitRuntimeReconcile = null;
            bool result;

            await assetStatesGate.WaitAsync();
            try
            {
                RequireNoActiveTrial();
                // A batch records its Undo only after its first durable save. A dialog
                // can also have confirmed a different action while waiting for that save.
                if (expectedAction != null && !ReferenceEquals(undoManager.PeekLastAction(), expectedAction))
                {
                    return false;
                }
                (result, postCommitRuntimeReconcile) = await UndoLastActionCoreAsync();
            }
            finally
            {
                assetStatesGate.Release();
            }

            if (postCommitRuntimeReconcile != null)
            {
                await postCommitRuntimeReconcile();
            }

            return result;
        }

        private async Task<(bool Succeeded, Func<Task>? PostCommitRuntimeReconcile)> UndoLastActionCoreAsync()
        {
            var action = undoManager.PopLastAction();
            if (action == null) return (false, null);

            var operationId = eventLogger.NewOperationId();
            var beforeSnapshot = CaptureState();
            var beforeHash = ComputeStateHash(beforeSnapshot);
            LogExperimentEvent(
                "UndoStart",
                eventScope: "user",
                targetId: action.Id,
                result: "start",
                beforeHash: beforeHash,
                operationId: operationId);

            var stopwatch = Stopwatch.StartNew();
            bool success = false;
            string? errorCode = null;
            StrictLinkModeException? strictFailure = null;
            var actionHandled = false;
            var configurationPersisted = false;
            var requiresRuntimeReconcile = false;
            IReadOnlyList<Asset>? removedByUndo = null;
            var imagePathsToDeleteAfterPersist = new List<string>();
            var previousLastUpdated = configuration.LastUpdated;
            Action? rollbackMutation = null;
            using var tx = BeginConfigurationTransaction();

            try
            {
                if (action.Type != UndoActionType.AssetGroupImageChanged &&
                    assetGroupService.TryUndo(
                        configuration,
                        action,
                        out var groupUndoMutation))
                {
                    actionHandled = true;
                    requiresRuntimeReconcile =
                        groupUndoMutation!.RequiresRuntimeReconcile;
                    rollbackMutation = groupUndoMutation.Rollback;
                }
                else
                {
                switch (action.Type)
                {
                    case UndoActionType.AssetCreated:
                        // Initialize WorkshopIconResolver
                        if (action.AssetId != null)
                        {
                            var assetIndex = configuration.Assets.FindIndex(a => a.Id == action.AssetId);
                            if (assetIndex >= 0)
                            {
                                var removedAsset = configuration.Assets[assetIndex];
                                var assetImagePath = ResolveAssetImagePath(removedAsset);
                                if (!string.IsNullOrWhiteSpace(assetImagePath))
                                {
                                    imagePathsToDeleteAfterPersist.Add(assetImagePath);
                                }
                                rollbackMutation = () =>
                                {
                                    if (configuration.Assets.All(a => a.Id != removedAsset.Id))
                                    {
                                        configuration.Assets.Insert(
                                            Math.Min(assetIndex, configuration.Assets.Count),
                                            removedAsset);
                                    }
                                };
                                configuration.Assets.RemoveAt(assetIndex);
                                actionHandled = true;
                                removedByUndo = new[] { removedAsset };
                            }
                        }
                        break;
                        
                    case UndoActionType.AssetDeleted:
                        // Initialize WorkshopIconResolver
                        if (action.DeletedAsset != null &&
                            configuration.Assets.All(a => a.Id != action.DeletedAsset.Id))
                        {
                            var restoredAsset = action.DeletedAsset;
                            rollbackMutation = () => configuration.Assets.Remove(restoredAsset);
                            configuration.Assets.Add(restoredAsset);
                            actionHandled = true;
                            requiresRuntimeReconcile = true;
                        }
                        break;
                        
                    case UndoActionType.AssetEnabled:
                    case UndoActionType.AssetDisabled:
                    case UndoActionType.AssetExcluded:
                        // Initialize WorkshopIconResolver
                        if (action.AssetId != null)
                        {
                            var asset = configuration.Assets.FirstOrDefault(a => a.Id == action.AssetId);
                            if (asset != null)
                            {
                                var currentState = asset.GetWholeState();
                                rollbackMutation = () => asset.SetWholeState(currentState);
                                if (action.PreviousDefaultAddonState.HasValue)
                                {
                                    asset.SetWholeState(action.PreviousDefaultAddonState.Value);
                                }
                                else if (action.PreviousEnabledState.HasValue)
                                {
                                    asset.SetWholeState(
                                        action.PreviousEnabledState.Value
                                            ? AddonState.Enabled
                                            : AddonState.Disabled);
                                }
                                
                                actionHandled = true;
                                requiresRuntimeReconcile = true;
                            }
                        }
                        break;
                        
                    case UndoActionType.AddonStateChanged:
                                // どのアセットにも属しておらず、ジャンクションが存在しない = 孤立した無効化アドオン
                        if (action.AssetId != null)
                        {
                            var asset = configuration.Assets.FirstOrDefault(a => a.Id == action.AssetId);
                            if (asset != null)
                            {
                                var currentState = asset.GetWholeState();
                                rollbackMutation = () => asset.SetWholeState(currentState);
                                if (action.AffectedAddonIds != null && action.PreviousAddonStates != null)
                                {
                                    foreach (var addonId in action.AffectedAddonIds)
                                    {
                                        if (action.PreviousAddonStates.TryGetValue(addonId, out var previousState))
                                        {
                                            asset.SetAddonState(addonId, previousState);
                                        }
                                    }
                                }
                                else if (action.AddonId != null && action.PreviousAddonState.HasValue)
                                {
                                    asset.SetAddonState(action.AddonId, action.PreviousAddonState.Value);
                                }

                                actionHandled = true;
                                requiresRuntimeReconcile = true;
                            }
                        }
                        break;
                        
                    case UndoActionType.AddonAddedToAsset:
                        // Initialize WorkshopIconResolver
                        if (action.AssetId != null)
                        {
                            var asset = configuration.Assets.FirstOrDefault(a => a.Id == action.AssetId);
                            if (asset != null)
                            {
                                var currentAddons = asset.Addons.ToList();
                                var currentAddonStates =
                                    new Dictionary<string, AddonState>(asset.AddonStates);
                                rollbackMutation = () =>
                                {
                                    asset.Addons = currentAddons;
                                    asset.AddonStates = currentAddonStates;
                                };
                                var addonIds = action.AffectedAddonIds;
                                if ((addonIds == null || addonIds.Count == 0) && !string.IsNullOrEmpty(action.AddonId))
                                {
                                    addonIds = action.AddonId.Split(',').Select(id => id.Trim()).Where(id => id.Length > 0).ToList();
                                }

                                if (addonIds != null)
                                {
                                    foreach (var addonId in addonIds)
                                    {
                                        asset.RemoveAddon(addonId);
                                    }
                                }

                                actionHandled = true;
                                requiresRuntimeReconcile = true;
                            }
                        }
                        break;
                        
                    case UndoActionType.AddonRemovedFromAsset:
                        // Initialize WorkshopIconResolver
                        if (action.AssetId != null)
                        {
                            var asset = configuration.Assets.FirstOrDefault(a => a.Id == action.AssetId);
                            if (asset != null)
                            {
                                var currentAddons = asset.Addons.ToList();
                                var currentAddonStates =
                                    new Dictionary<string, AddonState>(asset.AddonStates);
                                rollbackMutation = () =>
                                {
                                    asset.Addons = currentAddons;
                                    asset.AddonStates = currentAddonStates;
                                };
                                if (action.AffectedAddonIds != null && action.PreviousAddonStates != null)
                                {
                                    foreach (var addonId in action.AffectedAddonIds)
                                    {
                                        if (action.PreviousAddonStates.TryGetValue(addonId, out var previousState))
                                        {
                                            asset.AddAddon(addonId, previousState);
                                        }
                                    }
                                }
                                else if (action.AddonId != null && action.AddonState.HasValue)
                                {
                                    asset.AddAddon(action.AddonId, action.AddonState.Value);
                                }

                                actionHandled = true;
                                requiresRuntimeReconcile = true;
                            }
                        }
                        break;

                    case UndoActionType.AssetEdited:
                        if (action.AssetId != null)
                        {
                            var asset = configuration.Assets.FirstOrDefault(a => a.Id == action.AssetId);
                            if (asset != null)
                            {
                                var currentName = asset.Name;
                                var currentImageReference = asset.ImagePath;
                                var currentImagePath = ResolveAssetImagePath(asset);
                                asset.ImagePath = action.PreviousImagePath;
                                var previousImagePath = ResolveAssetImagePath(asset);
                                asset.ImagePath = currentImageReference;

                                var imageSnapshots =
                                    new Dictionary<string, (bool Exists, byte[]? Bytes, FileAttributes Attributes)>(
                                        StringComparer.OrdinalIgnoreCase);
                                if (action.AssetImageChanged)
                                {
                                    foreach (var path in new[] { currentImagePath, previousImagePath }
                                                 .Where(path => !string.IsNullOrWhiteSpace(path))
                                                 .Cast<string>()
                                                 .Distinct(StringComparer.OrdinalIgnoreCase))
                                    {
                                        var exists = File.Exists(path);
                                        imageSnapshots[path] = exists
                                            ? (true, File.ReadAllBytes(path), File.GetAttributes(path))
                                            : (false, null, FileAttributes.Normal);
                                    }
                                }

                                rollbackMutation = () =>
                                {
                                    asset.Name = currentName;
                                    asset.ImagePath = currentImageReference;
                                    foreach (var snapshot in imageSnapshots)
                                    {
                                        if (!snapshot.Value.Exists)
                                        {
                                            if (File.Exists(snapshot.Key))
                                            {
                                                File.SetAttributes(snapshot.Key, FileAttributes.Normal);
                                                File.Delete(snapshot.Key);
                                            }
                                            continue;
                                        }

                                        var directory = Path.GetDirectoryName(snapshot.Key);
                                        if (!string.IsNullOrWhiteSpace(directory))
                                        {
                                            Directory.CreateDirectory(directory);
                                        }
                                        File.WriteAllBytes(snapshot.Key, snapshot.Value.Bytes!);
                                        File.SetAttributes(snapshot.Key, snapshot.Value.Attributes);
                                    }
                                };

                                if (action.AssetNameChanged &&
                                    action.PreviousAssetName != null)
                                {
                                    asset.Name = action.PreviousAssetName;
                                }

                                if (action.AssetImageChanged)
                                {
                                    if (!string.IsNullOrWhiteSpace(currentImagePath) &&
                                        File.Exists(currentImagePath))
                                    {
                                        File.SetAttributes(currentImagePath, FileAttributes.Normal);
                                        File.Delete(currentImagePath);
                                    }

                                    asset.ImagePath = action.PreviousImagePath;
                                    if (action.PreviousImageBytes != null &&
                                        !string.IsNullOrWhiteSpace(previousImagePath))
                                    {
                                        var directory = Path.GetDirectoryName(previousImagePath);
                                        if (!string.IsNullOrWhiteSpace(directory))
                                        {
                                            Directory.CreateDirectory(directory);
                                        }
                                        File.WriteAllBytes(
                                            previousImagePath,
                                            action.PreviousImageBytes);
                                    }
                                }

                                actionHandled = true;
                            }
                        }
                        break;

                    case UndoActionType.AssetRenamed:
                        if (action.AssetId != null && action.PreviousAssetName != null)
                        {
                            var asset = configuration.Assets.FirstOrDefault(a => a.Id == action.AssetId);
                            if (asset != null)
                            {
                                var currentName = asset.Name;
                                rollbackMutation = () => asset.Name = currentName;
                                asset.Name = action.PreviousAssetName;
                                actionHandled = true;
                            }
                        }
                        break;

                    case UndoActionType.GamBundleImported:
                        {
                            var assetIds = new HashSet<string>(
                                action.AffectedAssetIds ?? new List<string>(),
                                StringComparer.Ordinal);
                            var groupIds = new HashSet<string>(
                                action.AffectedGroupIds ?? new List<string>(),
                                StringComparer.Ordinal);
                            if (assetIds.Count == 0 && groupIds.Count == 0)
                            {
                                break;
                            }

                            var removedAssets = configuration.Assets
                                .Where(asset => assetIds.Contains(asset.Id))
                                .ToList();
                            var removedGroups = configuration.AssetGroups
                                .Where(group => groupIds.Contains(group.Id))
                                .ToList();
                            if (removedAssets.Count != assetIds.Count ||
                                removedGroups.Count != groupIds.Count)
                            {
                                break;
                            }

                            foreach (var removedAsset in removedAssets)
                            {
                                var path = ResolveAssetImagePath(removedAsset);
                                if (!string.IsNullOrWhiteSpace(path))
                                {
                                    imagePathsToDeleteAfterPersist.Add(path);
                                }
                            }
                            foreach (var removedGroup in removedGroups)
                            {
                                var path = ResolveAssetGroupImagePath(removedGroup);
                                if (!string.IsNullOrWhiteSpace(path))
                                {
                                    imagePathsToDeleteAfterPersist.Add(path);
                                }
                            }

                            var previousAssets = configuration.Assets.ToList();
                            var previousGroups = configuration.AssetGroups.ToList();
                            var currentMaxNestedGroupDepth =
                                configuration.MaxNestedGroupDepth;
                            rollbackMutation = () =>
                            {
                                configuration.Assets.Clear();
                                configuration.Assets.AddRange(previousAssets);
                                configuration.AssetGroups.Clear();
                                configuration.AssetGroups.AddRange(previousGroups);
                                configuration.MaxNestedGroupDepth =
                                    currentMaxNestedGroupDepth;
                            };
                            configuration.Assets.RemoveAll(asset =>
                                assetIds.Contains(asset.Id));
                            configuration.AssetGroups.RemoveAll(group =>
                                groupIds.Contains(group.Id));
                            if (action.PreviousMaxNestedGroupDepth is int previousDepth &&
                                previousDepth >= Configuration.MinimumNestedGroupDepth &&
                                previousDepth <= Configuration.MaximumNestedGroupDepth)
                            {
                                configuration.MaxNestedGroupDepth = previousDepth;
                            }
                            actionHandled = true;
                            removedByUndo = removedAssets;
                        }
                        break;

                    case UndoActionType.AssetGroupImageChanged:
                        if (action.GroupId != null)
                        {
                            var group = configuration.AssetGroups.FirstOrDefault(candidate =>
                                string.Equals(candidate.Id, action.GroupId, StringComparison.Ordinal));
                            if (group != null)
                            {
                                var currentName = group.Name;
                                var currentImageReference = group.ImagePath;
                                var currentImagePath = ResolveAssetGroupImagePath(group);
                                group.ImagePath = action.PreviousGroupImagePath;
                                var previousImagePath = ResolveAssetGroupImagePath(group);
                                group.ImagePath = currentImageReference;

                                var imageSnapshots =
                                    new Dictionary<string, (bool Exists, byte[]? Bytes, FileAttributes Attributes)>(
                                        StringComparer.OrdinalIgnoreCase);
                                foreach (var path in new[] { currentImagePath, previousImagePath }
                                             .Where(path => !string.IsNullOrWhiteSpace(path))
                                             .Cast<string>()
                                             .Distinct(StringComparer.OrdinalIgnoreCase))
                                {
                                    var exists = File.Exists(path);
                                    imageSnapshots[path] = exists
                                        ? (true, File.ReadAllBytes(path), File.GetAttributes(path))
                                        : (false, null, FileAttributes.Normal);
                                }

                                rollbackMutation = () =>
                                {
                                    group.Name = currentName;
                                    group.ImagePath = currentImageReference;
                                    RestoreImageFileSnapshotsSafely(imageSnapshots, "Undo Asset Group edit");
                                };

                                if (action.PreviousGroupName != null)
                                {
                                    group.Name = action.PreviousGroupName;
                                }
                                if (!string.IsNullOrWhiteSpace(currentImagePath) &&
                                    File.Exists(currentImagePath))
                                {
                                    File.SetAttributes(currentImagePath, FileAttributes.Normal);
                                    File.Delete(currentImagePath);
                                }
                                group.ImagePath = action.PreviousGroupImagePath;
                                if (action.PreviousGroupImageBytes != null &&
                                    !string.IsNullOrWhiteSpace(previousImagePath))
                                {
                                    var directory = Path.GetDirectoryName(previousImagePath);
                                    if (!string.IsNullOrWhiteSpace(directory))
                                    {
                                        Directory.CreateDirectory(directory);
                                    }
                                    File.WriteAllBytes(
                                        previousImagePath,
                                        action.PreviousGroupImageBytes);
                                }
                                actionHandled = true;
                            }
                        }
                        break;

                    case UndoActionType.AssetFavoriteChanged:
                        if (action.AssetId != null && action.PreviousFavoriteState.HasValue)
                        {
                            var asset = configuration.Assets.FirstOrDefault(a => a.Id == action.AssetId);
                            if (asset != null)
                            {
                                var currentFavorite = asset.IsFavorite;
                                rollbackMutation = () => asset.IsFavorite = currentFavorite;
                                asset.IsFavorite = action.PreviousFavoriteState.Value;
                                actionHandled = true;
                            }
                        }
                        break;

                    case UndoActionType.AssetImageChanged:
                        if (action.AssetId != null)
                        {
                            var asset = configuration.Assets.FirstOrDefault(a => a.Id == action.AssetId);
                            if (asset != null)
                            {
                                var currentImageReference = asset.ImagePath;
                                var currentImagePath = ResolveAssetImagePath(asset);
                                asset.ImagePath = action.PreviousImagePath;
                                var previousImagePath = ResolveAssetImagePath(asset);
                                asset.ImagePath = currentImageReference;

                                var imageSnapshots =
                                    new Dictionary<string, (bool Exists, byte[]? Bytes, FileAttributes Attributes)>(
                                        StringComparer.OrdinalIgnoreCase);
                                foreach (var path in new[] { currentImagePath, previousImagePath }
                                             .Where(path => !string.IsNullOrWhiteSpace(path))
                                             .Cast<string>()
                                             .Distinct(StringComparer.OrdinalIgnoreCase))
                                {
                                    var exists = File.Exists(path);
                                    imageSnapshots[path] = exists
                                        ? (true, File.ReadAllBytes(path), File.GetAttributes(path))
                                        : (false, null, FileAttributes.Normal);
                                }

                                rollbackMutation = () =>
                                {
                                    asset.ImagePath = currentImageReference;
                                    foreach (var snapshot in imageSnapshots)
                                    {
                                        if (!snapshot.Value.Exists)
                                        {
                                            if (File.Exists(snapshot.Key))
                                            {
                                                File.SetAttributes(snapshot.Key, FileAttributes.Normal);
                                                File.Delete(snapshot.Key);
                                            }
                                            continue;
                                        }

                                        var directory = Path.GetDirectoryName(snapshot.Key);
                                        if (!string.IsNullOrWhiteSpace(directory))
                                        {
                                            Directory.CreateDirectory(directory);
                                        }
                                        File.WriteAllBytes(snapshot.Key, snapshot.Value.Bytes!);
                                        File.SetAttributes(snapshot.Key, snapshot.Value.Attributes);
                                    }
                                };

                                if (!string.IsNullOrWhiteSpace(currentImagePath) && File.Exists(currentImagePath))
                                {
                                    File.SetAttributes(currentImagePath, FileAttributes.Normal);
                                    File.Delete(currentImagePath);
                                }

                                asset.ImagePath = action.PreviousImagePath;
                                if (action.PreviousImageBytes != null &&
                                    !string.IsNullOrWhiteSpace(previousImagePath))
                                {
                                    var imageDirectory = Path.GetDirectoryName(previousImagePath);
                                    if (!string.IsNullOrWhiteSpace(imageDirectory))
                                    {
                                        Directory.CreateDirectory(imageDirectory);
                                    }
                                    File.WriteAllBytes(previousImagePath, action.PreviousImageBytes);
                                }
                                actionHandled = true;
                            }
                        }
                        break;

                    case UndoActionType.AssetStatesChanged:
                    case UndoActionType.AllOff:
                        if (action.PreviousAssetStates != null)
                        {
                            var currentStates = configuration.Assets
                                .Where(asset => action.PreviousAssetStates.ContainsKey(asset.Id))
                                .ToDictionary(
                                    asset => asset.Id,
                                    asset => asset.GetWholeState(),
                                    StringComparer.Ordinal);
                            rollbackMutation = () =>
                            {
                                foreach (var current in currentStates)
                                {
                                    configuration.Assets
                                        .FirstOrDefault(asset => asset.Id == current.Key)
                                        ?.SetWholeState(current.Value);
                                }
                            };
                            foreach (var previous in action.PreviousAssetStates)
                            {
                                var asset = configuration.Assets.FirstOrDefault(a => a.Id == previous.Key);
                                asset?.SetWholeState(previous.Value);
                            }
                            actionHandled = true;
                            requiresRuntimeReconcile = true;
                        }
                        break;

                    case UndoActionType.AssetVersionRestored:
                        if (action.AssetId != null && action.PreviousMembership != null)
                        {
                            var asset = configuration.Assets.FirstOrDefault(a => a.Id == action.AssetId);
                            if (asset != null)
                            {
                                var currentMembership = asset.Addons.ToList();
                                var currentVersion = asset.CurrentVersion;
                                rollbackMutation = () =>
                                {
                                    asset.Addons = currentMembership;
                                    asset.CurrentVersion = currentVersion;
                                };
                                asset.Addons = action.PreviousMembership
                                    .Distinct(StringComparer.Ordinal)
                                    .ToList();
                                if (action.PreviousCurrentVersion is int previousVersion)
                                {
                                    asset.CurrentVersion = asset.VersionHistory.Any(v => v.Version == previousVersion)
                                        ? previousVersion
                                        : 0;
                                }
                                actionHandled = true;
                                requiresRuntimeReconcile = true;
                            }
                        }
                        break;
                }
                }

                if (!actionHandled)
                {
                    throw new InvalidOperationException(
                        $"Undo target is no longer available for action {action.Id}.");
                }

                await SaveConfigurationFromTransactionAsync(tx);
                configurationPersisted = true;
                foreach (var imagePath in imagePathsToDeleteAfterPersist
                             .Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    TryDeleteImportedAssetImage(imagePath);
                }

                Func<Task>? postCommitReconcile = null;
                if (removedByUndo != null)
                {
                    var affected = GetUndoRuntimeAssets(removedByUndo, action);
                    if (affected.Any(asset => asset.State != AddonState.Disabled && asset.Addons.Count > 0))
                    {
                        var removedSnapshot = GetWorkshopSnapshotFromCache();
                        postCommitReconcile = async () =>
                        {
                            try
                            {
                                await ApplyMembershipChangesAsync(
                                    removedSnapshot,
                                    "UndoAsync.RemovedAssets",
                                    removedAssets: affected);
                            }
                            catch (Exception ex)
                            {
                                SafeHandlePostCommitError(
                                    ex,
                                    "Undo was saved, but a subsequent step failed.",
                                    ErrorSeverity.Warning);
                            }
                        };
                    }
                }
                else if (requiresRuntimeReconcile)
                {
                    postCommitReconcile = () =>
                    {
                        try
                        {
                            UpdateAddonStates();
                        }
                        catch (Exception ex)
                        {
                            // The desired state is already durable. Runtime failure follows
                            // the same latest-full-reconcile contract as other mutations.
                            QueueRuntimeApplyOrRemember("UndoAsync.RuntimeReconcile");
                            SafeHandlePostCommitError(
                                ex,
                                "Undo was saved; runtime reconciliation was queued",
                                ErrorSeverity.Warning);
                        }
                        return Task.CompletedTask;
                    };
                }

                success = true;
                return (true, postCommitReconcile);
            }
            catch (Exception ex)
            {
                if (configurationPersisted)
                {
                    Func<Task>? deferredErrorReconcile = null;
                    if (requiresRuntimeReconcile)
                    {
                        deferredErrorReconcile = () =>
                        {
                            QueueRuntimeApplyOrRemember("UndoAsync.PersistedFailure");
                            return Task.CompletedTask;
                        };
                    }
                    try
                    {
                        errorHandler.HandleError(
                            ex,
                            "Undo was saved, but a subsequent step failed.",
                            ErrorSeverity.Warning);
                    }
                    catch
                    {
                        // Post-commit diagnostic sink must never invert a committed Undo.
                    }
                    success = true;
                    return (true, deferredErrorReconcile);
                }

                RollbackConfigurationTransaction(
                    tx,
                    nameof(UndoLastActionCoreAsync),
                    () =>
                    {
                        rollbackMutation?.Invoke();
                        configuration.LastUpdated = previousLastUpdated;
                    });

                undoManager.RecordAction(action);

                if (FindStrictLinkModeException(ex) is StrictLinkModeException strict)
                {
                    strictFailure = strict;
                    errorCode = "strict_link_copy_blocked";
                }
                else
                {
                    errorCode = "undo_failed";
                }

                return (false, null);
            }
            finally
            {
                stopwatch.Stop();
                var afterSnapshot = CaptureState();
                var afterHash = ComputeStateHash(afterSnapshot);

                LogExperimentEvent(
                    "UndoEnd",
                    eventScope: "system",
                    targetId: action.Id,
                    result: success ? "success" : "fail",
                    durationMs: stopwatch.ElapsedMilliseconds,
                    beforeHash: beforeHash,
                    afterHash: afterHash,
                    errorCode: errorCode,
                    operationId: operationId);

                if (strictFailure != null)
                {
                    throw strictFailure;
                }
            }
        }
        
    }
}
