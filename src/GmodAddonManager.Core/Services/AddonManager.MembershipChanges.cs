using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using GmodAddonManager.Core.Models;

namespace GmodAddonManager.Core.Services
{
    public partial class AddonManager
    {
        private static void RecordImportUndoScope(
            UndoAction action,
            IEnumerable<Asset> assets,
            SteamWorkshopSnapshot snapshot,
            GamImportRuntimeImpact impact)
        {
            // A desired change can have zero runtime impact, e.g. an exclusion
            // of an already manually disabled ID. Preserve those external choices.
            var members = new HashSet<string>(assets.SelectMany(asset => asset.Addons), StringComparer.Ordinal);
            if (snapshot.IsAuthoritative)
                members.IntersectWith(snapshot.SubscribedIds);

            action.PreviousMembership = members.ToList();
            action.AffectedAddonIds = impact.Changes.Keys.Where(members.Contains).ToList();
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
        private HashSet<string> GetChangedMembershipTargetIds(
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
                return candidates;
            }

            candidates.IntersectWith(subscribedIds);
            if (candidates.Count == 0)
                return candidates;

            var before = BuildExpectedStatesForAssets(previous, candidates);
            var after = BuildExpectedStatesForAssets(configuration.Assets, candidates);
            candidates.RemoveWhere(id => !before.TryGetValue(id, out var oldValue) ||
                !after.TryGetValue(id, out var newValue) || oldValue == newValue);
            return candidates;
        }

        private async Task ApplySavedSmartChangesAsync(
            SteamWorkshopSnapshot snapshot,
            SmartAssetReconciliationResult? changes,
            string operationName)
        {
            if (changes?.MembershipChanged != true)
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
