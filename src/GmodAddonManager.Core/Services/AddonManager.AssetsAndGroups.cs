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
        /// In-memory staged asset creation. Callers are responsible for persisting
        /// via SaveConfigurationAsync / SaveConfigurationImmediatelyAsync.
        /// </summary>
        public void CreateAsset(string name)
        {
            name = NormalizeGamAssetName(name);
            assetStatesGate.Wait();
            try
            {
                if (AssetNameExists(name))
                {
                    throw new InvalidOperationException($"Asset name already exists: {name}");
                }

                errorHandler.HandleInfo($"CreateAsset: Creating asset with name: {name}", "CreateAsset");
                var asset = new Asset(name);
                var undoAction = assetGroupService.AddNewAsset(configuration, asset);
                Interlocked.Increment(ref _configMutationVersion);
                errorHandler.HandleInfo($"CreateAsset: Asset created with ID: {asset.Id}, Total assets: {configuration.Assets.Count}", "CreateAsset");
                undoManager.RecordAction(undoAction);
            }
            finally
            {
                assetStatesGate.Release();
            }
        }

        public async Task<Asset> CreateAssetAsync(string name)
        {
            RequireNoActiveTrial();
            var normalizedName = NormalizeGamAssetName(name);
            await assetStatesGate.WaitAsync();
            try
            {
                RequireNoActiveTrial();
                if (AssetNameExists(normalizedName))
                {
                    throw new InvalidOperationException($"Asset name already exists: {normalizedName}");
                }

                SafeLogInfo($"CreateAsset: Creating asset with name: {normalizedName}", "CreateAsset");
                using var tx = BeginConfigurationTransaction();
                var created = new Asset(normalizedName);
                UndoAction undoAction;
                try
                {
                    undoAction = assetGroupService.AddNewAsset(configuration, created);
                    await SaveConfigurationFromTransactionAsync(tx);
                }
                catch
                {
                    RollbackConfigurationTransaction(
                        tx,
                        nameof(CreateAssetAsync),
                        () => configuration.Assets.Remove(created));
                    throw;
                }

                undoManager.RecordAction(undoAction);
                SafeLogInfo($"CreateAsset: Asset created with ID: {created.Id}, Total assets: {configuration.Assets.Count}", "CreateAsset");
                return created;
            }
            finally
            {
                assetStatesGate.Release();
            }
        }

        private static void ThrowIfSmartAssetMembershipOwned(Asset asset)
        {
            if (asset.IsSmart)
            {
                throw new InvalidOperationException(
                    "Smart Asset membership is managed by its rule and cannot be edited manually.");
            }
        }

        public async Task<Asset> CreateSmartAssetAsync(
            string name,
            AssetMembershipRule rule)
        {
            RequireNoActiveTrial();
            var normalizedName = NormalizeGamAssetName(name);
            if (!AddonClassificationService.TryNormalizeRule(
                    rule,
                    out var normalizedRule,
                    out var ruleError))
            {
                throw new ArgumentException(ruleError, nameof(rule));
            }

            Asset asset;
            SmartAssetReconciliationResult? reconciliation = null;
            SteamWorkshopSnapshot snapshot;
            await assetStatesGate.WaitAsync();
            try
            {
                RequireNoActiveTrial();
                if (AssetNameExists(normalizedName))
                {
                    throw new InvalidOperationException(
                        $"Asset name already exists: {normalizedName}");
                }

                using var tx = BeginConfigurationTransaction();
                asset = new Asset(normalizedName)
                {
                    MembershipRule = normalizedRule,
                    SmartAutomationState = new SmartAssetAutomationState
                    {
                        SchemaVersion = SmartAssetAutomationState.CurrentSchemaVersion,
                        Status = SmartAssetAutomationStatus.Active
                    }
                };
                UndoAction undoAction;
                try
                {
                    undoAction = assetGroupService.AddNewAsset(configuration, asset);
                    undoAction.Description = $"Smart Asset '{normalizedName}' created";
                    snapshot = GetWorkshopSnapshotFromCache();
                    if (snapshot.IsAuthoritative)
                    {
                        RefreshClassificationMetadataForIds(snapshot.SubscribedIds);
                        reconciliation = smartAssetReconciliationService.Reconcile(
                            configuration,
                            snapshot.SubscribedIds);
                    }

                    await SaveConfigurationFromTransactionAsync(tx);
                }
                catch
                {
                    RollbackConfigurationTransaction(tx, nameof(CreateSmartAssetAsync));
                    throw;
                }

                undoManager.RecordAction(undoAction);
            }
            finally
            {
                assetStatesGate.Release();
            }

            await ApplySavedSmartChangesAsync(snapshot, reconciliation, nameof(CreateSmartAssetAsync));
            return asset;
        }

        public async Task<SmartAssetReconciliationResult> ReconcileSmartAssetsAsync()
        {
            SteamWorkshopSnapshot snapshot;
            SmartAssetReconciliationResult result;
            await assetStatesGate.WaitAsync();
            try
            {
                snapshot = GetWorkshopSnapshotFromCache();
                if (!snapshot.IsAuthoritative)
                {
                    return SmartAssetReconciliationResult.NotAuthoritative();
                }

                using var tx = BeginConfigurationTransaction();
                try
                {
                    var metadataChanged = RefreshClassificationMetadataForIds(
                        snapshot.SubscribedIds);
                    result = smartAssetReconciliationService.Reconcile(
                        configuration,
                        snapshot.SubscribedIds);
                    if (metadataChanged || result.ConfigurationChanged)
                    {
                        await SaveConfigurationFromTransactionAsync(tx);
                    }
                }
                catch
                {
                    RollbackConfigurationTransaction(tx, nameof(ReconcileSmartAssetsAsync));
                    throw;
                }
            }
            finally
            {
                assetStatesGate.Release();
            }

            await ApplySavedSmartChangesAsync(snapshot, result, nameof(ReconcileSmartAssetsAsync));
            return result;
        }

        public AssetGroupDisplayState GetAssetGroupDisplayState(string groupId)
        {
            return assetGroupService.GetDisplayState(configuration, groupId);
        }

        public IReadOnlyList<Asset> GetOrderedAssetGroupChildren(string groupId)
        {
            return assetGroupService.GetOrderedChildren(configuration, groupId);
        }

        public IReadOnlyList<AssetGroup> GetOrderedAssetGroupChildGroups(string groupId)
        {
            return assetGroupService.GetOrderedChildGroups(configuration, groupId);
        }

        public Task<AssetGroup> CreateAssetGroupAsync(
            string name,
            IEnumerable<string>? memberAssetIds)
        {
            return CreateAssetGroupAsync(
                name,
                parentGroupId: null,
                memberAssetIds,
                childGroupIds: null);
        }

        public async Task<AssetGroup> CreateAssetGroupAsync(
            string name,
            string? parentGroupId,
            IEnumerable<string>? memberAssetIds,
            IEnumerable<string>? childGroupIds)
        {
            AssetGroup? created = null;
            await ExecuteSerializedAssetGroupMutationAsync(
                () =>
                {
                    created = assetGroupService.CreateGroup(
                        configuration,
                        NormalizeGamAssetName(name),
                        parentGroupId,
                        memberAssetIds,
                        childGroupIds,
                        out var undoAction);
                    return undoAction;
                },
                requiresRuntimeReconcile: false,
                "Asset Group creation");
            return created!;
        }

        public async Task<Asset> CreateAssetInGroupAsync(
            string name,
            string groupId,
            AssetMembershipRule? rule)
        {
            RequireNoActiveTrial();
            var normalizedName = NormalizeGamAssetName(name);
            AssetMembershipRule? normalizedRule = null;
            if (rule != null && !AddonClassificationService.TryNormalizeRule(
                    rule,
                    out normalizedRule,
                    out var ruleError))
            {
                throw new ArgumentException(ruleError, nameof(rule));
            }

            Asset? createdAsset = null;
            SteamWorkshopSnapshot? snapshot = null;
            SmartAssetReconciliationResult? reconciliation = null;
            await assetStatesGate.WaitAsync();
            try
            {
                RequireNoActiveTrial();
                using var tx = BeginConfigurationTransaction();
                UndoAction? undoAction;
                try
                {
                    var asset = new Asset(normalizedName);
                    if (normalizedRule != null)
                    {
                        asset.MembershipRule = normalizedRule;
                        asset.SmartAutomationState = new SmartAssetAutomationState
                        {
                            SchemaVersion = SmartAssetAutomationState.CurrentSchemaVersion,
                            Status = SmartAssetAutomationStatus.Active
                        };
                    }

                    undoAction = assetGroupService.AddNewAsset(
                        configuration,
                        asset,
                        groupId);
                    snapshot = asset.IsSmart ? GetWorkshopSnapshotFromCache() : null;
                    if (snapshot?.IsAuthoritative == true)
                    {
                        RefreshClassificationMetadataForIds(snapshot.SubscribedIds);
                        reconciliation = smartAssetReconciliationService.Reconcile(
                            configuration,
                            snapshot.SubscribedIds);
                    }

                    createdAsset = asset;
                }
                catch
                {
                    RollbackConfigurationTransaction(tx, "Asset creation inside an Asset Group");
                    throw;
                }

                await CommitAssetGroupMutationAsync(
                    undoAction,
                    tx,
                    "Asset creation inside an Asset Group");
            }
            finally
            {
                assetStatesGate.Release();
            }

            if (snapshot != null)
            {
                await ApplySavedSmartChangesAsync(snapshot, reconciliation, nameof(CreateAssetInGroupAsync));
            }

            return createdAsset!;
        }

        public Task ApplyAssetGroupStateAsync(string groupId, AddonState state) =>
            TryApplyAssetGroupStateAsync(groupId, state, expected: null);

        public Task SetAssetGroupFavoriteAsync(
            string groupId,
            bool isFavorite)
        {
            return ExecuteSerializedAssetGroupMutationAsync(
                () => assetGroupService.SetFavorite(
                    configuration,
                    AssetListEntryKind.Group,
                    groupId,
                    isFavorite),
                requiresRuntimeReconcile: false,
                "Asset Group favorite change");
        }

        public Task SetAssetGroupMembersAsync(
            string groupId,
            IEnumerable<string>? memberAssetIds)
        {
            return ExecuteSerializedAssetGroupMutationAsync(
                () => assetGroupService.SetGroupMembers(
                    configuration,
                    groupId,
                    memberAssetIds),
                requiresRuntimeReconcile: false,
                "Asset Group membership change");
        }

        public Task SetAssetGroupMembersAsync(
            string groupId,
            IEnumerable<string>? memberAssetIds,
            IEnumerable<string>? childGroupIds)
        {
            return ExecuteSerializedAssetGroupMutationAsync(
                () => assetGroupService.SetGroupMembers(
                    configuration,
                    groupId,
                    memberAssetIds,
                    childGroupIds),
                requiresRuntimeReconcile: false,
                "Asset Group membership change");
        }

        public Task MoveAssetToGroupAsync(
            string assetId,
            string? destinationGroupId)
        {
            return ExecuteSerializedAssetGroupMutationAsync(
                () => assetGroupService.MoveAsset(
                    configuration,
                    assetId,
                    destinationGroupId),
                requiresRuntimeReconcile: false,
                "Asset Group membership change");
        }

        public Task MoveAssetGroupAsync(
            string groupId,
            string? destinationGroupId)
        {
            return ExecuteSerializedAssetGroupMutationAsync(
                () => assetGroupService.MoveGroup(
                    configuration,
                    groupId,
                    destinationGroupId),
                requiresRuntimeReconcile: false,
                "Nested Asset Group membership change");
        }

        public Task SetMaxNestedGroupDepthAsync(int maxNestedDepth)
        {
            return ExecuteSerializedAssetGroupMutationAsync(
                () => assetGroupService.SetMaxNestedGroupDepth(
                    configuration,
                    maxNestedDepth),
                requiresRuntimeReconcile: false,
                "Maximum nested Asset Group depth change");
        }

        public Task<bool> UpdateAssetMemoAsync(
            string assetId,
            string? memo)
        {
            return ExecuteSerializedAssetGroupMutationAsync(
                () => assetGroupService.SetAssetMemo(
                    configuration,
                    assetId,
                    memo),
                requiresRuntimeReconcile: false,
                "Asset memo change");
        }

        public Task<bool> UpdateAssetGroupMemoAsync(
            string groupId,
            string? memo)
        {
            return ExecuteSerializedAssetGroupMutationAsync(
                () => assetGroupService.SetGroupMemo(
                    configuration,
                    groupId,
                    memo),
                requiresRuntimeReconcile: false,
                "Asset Group memo change");
        }

        public Task<bool> UpdateAssetGroupDetailsAsync(
            string groupId,
            string newName,
            string? memo,
            IEnumerable<string>? memberAssetIds,
            IEnumerable<string>? childGroupIds)
        {
            return ExecuteSerializedAssetGroupMutationAsync(
                () => assetGroupService.UpdateGroupDetails(
                    configuration,
                    groupId,
                    newName,
                    memo,
                    memberAssetIds,
                    childGroupIds),
                requiresRuntimeReconcile: false,
                "Asset Group details update");
        }

        public Task<bool> DeleteAssetGroupAsync(string groupId)
        {
            RequireNoActiveTrial();
            return DeleteAssetGroupAsync(
                groupId,
                AssetGroupDeleteMode.KeepAssets);
        }

        public async Task<bool> DeleteAssetGroupAsync(
            string groupId,
            AssetGroupDeleteMode deleteMode)
        {
            RequireNoActiveTrial();
            if (!Enum.IsDefined(typeof(AssetGroupDeleteMode), deleteMode))
            {
                throw new ArgumentOutOfRangeException(nameof(deleteMode));
            }

            await assetStatesGate.WaitAsync();
            var gateHeld = true;
            try
            {
                RequireNoActiveTrial();
                if (configuration.AssetGroups.All(group =>
                        !string.Equals(group.Id, groupId, StringComparison.Ordinal)))
                {
                    return false;
                }

                using var tx = BeginConfigurationTransaction();
                UndoAction undoAction;
                try
                {
                    undoAction = assetGroupService.DeleteGroup(
                        configuration,
                        groupId,
                        deleteMode);
                }
                catch
                {
                    RollbackConfigurationTransaction(
                        tx,
                        deleteMode == AssetGroupDeleteMode.DeleteAssets
                            ? "Asset Group and contained Asset deletion"
                            : "Asset Group deletion");
                    throw;
                }

                var operationName = deleteMode == AssetGroupDeleteMode.DeleteAssets
                    ? "Asset Group and contained Asset deletion"
                    : "Asset Group deletion";
                var requiresRuntimeReconcile = undoAction.DeletedAssets?.Count > 0;
                await CommitAssetGroupMutationAsync(
                    undoAction,
                    tx,
                    operationName);
                assetStatesGate.Release();
                gateHeld = false;

                if (requiresRuntimeReconcile)
                {
                    await ReconcileRuntimeAfterMutationAsync(operationName);
                }
                return true;
            }
            finally
            {
                if (gateHeld)
                {
                    assetStatesGate.Release();
                }
            }
        }

        public Task ReorderAssetListEntryAsync(
            AssetListEntryKind kind,
            string entryId,
            int targetIndex,
            string? parentGroupId = null)
        {
            return ExecuteSerializedAssetGroupMutationAsync(
                () => assetGroupService.ReorderEntry(
                    configuration,
                    kind,
                    entryId,
                    targetIndex,
                    parentGroupId),
                requiresRuntimeReconcile: false,
                "Asset list reorder");
        }

        private async Task<bool> ExecuteSerializedAssetGroupMutationAsync(
            Func<UndoAction?> mutate,
            bool requiresRuntimeReconcile,
            string operationName)
        {
            RequireNoActiveTrial();
            UndoAction? undoAction;
            await assetStatesGate.WaitAsync();
            try
            {
                RequireNoActiveTrial();
                using var tx = BeginConfigurationTransaction();
                try
                {
                    undoAction = mutate();
                }
                catch
                {
                    RollbackConfigurationTransaction(tx, operationName);
                    throw;
                }

                await CommitAssetGroupMutationAsync(
                    undoAction,
                    tx,
                    operationName);
            }
            finally
            {
                assetStatesGate.Release();
            }

            if (undoAction != null && requiresRuntimeReconcile)
            {
                await ReconcileRuntimeAfterMutationAsync(operationName);
            }

            return undoAction != null;
        }

        private async Task CommitAssetGroupMutationAsync(
            UndoAction? undoAction,
            ConfigurationTransaction transaction,
            string operationName)
        {
            if (undoAction == null)
            {
                return;
            }

            try
            {
                await SaveConfigurationFromTransactionAsync(transaction);
            }
            catch
            {
                RollbackConfigurationTransaction(transaction, operationName);
                throw;
            }

            undoManager.RecordAction(undoAction);
        }

        private async Task ReconcileRuntimeAfterMutationAsync(string operationName)
        {
            try
            {
                await UpdateAddonStatesAsync();
            }
            catch (Exception ex)
            {
                QueueRuntimeApplyOrRemember(operationName);
                SafeHandlePostCommitError(
                    ex,
                    $"{operationName} was saved; runtime reconciliation was queued",
                    ErrorSeverity.Warning);
            }
        }

        private void SafeLogWarning(string message, string context)
        {
            try
            {
                errorHandler.HandleWarning(message, context);
            }
            catch
            {
                // Never allow a secondary warning sink error to mask a primary transaction failure.
            }
        }

    }
}
