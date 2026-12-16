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
        /// Exports exactly one non-system Asset. Smart membership is exported as a
        /// rule plus an informational snapshot; Steam and local paths are never
        /// touched or serialized.
        /// </summary>
        public async Task ExportAssetToGamFileAsync(
            string assetId,
            string path,
            bool includeImage)
        {
            await ExportAssetToGamFileAsync(
                assetId,
                path,
                includeImage,
                includeMemo: false);
        }

        public async Task ExportAssetToGamFileAsync(
            string assetId,
            string path,
            bool includeImage,
            bool includeMemo)
        {
            if (string.IsNullOrWhiteSpace(assetId))
            {
                throw new ArgumentException("Asset ID cannot be empty.", nameof(assetId));
            }

            var asset = configuration.Assets.FirstOrDefault(candidate =>
                string.Equals(candidate.Id, assetId, StringComparison.Ordinal) &&
                !candidate.IsSystem);
            if (asset == null)
            {
                throw new InvalidOperationException(
                    $"Custom Asset not found: {assetId}");
            }

            var document = await BuildPortableAssetDocumentAsync(
                asset,
                includeImage,
                includeMemo);
            await gamAssetFileService.WriteAsync(path, document, overwrite: true);
        }

        private async Task<GamAssetDocument> BuildPortableAssetDocumentAsync(
            Asset asset,
            bool includeImage,
            bool includeMemo)
        {
            var membership = BuildPortableMembership(asset);
            var imageBytes = includeImage
                ? await ReadPortableImageAsync(
                    ResolveAssetImagePath(asset),
                    "Asset")
                : null;
            return new GamAssetDocument(
                asset.Name,
                ToGamAssetDocumentState(asset.State),
                membership,
                imageBytes,
                memo: includeMemo ? asset.Memo : null);
        }

        private static GamAssetDocumentMembership BuildPortableMembership(Asset asset)
        {
            if (!asset.IsSmart)
            {
                var unsupportedCount = asset.Addons.Count(id =>
                    !IsWorkshopNumericId(id));
                if (unsupportedCount != 0)
                {
                    throw new GamAssetDocumentException(
                        $"The Asset contains {unsupportedCount} non-Workshop reference(s) that .gam cannot represent.");
                }
                return GamAssetDocumentMembership.Fixed(
                    asset.Addons
                        .Distinct(StringComparer.Ordinal)
                        .OrderBy(id => id, StringComparer.Ordinal));
            }

            if (!AddonClassificationService.TryNormalizeRule(
                    asset.MembershipRule,
                    out var normalizedRule,
                    out var ruleError))
            {
                throw new GamAssetDocumentException(
                    $"The Smart Asset rule cannot be exported: {ruleError}");
            }

            var documentRuleKind = normalizedRule.Kind switch
            {
                AssetMembershipRuleKind.Type => GamAssetDocumentRuleKind.Type,
                AssetMembershipRuleKind.Tag => GamAssetDocumentRuleKind.Tag,
                _ => throw new GamAssetDocumentException(
                    "The Smart Asset rule kind cannot be exported.")
            };
            return GamAssetDocumentMembership.Smart(
                new GamAssetDocumentRule(documentRuleKind, normalizedRule.Value),
                asset.Addons
                    .Where(IsWorkshopNumericId)
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(id => id, StringComparer.Ordinal));
        }

        private static async Task<byte[]?> ReadPortableImageAsync(
            string? imagePath,
            string entityKind)
        {
            if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
            {
                return null;
            }

            var imageFile = new FileInfo(imagePath);
            if (imageFile.Length > GamAssetDocumentImageNormalizer.MaximumInputBytes)
            {
                throw new GamAssetDocumentException(
                    $"The {entityKind} image is too large to include in a .gam file.");
            }
            return await File.ReadAllBytesAsync(imagePath);
        }

        public Task ExportGamSelectionAsync(
            IEnumerable<string>? assetIds,
            IEnumerable<string>? groupIds,
            string path,
            bool includeImages)
        {
            return ExportGamSelectionAsync(
                assetIds,
                groupIds,
                path,
                includeImages,
                includeMemos: false);
        }

        public async Task ExportGamSelectionAsync(
            IEnumerable<string>? assetIds,
            IEnumerable<string>? groupIds,
            string path,
            bool includeImages,
            bool includeMemos)
        {
            var requestedAssetIds = new HashSet<string>(
                (assetIds ?? Array.Empty<string>())
                    .Where(id => !string.IsNullOrWhiteSpace(id))
                    .Select(id => id.Trim()),
                StringComparer.Ordinal);
            var requestedGroupIds = new HashSet<string>(
                (groupIds ?? Array.Empty<string>())
                    .Where(id => !string.IsNullOrWhiteSpace(id))
                    .Select(id => id.Trim()),
                StringComparer.Ordinal);
            if (requestedAssetIds.Count == 0 && requestedGroupIds.Count == 0)
            {
                throw new ArgumentException("At least one Asset or Asset Group must be selected.");
            }

            var selectedAssets = configuration.Assets
                .Where(asset => requestedAssetIds.Contains(asset.Id))
                .ToList();
            if (selectedAssets.Count != requestedAssetIds.Count ||
                selectedAssets.Any(asset => asset.IsSystem))
            {
                throw new InvalidOperationException(
                    "The share selection contains a missing or system Asset.");
            }
            var selectedGroups = configuration.AssetGroups
                .Where(group => requestedGroupIds.Contains(group.Id))
                .ToList();
            if (selectedGroups.Count != requestedGroupIds.Count)
            {
                throw new InvalidOperationException(
                    "The share selection contains a missing Asset Group.");
            }

            if (selectedGroups.Count == 0 && selectedAssets.Count == 1)
            {
                await ExportAssetToGamFileAsync(
                    selectedAssets[0].Id,
                    path,
                    includeImages,
                    includeMemos);
                return;
            }

            var groupsById = configuration.AssetGroups.ToDictionary(
                group => group.Id,
                StringComparer.Ordinal);
            var rootSelectedGroups = selectedGroups
                .Where(group => !HasRequestedGroupAncestor(
                    group,
                    requestedGroupIds,
                    groupsById))
                .ToList();
            var includedGroupIds = ExpandGamExportGroupIds(
                rootSelectedGroups.Select(group => group.Id),
                configuration.AssetGroups);
            var looseSelectedAssets = selectedAssets
                .Where(asset => string.IsNullOrWhiteSpace(asset.ParentGroupId) ||
                                !includedGroupIds.Contains(asset.ParentGroupId))
                .ToList();
            var rootEntries = OrderGamExportEntries(
                looseSelectedAssets,
                rootSelectedGroups);

            var orderedAssets = new List<Asset>();
            var orderedGroups = new List<AssetGroup>();
            var includedAssetIds = new HashSet<string>(StringComparer.Ordinal);
            var visitedGroupIds = new HashSet<string>(StringComparer.Ordinal);

            void CollectEntry(GamExportEntry entry)
            {
                if (entry.Asset != null)
                {
                    if (includedAssetIds.Add(entry.Asset.Id))
                    {
                        orderedAssets.Add(entry.Asset);
                    }
                    return;
                }

                var group = entry.Group!;
                if (!visitedGroupIds.Add(group.Id))
                {
                    return;
                }
                orderedGroups.Add(group);
                foreach (var child in OrderGamExportEntries(
                             configuration.Assets.Where(asset =>
                                 !asset.IsSystem &&
                                 string.Equals(
                                     asset.ParentGroupId,
                                     group.Id,
                                     StringComparison.Ordinal)),
                             configuration.AssetGroups.Where(candidate =>
                                 string.Equals(
                                     candidate.ParentGroupId,
                                     group.Id,
                                     StringComparison.Ordinal))))
                {
                    CollectEntry(child);
                }
            }

            foreach (var entry in rootEntries)
            {
                CollectEntry(entry);
            }

            var localAssetIds = orderedAssets
                .Select((asset, index) => new
                {
                    asset.Id,
                    LocalId = $"asset-{index + 1}"
                })
                .ToDictionary(item => item.Id, item => item.LocalId, StringComparer.Ordinal);
            var localGroupIds = orderedGroups
                .Select((group, index) => new
                {
                    group.Id,
                    LocalId = $"group-{index + 1}"
                })
                .ToDictionary(item => item.Id, item => item.LocalId, StringComparer.Ordinal);
            var bundleAssets = new List<GamAssetBundleAsset>(orderedAssets.Count);
            foreach (var asset in orderedAssets)
            {
                var imageBytes = includeImages
                    ? await ReadPortableImageAsync(
                        ResolveAssetImagePath(asset),
                        "Asset")
                    : null;
                bundleAssets.Add(new GamAssetBundleAsset(
                    localAssetIds[asset.Id],
                    asset.Name,
                    ToGamAssetDocumentState(asset.State),
                    BuildPortableMembership(asset),
                    imageBytes,
                    memo: includeMemos ? asset.Memo : null));
            }

            var bundleGroups = new List<GamAssetBundleGroup>(orderedGroups.Count);
            foreach (var group in orderedGroups)
            {
                var children = OrderGamExportEntries(
                        configuration.Assets.Where(asset =>
                            !asset.IsSystem &&
                            string.Equals(asset.ParentGroupId, group.Id, StringComparison.Ordinal)),
                        configuration.AssetGroups.Where(candidate =>
                            string.Equals(candidate.ParentGroupId, group.Id, StringComparison.Ordinal)))
                    .Select(entry => ToGamBundleReference(
                        entry,
                        localAssetIds,
                        localGroupIds))
                    .ToList();
                var imageBytes = includeImages
                    ? await ReadPortableImageAsync(
                        ResolveAssetGroupImagePath(group),
                        "Asset Group")
                    : null;
                bundleGroups.Add(new GamAssetBundleGroup(
                    localGroupIds[group.Id],
                    group.Name,
                    ToGamAssetDocumentState(group.DefaultChildState),
                    children,
                    imageBytes,
                    memo: includeMemos ? group.Memo : null));
            }

            var rootChildren = rootEntries
                .Select(entry => ToGamBundleReference(
                    entry,
                    localAssetIds,
                    localGroupIds))
                .ToList();

            await gamAssetFileService.WriteBundleAsync(
                path,
                new GamAssetBundleDocument(bundleAssets, bundleGroups, rootChildren),
                overwrite: true);
        }

        private static bool HasRequestedGroupAncestor(
            AssetGroup group,
            ISet<string> requestedGroupIds,
            IReadOnlyDictionary<string, AssetGroup> groupsById)
        {
            var visited = new HashSet<string>(StringComparer.Ordinal);
            var parentId = group.ParentGroupId;
            while (!string.IsNullOrWhiteSpace(parentId) && visited.Add(parentId))
            {
                if (requestedGroupIds.Contains(parentId))
                {
                    return true;
                }
                parentId = groupsById.TryGetValue(parentId, out var parent)
                    ? parent.ParentGroupId
                    : null;
            }
            return false;
        }

        private static HashSet<string> ExpandGamExportGroupIds(
            IEnumerable<string> rootGroupIds,
            IEnumerable<AssetGroup> groups)
        {
            var children = groups
                .Where(group => !string.IsNullOrWhiteSpace(group.ParentGroupId))
                .GroupBy(group => group.ParentGroupId!, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.Ordinal);
            var result = new HashSet<string>(StringComparer.Ordinal);
            var pending = new Stack<string>(rootGroupIds.Reverse());
            while (pending.Count > 0)
            {
                var currentId = pending.Pop();
                if (!result.Add(currentId) || !children.TryGetValue(currentId, out var direct))
                {
                    continue;
                }
                for (var index = direct.Count - 1; index >= 0; index--)
                {
                    pending.Push(direct[index].Id);
                }
            }
            return result;
        }

        private static IReadOnlyList<GamExportEntry> OrderGamExportEntries(
            IEnumerable<Asset> assets,
            IEnumerable<AssetGroup> groups)
        {
            return assets.Select(asset => new GamExportEntry(asset))
                .Concat(groups.Select(group => new GamExportEntry(group)))
                .OrderBy(entry => entry.IsFavorite ? 0 : 1)
                .ThenBy(entry => entry.SortOrder < 0 ? int.MaxValue : entry.SortOrder)
                .ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(entry => entry.Kind)
                .ThenBy(entry => entry.Id, StringComparer.Ordinal)
                .ToList();
        }

        private static GamAssetBundleEntryReference ToGamBundleReference(
            GamExportEntry entry,
            IReadOnlyDictionary<string, string> localAssetIds,
            IReadOnlyDictionary<string, string> localGroupIds)
        {
            return entry.Asset != null
                ? GamAssetBundleEntryReference.Asset(localAssetIds[entry.Asset.Id])
                : GamAssetBundleEntryReference.Group(localGroupIds[entry.Group!.Id]);
        }

        private sealed class GamExportEntry
        {
            public GamExportEntry(Asset asset)
            {
                Asset = asset;
                Kind = AssetListEntryKind.Asset;
            }

            public GamExportEntry(AssetGroup group)
            {
                Group = group;
                Kind = AssetListEntryKind.Group;
            }

            public Asset? Asset { get; }
            public AssetGroup? Group { get; }
            public AssetListEntryKind Kind { get; }
            public string Id => Asset?.Id ?? Group!.Id;
            public string Name => Asset?.Name ?? Group!.Name;
            public bool IsFavorite => Asset?.IsFavorite ?? Group!.IsFavorite;
            public int SortOrder => Asset?.SortOrder ?? Group!.SortOrder;
        }

        /// <summary>
        /// Imports a previously previewed document as a new Asset identity. This
        /// operation never subscribes to or unsubscribes from Steam Workshop.
        /// </summary>
        public async Task<Asset> ImportGamAssetAsync(
            GamAssetImportPreview preview,
            string assetName)
        {
            RequireNoActiveTrial();
            var result = await ImportGamAssetAsync(preview, assetName, confirmedImpact: null);
            return result.Asset;
        }

        private async Task<(Asset Asset, bool RuntimeApplySkipped)> ImportGamAssetAsync(
            GamAssetImportPreview preview,
            string assetName,
            GamImportRuntimeImpact? confirmedImpact)
        {
            if (preview == null)
            {
                throw new ArgumentNullException(nameof(preview));
            }

            var normalizedName = NormalizeGamAssetName(assetName);
            // Re-validate programmatically constructed previews at the mutation boundary.
            var document = GamAssetDocumentCodec.Deserialize(
                GamAssetDocumentCodec.Serialize(preview.Document));

            Asset asset;
            UndoAction undoAction;
            List<string>? plannedUndoAddonIds = null;
            GamImportRuntimeImpact impact;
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
                var rollbackConfiguration = tx.RollbackSnapshot;
                asset = CreateImportedAsset(normalizedName, document.State, document.Membership, document.Memo);
                asset.SortOrder = GetNextRootNormalSortOrder();
                var snapshot = GetWorkshopSnapshotFromCache();

                string? importedImagePath = null;
                try
                {
                    configuration.Assets.Add(asset);
                    AddMissingGamImportMetadata(asset);

                    ReconcileImportedSmartAssets(configuration, new[] { asset }, snapshot);
                    impact = CompareGamImportRuntimeImpact(
                        rollbackConfiguration.Assets, configuration.Assets, snapshot);
                    VerifyGamImportApproval(confirmedImpact, impact);

                    var documentImage = document.ImageBytes;
                    if (documentImage != null)
                    {
                        importedImagePath = WriteImportedAssetImage(asset, documentImage);
                    }

                    undoAction = new UndoAction(
                        UndoActionType.AssetCreated,
                        $"Imported Asset '{asset.Name}' from .gam")
                    {
                        AssetId = asset.Id,
                        AssetName = asset.Name
                    };
                    RecordImportUndoScope(undoAction, new[] { asset }, rollbackConfiguration.Assets, snapshot, impact);
                    if (impact.IsKnown && impact.Changes.Count > 0)
                    {
                        // Reserve the Undo slot at commit time in pending state so history order
                        // and ResetManagerAsync clears are respected, while preventing premature
                        // consumption with an empty AffectedAddonIds scope during runtime apply.
                        plannedUndoAddonIds = undoAction.AffectedAddonIds?.ToList() ?? new List<string>();
                        undoAction.AffectedAddonIds = new List<string>();
                        undoAction.IsPendingRuntimeCommit = true;
                    }
                    await SaveConfigurationFromTransactionAsync(tx);
                }
                catch
                {
                    RollbackConfigurationTransaction(tx, nameof(ImportGamAssetAsync));
                    TryDeleteImportedAssetImage(importedImagePath);
                    throw;
                }

                undoManager.RecordAction(undoAction);
            }
            finally
            {
                assetStatesGate.Release();
            }

            var runtimeOutcome = (RuntimeApplySucceeded: true, RuntimeEffectPossible: false);
            try
            {
                runtimeOutcome = await ApplyGamImportRuntimeImpactAsync(impact);
            }
            finally
            {
                if (plannedUndoAddonIds != null && undoAction != null)
                {
                    await assetStatesGate.WaitAsync().ConfigureAwait(false);
                    try
                    {
                        if (undoManager.ContainsAction(undoAction))
                        {
                            if (runtimeOutcome.RuntimeEffectPossible)
                            {
                                undoAction.AffectedAddonIds = plannedUndoAddonIds;
                            }
                            undoAction.IsPendingRuntimeCommit = false;
                        }
                    }
                    finally
                    {
                        assetStatesGate.Release();
                    }
                }
            }
            var runtimeApplySkipped = !runtimeOutcome.RuntimeApplySucceeded;
            return (asset, runtimeApplySkipped);
        }

        public Task<GamAssetImportResult> ImportGamFileAsync(
            GamAssetFileImportPreview preview,
            string? singleAssetName = null)
        {
            RequireNoActiveTrial();
            return ImportGamFileAsync(preview, singleAssetName, confirmedImpact: null);
        }

        public async Task<GamAssetImportResult> ImportGamFileAsync(
            GamAssetFileImportPreview preview,
            string? singleAssetName,
            GamImportRuntimeImpact? confirmedImpact)
        {
            RequireNoActiveTrial();
            if (preview == null)
            {
                throw new ArgumentNullException(nameof(preview));
            }

            if (!preview.IsBundle)
            {
                var singlePreview = preview.SingleAssetPreview!;
                var imported = await ImportGamAssetAsync(
                    singlePreview,
                    string.IsNullOrWhiteSpace(singleAssetName)
                        ? singlePreview.SuggestedAssetName
                        : singleAssetName,
                    confirmedImpact);
                return new GamAssetImportResult(
                    new[] { imported.Asset },
                    Array.Empty<AssetGroup>(),
                    isBundle: false,
                    runtimeApplySkipped: imported.RuntimeApplySkipped);
            }

            return await ImportGamBundleAsync(preview.Content.Bundle!, confirmedImpact);
        }

        private async Task<GamAssetImportResult> ImportGamBundleAsync(
            GamAssetBundleDocument sourceBundle,
            GamImportRuntimeImpact? confirmedImpact)
        {
            var bundle = await Task.Run(() =>
                GamAssetBundleCodec.ValidateAndNormalize(sourceBundle));

            var importedAssets = new List<Asset>(bundle.Assets.Count);
            var importedGroups = new List<AssetGroup>(bundle.Groups.Count);
            UndoAction? undoAction = null;
            List<string>? plannedUndoAddonIds = null;
            GamImportRuntimeImpact impact;
            await assetStatesGate.WaitAsync();
            try
            {
                RequireNoActiveTrial();
                using var tx = BeginConfigurationTransaction();
                var rollbackConfiguration = tx.RollbackSnapshot;
            var usedNames = new HashSet<string>(
                configuration.Assets.Select(asset => asset.Name)
                    .Concat(configuration.AssetGroups.Select(group => group.Name)),
                StringComparer.OrdinalIgnoreCase);
            var usedIds = new HashSet<string>(
                configuration.Assets.Select(asset => asset.Id)
                    .Concat(configuration.AssetGroups.Select(group => group.Id)),
                StringComparer.Ordinal);
            var assetsByLocalId = new Dictionary<string, Asset>(StringComparer.Ordinal);
            foreach (var portableAsset in bundle.Assets)
            {
                var asset = CreateImportedAsset(
                    BuildUniqueGamImportName(portableAsset.Name, usedNames),
                    portableAsset.State,
                    portableAsset.Membership,
                    portableAsset.Memo);
                while (!usedIds.Add(asset.Id))
                {
                    asset.Id = Guid.NewGuid().ToString();
                }
                assetsByLocalId.Add(portableAsset.LocalId, asset);
                importedAssets.Add(asset);
            }

            var groupPairs = new List<(GamAssetBundleGroup Portable, AssetGroup Model)>();
            foreach (var portableGroup in bundle.Groups)
            {
                var group = new AssetGroup(
                    BuildUniqueGamImportName(portableGroup.Name, usedNames))
                {
                    DefaultChildState = FromGamAssetDocumentState(
                        portableGroup.DefaultChildState),
                    Memo = portableGroup.Memo ?? string.Empty,
                    IsFavorite = false
                };
                while (!usedIds.Add(group.Id))
                {
                    group.Id = Guid.NewGuid().ToString();
                }
                importedGroups.Add(group);
                groupPairs.Add((portableGroup, group));
            }

            var groupsByLocalId = groupPairs.ToDictionary(
                pair => pair.Portable.LocalId,
                pair => pair.Model,
                StringComparer.Ordinal);
            var nextRootOrder = GetNextRootNormalSortOrder();
            var rootOrder = nextRootOrder;
            foreach (var rootChild in bundle.RootChildren)
            {
                AssignImportedBundleEntry(
                    rootChild,
                    parentGroupId: null,
                    rootOrder++,
                    assetsByLocalId,
                    groupsByLocalId);
            }
            foreach (var pair in groupPairs)
            {
                var childOrder = 0;
                foreach (var child in pair.Portable.Children)
                {
                    AssignImportedBundleEntry(
                        child,
                        pair.Model.Id,
                        childOrder++,
                        assetsByLocalId,
                        groupsByLocalId);
                }
            }
            var requiredNestedDepth = GetRequiredGamBundleDepth(bundle);
            var previousMaxNestedDepth = configuration.MaxNestedGroupDepth;

            var importedImagePaths = new List<string>();
            var snapshot = GetWorkshopSnapshotFromCache();
            try
            {
                if (requiredNestedDepth > configuration.MaxNestedGroupDepth)
                {
                    configuration.MaxNestedGroupDepth = requiredNestedDepth;
                }
                configuration.AssetGroups.AddRange(importedGroups);
                configuration.Assets.AddRange(importedAssets);
                foreach (var asset in importedAssets)
                {
                    AddMissingGamImportMetadata(asset);
                }

                ReconcileImportedSmartAssets(configuration, importedAssets, snapshot);
                impact = CompareGamImportRuntimeImpact(
                    rollbackConfiguration.Assets, configuration.Assets, snapshot);
                VerifyGamImportApproval(confirmedImpact, impact);

                foreach (var portableAsset in bundle.Assets)
                {
                    var image = portableAsset.ImageBytes;
                    if (image == null)
                    {
                        continue;
                    }
                    importedImagePaths.Add(WriteImportedAssetImage(
                        assetsByLocalId[portableAsset.LocalId],
                        image));
                }
                foreach (var pair in groupPairs)
                {
                    var image = pair.Portable.ImageBytes;
                    if (image == null)
                    {
                        continue;
                    }
                    importedImagePaths.Add(WriteImportedAssetGroupImage(
                        pair.Model,
                        image));
                }

                undoAction = new UndoAction(
                    UndoActionType.GamBundleImported,
                    $"Imported {importedAssets.Count} Assets and {importedGroups.Count} Asset Groups from .gam")
                {
                    AffectedAssetIds = importedAssets.Select(asset => asset.Id).ToList(),
                    AffectedGroupIds = importedGroups.Select(group => group.Id).ToList(),
                    PreviousMaxNestedGroupDepth =
                        requiredNestedDepth > previousMaxNestedDepth
                            ? previousMaxNestedDepth
                            : null
                };
                RecordImportUndoScope(undoAction, importedAssets, rollbackConfiguration.Assets, snapshot, impact);
                if (impact.IsKnown && impact.Changes.Count > 0)
                {
                    // Reserve the Undo slot at commit time in pending state so history order
                    // and ResetManagerAsync clears are respected, while preventing premature
                    // consumption with an empty AffectedAddonIds scope during runtime apply.
                    plannedUndoAddonIds = undoAction.AffectedAddonIds?.ToList() ?? new List<string>();
                    undoAction.AffectedAddonIds = new List<string>();
                    undoAction.IsPendingRuntimeCommit = true;
                }
                await SaveConfigurationFromTransactionAsync(tx);
            }
            catch
            {
                RollbackConfigurationTransaction(tx, nameof(ImportGamBundleAsync));
                foreach (var imagePath in importedImagePaths)
                {
                    TryDeleteImportedAssetImage(imagePath);
                }
                throw;
            }

                undoManager.RecordAction(undoAction);
            }
            finally
            {
                assetStatesGate.Release();
            }

            var runtimeOutcome = (RuntimeApplySucceeded: true, RuntimeEffectPossible: false);
            try
            {
                runtimeOutcome = await ApplyGamImportRuntimeImpactAsync(impact);
            }
            finally
            {
                if (plannedUndoAddonIds != null && undoAction != null)
                {
                    await assetStatesGate.WaitAsync().ConfigureAwait(false);
                    try
                    {
                        if (undoManager.ContainsAction(undoAction))
                        {
                            if (runtimeOutcome.RuntimeEffectPossible)
                            {
                                undoAction.AffectedAddonIds = plannedUndoAddonIds;
                            }
                            undoAction.IsPendingRuntimeCommit = false;
                        }
                    }
                    finally
                    {
                        assetStatesGate.Release();
                    }
                }
            }
            var runtimeApplySkipped = !runtimeOutcome.RuntimeApplySucceeded;

            return new GamAssetImportResult(
                importedAssets,
                importedGroups,
                isBundle: true,
                runtimeApplySkipped: runtimeApplySkipped);
        }

        private static void AssignImportedBundleEntry(
            GamAssetBundleEntryReference entry,
            string? parentGroupId,
            int sortOrder,
            IReadOnlyDictionary<string, Asset> assetsByLocalId,
            IReadOnlyDictionary<string, AssetGroup> groupsByLocalId)
        {
            if (entry.Kind == GamAssetBundleEntryKind.Asset)
            {
                var asset = assetsByLocalId[entry.LocalId];
                asset.ParentGroupId = parentGroupId;
                asset.IsFavorite = false;
                asset.SortOrder = sortOrder;
                return;
            }

            var group = groupsByLocalId[entry.LocalId];
            group.ParentGroupId = parentGroupId;
            group.IsFavorite = false;
            group.SortOrder = sortOrder;
        }

        private static int GetRequiredGamBundleDepth(GamAssetBundleDocument bundle)
        {
            if (bundle.Groups.Count == 0)
            {
                return 0;
            }

            var groupsByLocalId = bundle.Groups.ToDictionary(
                group => group.LocalId,
                StringComparer.Ordinal);
            var maximum = 0;
            var visited = new HashSet<string>(StringComparer.Ordinal);

            void Visit(GamAssetBundleEntryReference entry, int groupDepth)
            {
                if (entry.Kind != GamAssetBundleEntryKind.Group)
                {
                    return;
                }

                maximum = Math.Max(maximum, groupDepth);
                if (!visited.Add(entry.LocalId))
                {
                    return;
                }
                var group = groupsByLocalId[entry.LocalId];
                foreach (var child in group.Children)
                {
                    Visit(child, groupDepth + 1);
                }
            }

            foreach (var rootChild in bundle.RootChildren)
            {
                Visit(rootChild, groupDepth: 0);
            }
            return maximum;
        }

        private static Asset CreateImportedAsset(
            string name,
            GamAssetDocumentState state,
            GamAssetDocumentMembership membership,
            string? memo)
        {
            var asset = new Asset(name)
            {
                State = FromGamAssetDocumentState(state),
                Memo = memo ?? string.Empty,
                IsFavorite = false,
                RetainMissingReferences =
                    membership.Kind == GamAssetDocumentMembershipKind.Fixed
            };
            asset.AddonStates.Clear();
            if (membership.Kind == GamAssetDocumentMembershipKind.Fixed)
            {
                asset.Addons = membership.AddonIds
                    .Where(IsWorkshopNumericId)
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(id => id, StringComparer.Ordinal)
                    .ToList();
                return asset;
            }

            var rule = membership.Rule
                ?? throw new GamAssetDocumentException(
                    "The Smart Asset rule is missing.");
            asset.MembershipRule = new AssetMembershipRule(
                rule.Kind == GamAssetDocumentRuleKind.Type
                    ? AssetMembershipRuleKind.Type
                    : AssetMembershipRuleKind.Tag,
                rule.Value);
            asset.SmartAutomationState = new SmartAssetAutomationState
            {
                SchemaVersion = SmartAssetAutomationState.CurrentSchemaVersion,
                Status = SmartAssetAutomationStatus.Active
            };
            asset.Addons.Clear();
            return asset;
        }

        private int GetNextRootNormalSortOrder()
        {
            var orders = configuration.Assets
                .Where(asset => !asset.IsSystem &&
                                asset.ParentGroupId == null &&
                                !asset.IsFavorite)
                .Select(asset => asset.SortOrder)
                .Concat(configuration.AssetGroups
                    .Where(group => group.ParentGroupId == null &&
                                    !group.IsFavorite)
                    .Select(group => group.SortOrder))
                .Where(order => order >= 0 && order < int.MaxValue)
                .ToList();
            return orders.Count == 0 ? 0 : checked(orders.Max() + 1);
        }

        private string BuildUniqueGamImportName(
            string requestedName,
            ISet<string> usedNames)
        {
            var normalized = NormalizeGamAssetName(requestedName);
            if (usedNames.Add(normalized))
            {
                return normalized;
            }

            for (var suffixNumber = 2; suffixNumber < int.MaxValue; suffixNumber++)
            {
                var suffix = $" ({suffixNumber})";
                var stem = TruncateAtTextElementBoundary(
                    normalized,
                    GamAssetDocumentCodec.MaximumAssetNameLength - suffix.Length);
                var candidate = NormalizeGamAssetName(stem.TrimEnd() + suffix);
                if (usedNames.Add(candidate))
                {
                    return candidate;
                }
            }
            throw new InvalidOperationException(
                "A unique Asset or Group name could not be generated.");
        }

        private string BuildUniqueGamAssetName(string requestedName)
        {
            var normalized = NormalizeGamAssetName(requestedName);
            if (!AssetNameExists(normalized))
            {
                return normalized;
            }

            for (var suffixNumber = 2; suffixNumber < int.MaxValue; suffixNumber++)
            {
                var suffix = $" ({suffixNumber})";
                var stem = TruncateAtTextElementBoundary(
                    normalized,
                    GamAssetDocumentCodec.MaximumAssetNameLength - suffix.Length);
                var candidate = NormalizeGamAssetName(stem.TrimEnd() + suffix);
                if (!AssetNameExists(candidate))
                {
                    return candidate;
                }
            }

            throw new InvalidOperationException(
                "A unique Asset name could not be generated.");
        }

        private static string TruncateAtTextElementBoundary(
            string value,
            int maximumLength)
        {
            if (value.Length <= maximumLength)
            {
                return value;
            }

            var boundaries = StringInfo.ParseCombiningCharacters(value);
            var acceptedLength = 0;
            for (var index = 0; index < boundaries.Length; index++)
            {
                var elementEnd = index + 1 < boundaries.Length
                    ? boundaries[index + 1]
                    : value.Length;
                if (elementEnd > maximumLength)
                {
                    break;
                }
                acceptedLength = elementEnd;
            }

            return value.Substring(0, acceptedLength);
        }

        private static string NormalizeGamAssetName(string? name)
        {
            var normalized = name?.Trim() ?? string.Empty;
            if (normalized.Length == 0 ||
                normalized.Length > GamAssetDocumentCodec.MaximumAssetNameLength)
            {
                throw new ArgumentException(
                    $"Asset name must contain 1 to {GamAssetDocumentCodec.MaximumAssetNameLength} characters.",
                    nameof(name));
            }

            if (normalized.Any(char.IsControl))
            {
                throw new ArgumentException(
                    "Asset name cannot contain control characters.",
                    nameof(name));
            }

            return normalized;
        }

        private void AddMissingGamImportMetadata(Asset asset)
        {
            if (asset.IsSmart)
            {
                return;
            }

            var subscriptionStatusKnown = configuration.SubscriptionBaselineInitialized;
            var subscribedIds = new HashSet<string>(
                (configuration.KnownSubscribedAddonIds ?? new List<string>())
                    .Where(IsWorkshopNumericId),
                StringComparer.Ordinal);
            foreach (var addonId in asset.Addons)
            {
                if (configuration.AddonMetadata.ContainsKey(addonId))
                {
                    continue;
                }

                var isKnownSubscribed =
                    subscriptionStatusKnown && subscribedIds.Contains(addonId);
                configuration.AddonMetadata[addonId] = new WorkshopAddon(
                    addonId,
                    string.Empty)
                {
                    Title = $"Workshop-{addonId}",
                    NeedsTitleUpdate = true,
                    IsAvailable = false,
                    IsDownloadPending = isKnownSubscribed,
                    IsEnabled = false
                };
            }
        }

        private string WriteImportedAssetImage(Asset asset, byte[] sourceBytes)
        {
            var normalizedBytes = GamAssetDocumentImageNormalizer.Normalize(sourceBytes);
            var imageDirectory = GetAssetImageDirectory();
            var fileName = $"{asset.Id}.png";
            var destinationPath = Path.Combine(imageDirectory, fileName);
            var temporaryPath = Path.Combine(
                imageDirectory,
                $".{asset.Id}.{Guid.NewGuid():N}.tmp");
            ValidatePath(destinationPath, "gamImportedAssetImagePath");
            ValidatePath(temporaryPath, "gamImportedAssetImageTempPath");

            try
            {
                File.WriteAllBytes(temporaryPath, normalizedBytes);
                File.Move(temporaryPath, destinationPath);
            }
            finally
            {
                if (File.Exists(temporaryPath))
                {
                    File.Delete(temporaryPath);
                }
            }

            asset.ImagePath = Path.Combine(AssetImageDirectoryName, fileName);
            return destinationPath;
        }

        private string WriteImportedAssetGroupImage(
            AssetGroup group,
            byte[] sourceBytes)
        {
            var normalizedBytes = GamAssetDocumentImageNormalizer.Normalize(sourceBytes);
            var imageDirectory = GetAssetImageDirectory();
            var fileName = $"group-{group.Id}.png";
            var destinationPath = Path.Combine(imageDirectory, fileName);
            var temporaryPath = Path.Combine(
                imageDirectory,
                $".group-{group.Id}.{Guid.NewGuid():N}.tmp");
            ValidatePath(destinationPath, "gamImportedAssetGroupImagePath");
            ValidatePath(temporaryPath, "gamImportedAssetGroupImageTempPath");

            try
            {
                File.WriteAllBytes(temporaryPath, normalizedBytes);
                File.Move(temporaryPath, destinationPath);
            }
            finally
            {
                if (File.Exists(temporaryPath))
                {
                    File.Delete(temporaryPath);
                }
            }

            group.ImagePath = Path.Combine(AssetImageDirectoryName, fileName);
            return destinationPath;
        }

        private void TryDeleteImportedAssetImage(string? path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return;
            }

            try
            {
                File.SetAttributes(path, FileAttributes.Normal);
                File.Delete(path);
            }
            catch (Exception ex)
            {
                // Configuration rollback remains authoritative. Surface the orphan
                // so support can remove it instead of silently hiding the failure.
                SafeLogWarning(
                    $"Failed to remove an unreferenced imported Asset image: {ex.Message}",
                    "GamAssetImport");
            }
        }

        private static GamAssetDocumentState ToGamAssetDocumentState(
            AddonState state)
        {
            return state switch
            {
                AddonState.Enabled => GamAssetDocumentState.Enabled,
                AddonState.Disabled => GamAssetDocumentState.Disabled,
                AddonState.Excluded => GamAssetDocumentState.Excluded,
                _ => throw new GamAssetDocumentException(
                    "The Asset state cannot be exported.")
            };
        }

        private static AddonState FromGamAssetDocumentState(
            GamAssetDocumentState state)
        {
            return state switch
            {
                GamAssetDocumentState.Enabled => AddonState.Enabled,
                GamAssetDocumentState.Disabled => AddonState.Disabled,
                GamAssetDocumentState.Excluded => AddonState.Excluded,
                _ => throw new GamAssetDocumentException(
                    "The .gam Asset state is invalid.")
            };
        }

    }
}
