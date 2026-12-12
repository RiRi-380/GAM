using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;

namespace GmodAddonManager.Core.Models;

/// <summary>Frozen plan for a one-off restore from a complete local record.</summary>
public sealed class EnvironmentRestore
{
    internal AddonEnvironment Source { get; }
    public IReadOnlyDictionary<string, bool> Changes { get; }
    public IReadOnlyList<string> Missing { get; }
    public IReadOnlyList<string> Added { get; }

    public EnvironmentRestore(AddonEnvironment current, IEnumerable<string> enabled, IEnumerable<string> disabled)
    {
        Source = current;
        var recorded = enabled.ToDictionary(id => id, _ => true, StringComparer.Ordinal);
        foreach (var id in disabled) recorded.Add(id, false);
        Changes = new ReadOnlyDictionary<string, bool>(recorded
            .Where(p => current.Items.TryGetValue(p.Key, out var addon) && p.Value != addon.Enabled)
            .ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal));
        Missing = recorded.Keys.Where(id => !current.Items.ContainsKey(id)).ToList().AsReadOnly();
        Added = current.Items.Keys.Where(id => !recorded.ContainsKey(id)).ToList().AsReadOnly();
    }
}
