using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GmodAddonManager.Core.Models;

namespace GmodAddonManager.Core.Services
{
    public partial class AddonManager
    {
        private readonly SemaphoreSlim assetStatesGate = new SemaphoreSlim(1, 1);

        public AssetStateChangePreview PreviewAssetStates(IReadOnlyDictionary<string, AddonState> states) =>
            BuildStateChangePreview(GetBatchTargets(states));

        public AssetStateChangePreview PreviewAllOff()
        {
            var targets = GetBatchTargets(GetAllOffStates(), allOff: true);
            return BuildAllOffPreview(targets, PreviewBatchRuntime(targets));
        }

        private static AssetStateChangePreview BuildAllOffPreview(Dictionary<Asset, AddonState> targets,
            GamImportRuntimeImpact impact)
        {
            return new AssetStateChangePreview(targets.Select(p => (p.Key.Id, p.Key.State, p.Value)),
                Array.Empty<(string, AddonState, AddonState)>(),
                impact.IsKnown ? impact.Changes.Where(p => p.Value).Select(p => p.Key) : null,
                impact.IsKnown ? impact.Changes.Where(p => !p.Value).Select(p => p.Key) : null);
        }

        public AssetStateChangePreview PreviewAssetGroupState(string groupId, AddonState state)
        {
            var (children, groups) = AssetGroupService.GetStateScope(configuration, groupId);
            return BuildStateChangePreview(children.ToDictionary(asset => asset, _ => state),
                groups.Select(group => (group.Id, group.DefaultChildState, state)));
        }

        private AssetStateChangePreview BuildStateChangePreview(
            Dictionary<Asset, AddonState> targets,
            IEnumerable<(string Id, AddonState Before, AddonState After)>? groupDefaults = null)
        {
            var assetChanges = targets.Select(pair => (pair.Key.Id, pair.Key.State, pair.Value));
            var groups = groupDefaults ?? Array.Empty<(string, AddonState, AddonState)>();
            var changed = targets.Where(pair => pair.Key.State != pair.Value).ToDictionary(pair => pair.Key, pair => pair.Value);
            if (changed.Count == 0)
                return new AssetStateChangePreview(assetChanges, groups, Array.Empty<string>(), Array.Empty<string>());

            if (!TryGetSubscribedAddonIdSet("PreviewAssetStates", out var subscriptions))
                return new AssetStateChangePreview(assetChanges, groups, null, null);

            if (changed.Keys.All(asset => asset.Id != SubscribeSystemAssetId))
                subscriptions.IntersectWith(changed.Keys.SelectMany(asset => asset.Addons));

            var projected = ProjectStates(changed);
            var before = BuildExpectedStatesForAssets(configuration.Assets, subscriptions);
            var after = BuildExpectedStatesForAssets(projected, subscriptions);
            return new AssetStateChangePreview(assetChanges, groups,
                after.Where(pair => pair.Value && !before[pair.Key]).Select(pair => pair.Key),
                after.Where(pair => !pair.Value && before[pair.Key]).Select(pair => pair.Key));
        }

        private List<Asset> ProjectStates(Dictionary<Asset, AddonState> targets)
        {
            // The resolver needs only identity, current membership and whole-asset state.
            return configuration.Assets.Select(asset => targets.TryGetValue(asset, out var target)
                ? new Asset { Id = asset.Id, Name = asset.Name, IsSystem = asset.IsSystem, Addons = asset.Addons, State = target }
                : asset).ToList();
        }

        private Dictionary<Asset, AddonState> GetBatchTargets(IReadOnlyDictionary<string, AddonState> states, bool allOff = false)
        {
            if (states == null) throw new ArgumentNullException(nameof(states));
            var targets = new Dictionary<Asset, AddonState>();
            foreach (var asset in configuration.Assets)
            {
                var protectedSystem = asset.IsSystem && asset.Id != SubscribeSystemAssetId &&
                    !(allOff && asset.Id == SystemAssetDefinitions.GmodDisabledId);
                if (protectedSystem || !states.TryGetValue(asset.Id, out var target))
                    continue;
                if (!Enum.IsDefined(typeof(AddonState), target))
                    throw new ArgumentOutOfRangeException(nameof(states), target, "Unknown asset state.");
                targets.Add(asset, target);
            }
            return targets;
        }

        private Dictionary<string, AddonState> GetAllOffStates() => configuration.Assets
            .Where(asset => asset.Id == SubscribeSystemAssetId ||
                (asset.State == AddonState.Enabled && (!asset.IsSystem || asset.Id == SystemAssetDefinitions.GmodDisabledId)))
            .ToDictionary(asset => asset.Id, _ => AddonState.Disabled, StringComparer.Ordinal);

        public Task ApplyAssetStatesAsync(IReadOnlyDictionary<string, AddonState> states, bool reconcileUnchanged = false) =>
            ApplyBatchAsync(() => states, null, UndoActionType.AssetStatesChanged, reconcileUnchanged);

        public Task<bool> TryApplyAssetStatesAsync(IReadOnlyDictionary<string, AddonState> states, AssetStateChangePreview? expected) =>
            ApplyBatchAsync(() => states, expected, UndoActionType.AssetStatesChanged, reconcileUnchanged: false);

        public Task<bool> TrySetAllOffAsync(AssetStateChangePreview? expected) =>
            ApplyBatchAsync(GetAllOffStates, expected, UndoActionType.AllOff, reconcileUnchanged: true);

