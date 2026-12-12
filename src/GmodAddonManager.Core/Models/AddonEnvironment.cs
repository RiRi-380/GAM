using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;

namespace GmodAddonManager.Core.Models;

public enum EnvironmentDifference
{
    NotSubscribed, Disabled, DownloadPending, Extra, Updated, DateUnknown, Same, RestoreOn, RestoreOff, AddedLater
}

public sealed class EnvironmentAddon
{
    public string Id { get; }
    public string Title { get; }
    public bool Enabled { get; }
    public bool Desired { get; }
    public bool Installed { get; }
    public DateTime? WorkshopUpdatedUtc { get; }

    internal EnvironmentAddon(string id, string title, bool enabled, bool desired, bool installed, DateTime? updated)
    {
        Id = id;
        Title = title;
        Enabled = enabled;
        Desired = desired;
        Installed = installed;
        WorkshopUpdatedUtc = updated;
    }
}

public sealed class AddonEnvironment
{
    public DateTime ObservedUtc { get; }
    public IReadOnlyDictionary<string, EnvironmentAddon> Items { get; }
    public IReadOnlyDictionary<string, DateTime?> Enabled { get; }
    public int MismatchCount { get; }

    internal string StateStorePath { get; }
    internal string MountHash { get; }

    internal AddonEnvironment(DateTime observedUtc, Dictionary<string, EnvironmentAddon> items,
        string stateStorePath, string mountHash)
    {
        StateStorePath = stateStorePath;
        MountHash = mountHash;
        ObservedUtc = observedUtc;
        Items = new ReadOnlyDictionary<string, EnvironmentAddon>(items);
        Enabled = new ReadOnlyDictionary<string, DateTime?>(items.Values.Where(item => item.Enabled)
            .ToDictionary(item => item.Id, item => item.WorkshopUpdatedUtc, StringComparer.Ordinal));
        MismatchCount = items.Values.Count(item => item.Enabled != item.Desired);
    }

    /// <summary>The reference is a set of enabled IDs. A missing timestamp never proves equality.</summary>
    public IEnumerable<(string Id, EnvironmentDifference Difference)> Compare(
        IReadOnlyDictionary<string, DateTime?> reference)
    {
        foreach (var pair in reference)
        {
            EnvironmentDifference difference;
            if (!Items.TryGetValue(pair.Key, out var current))
                difference = EnvironmentDifference.NotSubscribed;
            else if (!current.Installed)
                difference = EnvironmentDifference.DownloadPending;
            else if (!current.Enabled)
                difference = EnvironmentDifference.Disabled;
            else if (pair.Value == null || current.WorkshopUpdatedUtc == null)
                difference = EnvironmentDifference.DateUnknown;
            else
                difference = pair.Value == current.WorkshopUpdatedUtc
                    ? EnvironmentDifference.Same : EnvironmentDifference.Updated;
            yield return (pair.Key, difference);
        }

        foreach (var id in Enabled.Keys.Where(id => !reference.ContainsKey(id)))
            yield return (id, EnvironmentDifference.Extra);
    }
}
