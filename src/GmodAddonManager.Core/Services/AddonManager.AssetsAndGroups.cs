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
        public void CreateAsset(string name)
        {
            name = NormalizeGamAssetName(name);
            if (AssetNameExists(name))
            {
                throw new InvalidOperationException($"Asset name already exists: {name}");
            }

            errorHandler.HandleInfo($"CreateAsset: Creating asset with name: {name}", "CreateAsset");
            var asset = new Asset(name);
            var undoAction = assetGroupService.AddNewAsset(configuration, asset);
            errorHandler.HandleInfo($"CreateAsset: Asset created with ID: {asset.Id}, Total assets: {configuration.Assets.Count}", "CreateAsset");
            undoManager.RecordAction(undoAction);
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

                errorHandler.HandleInfo($"CreateAsset: Creating asset with name: {normalizedName}", "CreateAsset");
                var created = new Asset(normalizedName);
                var undoAction = assetGroupService.AddNewAsset(configuration, created);
                errorHandler.HandleInfo($"CreateAsset: Asset created with ID: {created.Id}, Total assets: {configuration.Assets.Count}", "CreateAsset");

                try
                {
                    await SaveConfigurationImmediatelyAsync();
                }
                catch
                {
                    configuration.Assets.Remove(created);
                    throw;
                }

                undoManager.RecordAction(undoAction);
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
            if (AssetNameExists(normalizedName))
            {
                throw new InvalidOperationException(
                    $"Asset name already exists: {normalizedName}");
            }

            if (!AddonClassificationService.TryNormalizeRule(
                    rule,
                    out var normalizedRule,
                    out var ruleError))
            {
                throw new ArgumentException(ruleError, nameof(rule));
            }

            var asset = new Asset(normalizedName)
            {
                MembershipRule = normalizedRule,
                SmartAutomationState = new SmartAssetAutomationState
                {
                    SchemaVersion = SmartAssetAutomationState.CurrentSchemaVersion,
                    Status = SmartAssetAutomationStatus.Active
                }
            };
            var undoAction = assetGroupService.AddNewAsset(configuration, asset);
            undoAction.Description = $"Smart Asset '{normalizedName}' created";
            undoManager.RecordAction(undoAction);

            SmartAssetReconciliationResult? reconciliation = null;
            SteamWorkshopSnapshot snapshot;
            try
            {
                snapshot = GetWorkshopSnapshotFromCache();
                if (snapshot.IsAuthoritative)
                {
                    RefreshClassificationMetadataForIds(snapshot.SubscribedIds);
                    reconciliation = smartAssetReconciliationService.Reconcile(
                        configuration,
                        snapshot.SubscribedIds);
                }

                await SaveConfigurationImmediatelyAsync();
            }
            catch
            {
                configuration.Assets.Remove(asset);
                undoManager.RemoveAction(undoAction);
                throw;
            }

            await ApplySavedSmartChangesAsync(snapshot, reconciliation, nameof(CreateSmartAssetAsync));
            return asset;
        }

        public async Task<SmartAssetReconciliationResult> ReconcileSmartAssetsAsync()
        {
            var snapshot = GetWorkshopSnapshotFromCache();
            if (!snapshot.IsAuthoritative)
            {
                return SmartAssetReconciliationResult.NotAuthoritative();
            }

            var metadataChanged = RefreshClassificationMetadataForIds(
                snapshot.SubscribedIds);
            var result = smartAssetReconciliationService.Reconcile(
                configuration,
                snapshot.SubscribedIds);
            if (metadataChanged || result.ConfigurationChanged)
            {
                await SaveConfigurationImmediatelyAsync();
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
                var rollback = CloneConfiguration(configuration);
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
                    RestoreConfigurationInPlace(configuration, rollback);
                    throw;
                }

                await CommitAssetGroupMutationAsync(
                    undoAction,
                    rollback,
                    requiresRuntimeReconcile: false,
                    "Asset creation inside an Asset Group",
                    useScopedUndoRollback: reconciliation == null);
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
            try
            {
                RequireNoActiveTrial();
                if (configuration.AssetGroups.All(group =>
                        !string.Equals(group.Id, groupId, StringComparison.Ordinal)))
                {
                    return false;
                }

                var rollback = CloneConfiguration(configuration);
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
                    RestoreConfigurationInPlace(configuration, rollback);
                    throw;
                }

                await CommitAssetGroupMutationAsync(
                    undoAction,
                    rollback,
                    requiresRuntimeReconcile: undoAction.DeletedAssets?.Count > 0,
                    deleteMode == AssetGroupDeleteMode.DeleteAssets
                        ? "Asset Group and contained Asset deletion"
                        : "Asset Group deletion");
                return true;
            }
            finally
            {
                assetStatesGate.Release();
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
            await assetStatesGate.WaitAsync();
            try
            {
                var rollback = CloneConfiguration(configuration);
                UndoAction? undoAction;
                try
                {
                    undoAction = mutate();
                }
                catch
                {
                    RestoreConfigurationInPlace(configuration, rollback);
                    throw;
                }

                await CommitAssetGroupMutationAsync(
                    undoAction,
                    rollback,
                    requiresRuntimeReconcile,
                    operationName);
                return undoAction != null;
            }
            finally
            {
                assetStatesGate.Release();
            }
        }

        private async Task CommitAssetGroupMutationAsync(
            UndoAction? undoAction,
            Configuration rollback,
            bool requiresRuntimeReconcile,
            string operationName,
            bool useScopedUndoRollback = true)
        {
            if (undoAction == null)
            {
                return;
            }

            try
            {
                await SaveConfigurationImmediatelyAsync();
            }
            catch
            {
                if (!useScopedUndoRollback ||
                    !assetGroupService.TryUndo(configuration, undoAction, out _))
                {
                    RestoreConfigurationInPlace(configuration, rollback);
                }
                throw;
            }

            undoManager.RecordAction(undoAction);

            if (!requiresRuntimeReconcile)
            {
                return;
            }

            try
            {
                await UpdateAddonStatesAsync();
            }
            catch (Exception ex)
            {
                QueueRuntimeApplyOrRemember(operationName);
                errorHandler.HandleError(
                    ex,
                    $"{operationName} was saved; runtime reconciliation was queued",
                    ErrorSeverity.Warning);
            }
        }

    }
}
