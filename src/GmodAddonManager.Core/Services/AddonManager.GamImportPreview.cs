using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using GmodAddonManager.Core.Models;

namespace GmodAddonManager.Core.Services
{
    public partial class AddonManager
    {
        /// <summary>
        /// Reads and validates one portable .gam Asset without mutating the profile
        /// or Steam. Missing IDs are calculated only when GAM has a current,
        /// authoritative Workshop snapshot.
        /// </summary>
        public async Task<GamAssetImportPreview> PreviewGamAssetImportAsync(
            string path)
        {
            var document = await gamAssetFileService.ReadAsync(path);
            return BuildGamAssetImportPreview(document);
        }

        public async Task<GamAssetFileImportPreview> PreviewGamFileImportAsync(
            string path)
        {
            var content = await gamAssetFileService.ReadAnyAsync(path);
            if (content.Kind == GamAssetFileContentKind.SingleAsset)
            {
                var singlePreview = BuildGamAssetImportPreview(content.SingleAsset!);
                return new GamAssetFileImportPreview(
                    content,
                    singlePreview,
                    singlePreview.SubscriptionStatusKnown,
                    singlePreview.ReferencedAddonIds,
                    singlePreview.MissingSubscriptionAddonIds);
            }

            var bundle = content.Bundle!;
            var referencedIds = bundle.Assets
                .SelectMany(asset => asset.Membership.Kind == GamAssetDocumentMembershipKind.Fixed
                    ? asset.Membership.AddonIds
                    : asset.Membership.SnapshotAddonIds)
                .Where(IsWorkshopNumericId)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(id => id, StringComparer.Ordinal)
                .ToList();
            var fixedIds = bundle.Assets
                .Where(asset =>
                    asset.Membership.Kind == GamAssetDocumentMembershipKind.Fixed)
                .SelectMany(asset => asset.Membership.AddonIds)
                .Where(IsWorkshopNumericId)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(id => id, StringComparer.Ordinal)
                .ToList();
            var subscriptionStatusKnown = TryGetSubscribedAddonIdSet(
                "PreviewGamImport", out var subscribedIds);
            var missingIds = subscriptionStatusKnown
                ? fixedIds.Where(id => !subscribedIds.Contains(id)).ToList()
                : new List<string>();
            return new GamAssetFileImportPreview(
                content,
                singleAssetPreview: null,
                subscriptionStatusKnown,
                referencedIds,
                missingIds);
        }

        private GamAssetImportPreview BuildGamAssetImportPreview(
            GamAssetDocument document)
        {
            var isFixedMembership = document.Membership.Kind ==
                GamAssetDocumentMembershipKind.Fixed;
            var referencedIds = (isFixedMembership
                    ? document.Membership.AddonIds
                    : document.Membership.SnapshotAddonIds)
                .Where(IsWorkshopNumericId)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(id => id, StringComparer.Ordinal)
                .ToList();
            var subscriptionStatusKnown = TryGetSubscribedAddonIdSet(
                "PreviewGamImport", out var subscribedIds);
            // A Smart snapshot describes the exporting machine only. Preserve it
            // for an informational count, but never convert it into missing IDs or
            // actionable Workshop URLs on the importing machine.
            var missingIds = subscriptionStatusKnown && isFixedMembership
                ? referencedIds
                    .Where(id => !subscribedIds.Contains(id))
                    .ToList()
                : new List<string>();

            return new GamAssetImportPreview(
                document,
                BuildUniqueGamAssetName(document.Name),
                subscriptionStatusKnown,
                referencedIds,
                missingIds);
        }
    }
}
