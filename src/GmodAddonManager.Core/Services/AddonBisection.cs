using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace GmodAddonManager.Core.Services;

/// <summary>
/// Narrows a single, consistently reproducible suspect. The final candidate
/// does not prove causation, particularly when addons interact.
/// </summary>
public sealed class AddonBisection
{
    private readonly Stack<IReadOnlyList<string>> history = new();

    /// <summary>
    /// Takes a snapshot of the originally enabled Workshop IDs. Numeric order
    /// and deduplication make trials independent of the input enumeration order.
    /// </summary>
    public AddonBisection(IEnumerable<string> enabledIds)
    {
        if (enabledIds is null)
        {
            throw new ArgumentNullException(nameof(enabledIds));
        }

        var ids = new SortedSet<ulong>();
        foreach (var id in enabledIds)
        {
            if (string.IsNullOrEmpty(id) || id.Length > 20 ||
                id.Any(c => c < '0' || c > '9') ||
                !ulong.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ||
                number == 0)
            {
                throw new ArgumentException("Expected positive numeric Workshop IDs.", nameof(enabledIds));
            }

            ids.Add(number);
        }

        if (ids.Count == 0)
        {
            throw new ArgumentException("At least one enabled addon is required.", nameof(enabledIds));
        }

        Candidates = ids.Select(id => id.ToString(CultureInfo.InvariantCulture)).ToList().AsReadOnly();
        DisabledForTrial = FirstHalf(Candidates);
    }

    public IReadOnlyList<string> Candidates { get; private set; }

    /// <summary>
    /// Disable only these IDs relative to the original configuration each time.
    /// Previous trials' disabled IDs do not accumulate.
    /// </summary>
    public IReadOnlyList<string> DisabledForTrial { get; private set; }

    public int Step => history.Count + 1;

    public bool Finished => Candidates.Count == 1;

    public void Answer(bool reproduced)
    {
        if (Finished)
        {
            throw new InvalidOperationException("There is no remaining trial to answer.");
        }

        history.Push(Candidates);
        Candidates = reproduced
            ? Candidates.Skip(DisabledForTrial.Count).ToList().AsReadOnly()
            : DisabledForTrial;
        DisabledForTrial = FirstHalf(Candidates);
    }

    public bool Back()
    {
        if (history.Count == 0)
        {
            return false;
        }

        Candidates = history.Pop();
        DisabledForTrial = FirstHalf(Candidates);
        return true;
    }

    private static IReadOnlyList<string> FirstHalf(IReadOnlyList<string> candidates) =>
        candidates.Take(candidates.Count / 2).ToList().AsReadOnly();
}