        private async Task<bool> ApplyBatchAsync(
            Func<IReadOnlyDictionary<string, AddonState>> getStates,
            AssetStateChangePreview? expected,
            UndoActionType actionType,
            bool reconcileUnchanged,
            GamImportRuntimeImpact? expectedRuntime = null)
        {
            RequireNoActiveTrial();
            GamImportRuntimeImpact? approvedRuntime = null;
            var shouldReconcile = false;
            await assetStatesGate.WaitAsync();
            try
            {
                RequireNoActiveTrial();
                var hasApprovedRuntimeImpact = actionType == UndoActionType.AllOff
                    ? expected != null
                    : expectedRuntime != null;
                var targets = GetBatchTargets(getStates(), allOff: actionType == UndoActionType.AllOff);
                if (actionType == UndoActionType.AllOff)
                {
                    expectedRuntime = PreviewBatchRuntime(targets);
                    if (expected != null && !expected.Matches(BuildAllOffPreview(targets, expectedRuntime)))
                        return false;
                }
                else
                {
                    if (expected != null && !expected.Matches(BuildStateChangePreview(targets))) return false;
                    if (expectedRuntime != null &&
                        (!expectedRuntime.IsKnown || !expectedRuntime.Matches(PreviewBatchRuntime(targets))))
                        return false;
                }

                var changed = targets.Where(pair => pair.Key.State != pair.Value).ToList();
                if (changed.Count == 0)
                {
                    if (!reconcileUnchanged) return true;
                    var impact = expectedRuntime ?? PreviewBatchRuntime(targets);
                    if (!impact.IsKnown) return false;
                    if (impact.Changes.Count == 0) return true;
                    approvedRuntime = impact;
                    shouldReconcile = true;
                }
                else
                {
                    var previous = changed.ToDictionary(pair => pair.Key.Id, pair => pair.Key.State, StringComparer.Ordinal);
                    using var tx = BeginConfigurationTransaction();
                    foreach (var pair in changed) pair.Key.SetWholeState(pair.Value);
                    try
                    {
                        await SaveConfigurationFromTransactionAsync(tx);
                    }
                    catch
                    {
                        RollbackConfigurationTransaction(
                            tx,
                            nameof(ApplyBatchAsync),
                            () =>
                            {
                                foreach (var pair in changed) pair.Key.SetWholeState(previous[pair.Key.Id]);
                            });
                        throw;
                    }

                    undoManager.RecordAction(new UndoAction(actionType, actionType == UndoActionType.AllOff
                        ? "Turned all addon sources off" : "Changed asset states") { PreviousAssetStates = previous });

                    approvedRuntime = hasApprovedRuntimeImpact && expectedRuntime is { IsKnown: true }
                        ? expectedRuntime
                        : null;
                    shouldReconcile = true;
                }
            }
            finally
            {
                assetStatesGate.Release();
            }

            if (!shouldReconcile)
            {
                return true;
            }

            if (approvedRuntime != null)
            {
                var allowDeferral = !(reconcileUnchanged && actionType != UndoActionType.AllOff && expected == null);
                try
                {
                    var result = await UpdateAddonStatesWithResultAsync(
                        allowConflictSupersede: true,
                        approvedImportImpact: approvedRuntime,
                        allowDeferral: allowDeferral);
                    if (result.FailureCode == GamImportImpactChangedFailureCode)
                    {
                        errorHandler.HandleWarning(
                            "Asset states were saved, but confirmed runtime changes were skipped because the observed state changed.",
                            "ApplyAssetStatesAsync");
                        return false;
                    }

                    if (!result.Succeeded && result.FailureCode != "gmod_running_deferred")
                    {
                        errorHandler.HandleWarning(
                            "Asset states were saved, but confirmed runtime changes could not be applied.",
                            "ApplyAssetStatesAsync");
                        return false;
                    }

                    return true;
                }
                catch (Exception ex)
                {
                    errorHandler.HandleError(
                        ex,
                        "Asset states were saved, but applying confirmed runtime changes failed.",
                        ErrorSeverity.Warning);
                    return false;
                }
            }

            try
            {
                await UpdateAddonStatesAsync();
            }
            catch (Exception ex)
            {
                QueueRuntimeApplyOrRemember("ApplyAssetStatesAsync");
                errorHandler.HandleError(ex, "Asset states were saved; runtime reconciliation was queued", ErrorSeverity.Warning);
            }
            return true;
        }

        public async Task<bool> TryApplyAssetGroupStateAsync(string groupId, AddonState state, AssetStateChangePreview? expected)
        {
            RequireNoActiveTrial();
            UndoAction? action;
            await assetStatesGate.WaitAsync();
            try
            {
                RequireNoActiveTrial();
                if (expected != null && !expected.Matches(PreviewAssetGroupState(groupId, state))) return false;
                using var tx = BeginConfigurationTransaction();
                try
                {
                    action = assetGroupService.ApplyGroupState(configuration, groupId, state);
                }
                catch
                {
                    RollbackConfigurationTransaction(tx, "Asset Group state change");
                    throw;
                }
                await CommitAssetGroupMutationAsync(action, tx, "Asset Group state change");
            }
            finally
            {
                assetStatesGate.Release();
            }

            if (action != null)
            {
                await ReconcileRuntimeAfterMutationAsync("Asset Group state change");
            }
            return true;
        }
    }
}
