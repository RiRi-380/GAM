using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using GmodAddonManager.Core.Models;

namespace GmodAddonManager.Core.Services;

public partial class AddonManager
{
    /// <summary>Take a local copy without enabling anything or replacing existing assets.</summary>
    public Task<Asset> CreateAssetFromEnvironmentAsync(string name, IEnumerable<string> workshopIds)
    {
        var document = new GamAssetDocument(name, GamAssetDocumentState.Disabled,
            GamAssetDocumentMembership.Fixed(workshopIds));
        var preview = BuildGamAssetImportPreview(document);
        return ImportGamAssetAsync(preview, preview.SuggestedAssetName);
    }

    /// <summary>Observes the on-disk GMod settings. Never reconciles or changes subscription history.</summary>
    public AddonEnvironment ReadAddonEnvironment()
    {
        var workshop = GetWorkshopSnapshotFromCache();
        if (!workshop.IsAuthoritative)
            throw new InvalidOperationException("Current Workshop subscriptions are unavailable.");

        var mount = gmodAddonStateStore?.ReadSnapshot();
        if (mount?.IsValidFormat != true)
            throw new InvalidDataException("GMod mount settings are unavailable.");

        var changes = GetAddonDetailsFromCache();
        var disabled = new HashSet<string>(mount.DisabledIds, StringComparer.Ordinal);
        var installed = new HashSet<string>(workshop.InstalledIds, StringComparer.Ordinal);
        var ids = new HashSet<string>(workshop.SubscribedIds.Where(IsWorkshopNumericId), StringComparer.Ordinal);
        var desired = BuildExpectedStatesForAssets(configuration.Assets, ids);
        var items = new Dictionary<string, EnvironmentAddon>(StringComparer.Ordinal);
        foreach (var id in ids)
        {
            configuration.AddonMetadata.TryGetValue(id, out var metadata);
            changes.TryGetValue(id, out var cached);
            var updated = cached?.TimeUpdated;
            if (!updated.HasValue || updated <= DateTime.UnixEpoch)
                updated = metadata?.WorkshopUpdatedAtUtc;
            var title = string.IsNullOrWhiteSpace(metadata?.Title) ? cached?.Title : metadata!.Title;
            items.Add(id, new EnvironmentAddon(id, title ?? string.Empty,
                !disabled.Contains(id), desired[id], installed.Contains(id),
                updated > DateTime.UnixEpoch ? NormalizeWorkshopTimestampUtc(updated.Value) : (DateTime?)null));
        }
        return new AddonEnvironment(mount.ObservedAtUtc, items, mount.Path, mount.SemanticHash);
    }
}
