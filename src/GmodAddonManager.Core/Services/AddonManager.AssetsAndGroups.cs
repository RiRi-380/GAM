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
            var previousIds = new HashSet<string>(
                configuration.Assets.Select(asset => asset.Id),
                StringComparer.Ordinal);
            CreateAsset(name);
            var created = configuration.Assets
                .Single(asset => !previousIds.Contains(asset.Id));
            var undoAction = undoManager.PeekLastAction();

            try
            {
                await SaveConfigurationImmediatelyAsync();
                return created;
            }
            catch
            {
                configuration.Assets.Remove(created);
                undoManager.RemoveAction(undoAction);
                throw;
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
            var rollback = CloneConfiguration(configuration);
            var group = assetGroupService.CreateGroup(
                configuration,
                NormalizeGamAssetName(name),
                parentGroupId,
                memberAssetIds,
                childGroupIds,
                out var undoAction);
            await CommitAssetGroupMutationAsync(
                undoAction,
                rollback,
                requiresRuntimeReconcile: false,
                "Asset Group creation");
            return group;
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

            var rollback = CloneConfiguration(configuration);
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

            var undoAction = assetGroupService.AddNewAsset(
                configuration,
                asset,
                groupId);
            var snapshot = asset.IsSmart ? GetWorkshopSnapshotFromCache() : null;
            SmartAssetReconciliationResult? reconciliation = null;
            if (snapshot?.IsAuthoritative == true)
            {
                RefreshClassificationMetadataForIds(snapshot.SubscribedIds);
                reconciliation = smartAssetReconciliationService.Reconcile(
                    configuration,
                    snapshot.SubscribedIds);
            }

            await CommitAssetGroupMutationAsync(
                undoAction,
                rollback,
                requiresRuntimeReconcile: false,
                "Asset creation inside an Asset Group");
            if (snapshot != null)
            {
                await ApplySavedSmartChangesAsync(snapshot, reconciliation, nameof(CreateAssetInGroupAsync));
            }
            return asset;
        }

        public Task ApplyAssetGroupStateAsync(string groupId, AddonState state) =>
            TryApplyAssetGroupStateAsync(groupId, state, expected: null);

        public async Task SetAssetGroupFavoriteAsync(
            string groupId,
            bool isFavorite)
        {
            var rollback = CloneConfiguration(configuration);
            var undoAction = assetGroupService.SetFavorite(
                configuration,
                AssetListEntryKind.Group,
                groupId,
                isFavorite);
            await CommitAssetGroupMutationAsync(
                undoAction,
                rollback,
                requiresRuntimeReconcile: false,
                "Asset Group favorite change");
        }

        public async Task SetAssetGroupMembersAsync(
            string groupId,
            IEnumerable<string>? memberAssetIds)
        {
            var rollback = CloneConfiguration(configuration);
            var undoAction = assetGroupService.SetGroupMembers(
                configuration,
                groupId,
                memberAssetIds);
            await CommitAssetGroupMutationAsync(
                undoAction,
                rollback,
                requiresRuntimeReconcile: false,
                "Asset Group membership change");
        }

        public async Task SetAssetGroupMembersAsync(
            string groupId,
            IEnumerable<string>? memberAssetIds,
            IEnumerable<string>? childGroupIds)
        {
            var rollback = CloneConfiguration(configuration);
            var undoAction = assetGroupService.SetGroupMembers(
                configuration,
                groupId,
                memberAssetIds,
                childGroupIds);
            await CommitAssetGroupMutationAsync(
                undoAction,
                rollback,
                requiresRuntimeReconcile: false,
                "Asset Group membership change");
        }

        public async Task MoveAssetToGroupAsync(
            string assetId,
            string? destinationGroupId)
        {
            var rollback = CloneConfiguration(configuration);
            var undoAction = assetGroupService.MoveAsset(
                configuration,
                assetId,
                destinationGroupId);
            await CommitAssetGroupMutationAsync(
                undoAction,
                rollback,
                requiresRuntimeReconcile: false,
                "Asset Group membership change");
        }

        public async Task MoveAssetGroupAsync(
            string groupId,
            string? destinationGroupId)
        {
            var rollback = CloneConfiguration(configuration);
            var undoAction = assetGroupService.MoveGroup(
                configuration,
                groupId,
                destinationGroupId);
            await CommitAssetGroupMutationAsync(
                undoAction,
                rollback,
                requiresRuntimeReconcile: false,
                "Nested Asset Group membership change");
        }

        public async Task SetMaxNestedGroupDepthAsync(int maxNestedDepth)
        {
            var rollback = CloneConfiguration(configuration);
            var undoAction = assetGroupService.SetMaxNestedGroupDepth(
                configuration,
                maxNestedDepth);
            await CommitAssetGroupMutationAsync(
                undoAction,
                rollback,
                requiresRuntimeReconcile: false,
                "Maximum nested Asset Group depth change");
        }

        public async Task<bool> UpdateAssetMemoAsync(
            string assetId,
            string? memo)
        {
            var rollback = CloneConfiguration(configuration);
            var undoAction = assetGroupService.SetAssetMemo(
                configuration,
                assetId,
                memo);
            await CommitAssetGroupMutationAsync(
                undoAction,
                rollback,
                requiresRuntimeReconcile: false,
                "Asset memo change");
            return undoAction != null;
        }

        public async Task<bool> UpdateAssetGroupMemoAsync(
            string groupId,
            string? memo)
        {
            var rollback = CloneConfiguration(configuration);
            var undoAction = assetGroupService.SetGroupMemo(
                configuration,
                groupId,
                memo);
            await CommitAssetGroupMutationAsync(
                undoAction,
                rollback,
                requiresRuntimeReconcile: false,
                "Asset Group memo change");
            return undoAction != null;
        }

        public async Task<bool> UpdateAssetGroupDetailsAsync(
            string groupId,
            string newName,
            string? memo,
            IEnumerable<string>? memberAssetIds,
            IEnumerable<string>? childGroupIds)
        {
            var rollback = CloneConfiguration(configuration);
            UndoAction? undoAction;
            try
            {
                undoAction = assetGroupService.UpdateGroupDetails(
                    configuration,
                    groupId,
                    newName,
                    memo,
                    memberAssetIds,
                    childGroupIds);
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
                "Asset Group details update");
            return undoAction != null;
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

            if (configuration.AssetGroups.All(group =>
                    !string.Equals(group.Id, groupId, StringComparison.Ordinal)))
            {
                return false;
            }

            var rollback = CloneConfiguration(configuration);
            var undoAction = assetGroupService.DeleteGroup(
                configuration,
                groupId,
                deleteMode);
            await CommitAssetGroupMutationAsync(
                undoAction,
                rollback,
                requiresRuntimeReconcile: undoAction.DeletedAssets?.Count > 0,
                deleteMode == AssetGroupDeleteMode.DeleteAssets
                    ? "Asset Group and contained Asset deletion"
                    : "Asset Group deletion");
            return true;
        }

        public async Task ReorderAssetListEntryAsync(
            AssetListEntryKind kind,
            string entryId,
            int targetIndex,
            string? parentGroupId = null)
        {
            var rollback = CloneConfiguration(configuration);
            var undoAction = assetGroupService.ReorderEntry(
                configuration,
                kind,
                entryId,
                targetIndex,
                parentGroupId);
            await CommitAssetGroupMutationAsync(
                undoAction,
                rollback,
                requiresRuntimeReconcile: false,
                "Asset list reorder");
        }

        private async Task CommitAssetGroupMutationAsync(
            UndoAction? undoAction,
            Configuration rollback,
            bool requiresRuntimeReconcile,
            string operationName)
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
                RestoreConfigurationInPlace(configuration, rollback);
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
