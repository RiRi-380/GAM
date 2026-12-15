using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using GmodAddonManager.Core.Models;

namespace GmodAddonManager.Core.Services
{
    public partial class AddonManager
    {
        private SubscriptionObservationResult ObserveSubscriptions(
            Configuration config, SteamWorkshopSnapshot snapshot)
        {
            var observation = subscriptionObservationService.Observe(config, snapshot);
            if (!observation.IsAuthoritative || !observation.Changed)
                return observation;

            // Save the destination in the same transaction as first-seen
            // history, before an invalid read, trial or restart can intervene.
            // First-seen history alone never authorizes a runtime write.
            lock (_saveLock)
            {
                var pending = config.PathState.PendingNewSubscriptionPaths;
                if (pending != null)
                {
                    foreach (var id in pending.Keys.ToList())
                    {
                        if (!config.SubscriptionFirstSeenAtUtc.ContainsKey(id))
                            pending.Remove(id);
                    }
                }
                var path = RuntimeStateStorePath;
                if (!string.IsNullOrWhiteSpace(path) && observation.NewlySubscribedIds.Count > 0)
                {
                    pending ??= new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var id in observation.NewlySubscribedIds)
                        pending[id] = path;
                }
                config.PathState.PendingNewSubscriptionPaths = pending?.Count > 0 ? pending : null;
            }
            return observation;
        }

        private void RecordImportUndoScope(
            UndoAction action,
            IEnumerable<Asset> assets,
            IReadOnlyList<Asset> previousAssets,
            SteamWorkshopSnapshot snapshot,
            GamImportRuntimeImpact impact)
        {
            var members = new HashSet<string>(assets.SelectMany(asset => asset.Addons), StringComparer.Ordinal);
            if (snapshot.IsAuthoritative)
                members.IntersectWith(snapshot.SubscribedIds);

            action.PreviousMembership = members.ToList();
            // A desired change with no actual change can be a manual OFF.
            // An unchanged desired state can instead mean an overlapping Smart
            // rule. Recheck its contribution at Undo, even for a zero-impact
            // import. Unknown or skipped runtime impacts remain config-only.
            if (impact.IsKnown)
            {
                var changed = GetChangedDesiredStates(previousAssets, members);
                members.RemoveWhere(id => changed.ContainsKey(id) && !impact.Changes.ContainsKey(id));
            }
            else
            {
                members.Clear();
            }
            action.AffectedAddonIds = members.ToList();
        }

        private static IReadOnlyList<Asset> GetUndoRuntimeAssets(
            IReadOnlyList<Asset> removed,
            UndoAction action)
        {
            if (action.PreviousMembership == null || action.AffectedAddonIds == null)
                return removed;

            // Members added through later Smart refreshes or subscriptions were
            // not covered by the original import and still need a delta check.
            var preserved = new HashSet<string>(action.PreviousMembership, StringComparer.Ordinal);
            preserved.ExceptWith(action.AffectedAddonIds);
            if (preserved.Count == 0)
                return removed;

            return removed.Select(asset => ProjectMembership(
                asset, asset.Addons.Where(id => !preserved.Contains(id)))).ToList();
        }

        private static Asset ProjectMembership(Asset asset, IEnumerable<string> members) =>
            new Asset
            {
                Id = asset.Id,
                Name = asset.Name,
                State = asset.State,
                IsSystem = asset.IsSystem,
                Addons = members.ToList()
            };

        // Evaluate just the changed memberships, using the same subscription set
        // and current GMod Disabled Addons on both sides of the comparison.
        private Dictionary<string, bool> GetChangedMembershipTargets(
            ISet<string> subscribedIds,
            SmartAssetReconciliationResult? smartChanges,
            IReadOnlyList<Asset>? removedAssets)
        {
            var candidates = new HashSet<string>(StringComparer.Ordinal);
            IReadOnlyList<Asset> previous;
            if (removedAssets != null)
            {
                candidates.UnionWith(removedAssets.SelectMany(asset => asset.Addons));
                previous = configuration.Assets.Concat(removedAssets).ToList();
            }
            else if (smartChanges?.MembershipChanged == true)
            {
                var changes = smartChanges.Assets
                    .Where(change => change.MembershipChanged)
                    .ToDictionary(change => change.AssetId, StringComparer.Ordinal);

                // The rule engine has already materialized membership. Reverse
                // its confirmed additions and removals only in the projection.
                previous = configuration.Assets.Select(asset =>
                {
                    if (!changes.TryGetValue(asset.Id, out var change))
                        return asset;

                    candidates.UnionWith(change.AddedAddonIds);
                    candidates.UnionWith(change.RemovedAddonIds);
                    return ProjectMembership(asset,
                        asset.Addons.Except(change.AddedAddonIds, StringComparer.Ordinal)
                            .Concat(change.RemovedAddonIds));
                }).ToList();
            }
            else
            {
                return new Dictionary<string, bool>(StringComparer.Ordinal);
            }

            candidates.IntersectWith(subscribedIds);
            return GetChangedDesiredStates(previous, candidates);
        }

        private Dictionary<string, bool> GetChangedDesiredStates(
            IReadOnlyList<Asset> previous, ISet<string> candidates)
        {
            if (candidates.Count == 0)
                return new Dictionary<string, bool>(StringComparer.Ordinal);
            var before = BuildExpectedStatesForAssets(previous, candidates);
            var after = BuildExpectedStatesForAssets(configuration.Assets, candidates);
            return after.Where(pair => before.TryGetValue(pair.Key, out var oldValue) &&
                    oldValue != pair.Value)
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        }

        private void MergeUnappliedMembershipTargets(
            ISet<string> subscribedIds,
            Dictionary<string, bool> targets,
            IReadOnlyDictionary<string, bool>? priorObservation,
            out bool hasFreshChanges)
        {
            hasFreshChanges = targets.Count > 0;
            var retry = configuration.PathState.PendingMembershipApply;
            if (retry?.TargetStates == null ||
                !PendingChangeManager.TargetsInstall(retry.StateStorePath, RuntimeStateStorePath) ||
                retry.LastGamAppliedRuntimeAtUtc != configuration.LastGamAppliedRuntimeAtUtc)
                return;

            // Only the current desired state may be written. A newer explicit
            // apply, a reversed delta, an unsubscribe, or an already satisfied
            // target must not replay the old request over a later manual edit.
            var candidates = new HashSet<string>(StringComparer.Ordinal);
            var sameObservationPath = string.Equals(retry.StateStorePath,
                configuration.LastObservedGmodStateStorePath, StringComparison.OrdinalIgnoreCase);
            foreach (var pair in retry.TargetStates)
            {
                var id = pair.Key;
                // A read-only refresh may have observed success immediately
                // before this observation picked up a subsequent manual edit.
                if (!subscribedIds.Contains(id) ||
                    (priorObservation != null && priorObservation.TryGetValue(id, out var prior) && prior == pair.Value))
                    continue;

                if (targets.TryGetValue(id, out var fresh) && fresh != pair.Value)
                {
                    // Two opposite membership changes before either was applied
                    // have zero net contribution.
                    targets.Remove(id);
                    continue;
                }
                if (sameObservationPath &&
                    configuration.LastObservedGmodAddonStates.TryGetValue(id, out var actual) &&
                    actual == pair.Value)
                    continue;

                candidates.Add(id);
            }

            // Only a new, uncancelled delta can request the usual exit-time
            // full apply. Outstanding IDs alone always keep their narrow scope.
            hasFreshChanges = targets.Count > 0;
            if (candidates.Count == 0)
                return;

            foreach (var pair in BuildExpectedStatesForAssets(GetCommittedAssetsSnapshotForRuntime(), candidates))
            {
                if (pair.Value == retry.TargetStates[pair.Key])
                    targets[pair.Key] = pair.Value;
            }
        }

        private async Task SetMembershipRetryAsync(Dictionary<string, bool>? targets)
        {
            PendingMembershipApply? prior;
            var path = RuntimeStateStorePath;
            lock (_saveLock)
            {
                prior = configuration.PathState.PendingMembershipApply;
                if (prior != null && !PendingChangeManager.TargetsInstall(prior.StateStorePath, path))
                    return;

                if (targets == null || targets.Count == 0 || string.IsNullOrWhiteSpace(path))
                {
                    if (prior == null)
                        return;
                    configuration.PathState.PendingMembershipApply = null;
                }
                else
                {
                    if (prior?.TargetStates != null &&
                        prior.LastGamAppliedRuntimeAtUtc == configuration.LastGamAppliedRuntimeAtUtc &&
                        prior.TargetStates.Count == targets.Count &&
                        targets.All(pair => prior.TargetStates.TryGetValue(pair.Key, out var value) && value == pair.Value))
                        return;

                    configuration.PathState.PendingMembershipApply = new PendingMembershipApply
                    {
                        StateStorePath = path,
                        LastGamAppliedRuntimeAtUtc = configuration.LastGamAppliedRuntimeAtUtc,
                        TargetStates = targets
                    };
                }
            }

            try
            {
                await SaveConfigurationImmediatelyAsync();
            }
            catch
            {
                lock (_saveLock)
                {
                    configuration.PathState.PendingMembershipApply = prior;
                }
                throw;
            }
        }

        private async Task ApplySavedSmartChangesAsync(
            SteamWorkshopSnapshot snapshot,
            SmartAssetReconciliationResult? changes,
            string operationName)
        {
            if (changes?.MembershipChanged != true && configuration.PathState.PendingMembershipApply == null)
                return;

            try
            {
                await ApplyMembershipChangesAsync(snapshot, operationName, changes);
            }
            catch (Exception ex)
            {
                errorHandler.HandleError(
                    ex,
                    "Smart Asset membership was saved, but its runtime changes could not be applied.",
                    ErrorSeverity.Warning);
            }
        }
    }
}
