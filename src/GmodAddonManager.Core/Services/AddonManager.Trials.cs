using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using GmodAddonManager.Core.Models;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace GmodAddonManager.Core.Services;

public partial class AddonManager
{
    // The normal write journal recovers by reapplying desired state. A trial
    // instead owns only its temporary delta over the original *actual* state.
    private string TrialPath => Path.Combine(managerPath, "addon-trial.json");
    private volatile bool trialActive;
    private bool recoverTrialOnRefresh;

    public bool HasActiveTrial => trialActive;

    private void RequireNoActiveTrial()
    {
        if (HasActiveTrial)
            throw new InvalidOperationException("Restore the addon trial before editing addon settings.");
    }

    public bool TrialGameRunning => GmodRunningProvider is { } running
        ? running() != false
        : IsGmodCurrentlyRunning();

    public Task ApplyTrialAsync(
        IReadOnlyList<string> originalEnabledIds, IReadOnlyList<string> disabledForTrial)
    {
        var original = ValidateTrialIds(originalEnabledIds, nameof(originalEnabledIds));
        var next = ValidateTrialIds(disabledForTrial, nameof(disabledForTrial));
        if (original.Count == 0 || !next.IsSubsetOf(original))
            throw new ArgumentException("Expected a subset of the originally enabled Workshop IDs.");

        return ChangeTrialAsync(original, next);
    }

    public Task RestoreTrialAsync() => ChangeTrialAsync(null, new HashSet<string>(StringComparer.Ordinal));

    // Recovery can be interrupted between replacing the game file and finalizing the
    // journal. A manual change can exactly mimic either endpoint of that transition.
    public IReadOnlyList<string> GetTrialRecoveryIds()
    {
        if (!HasActiveTrial || gmodAddonStateStore == null) return Array.Empty<string>();
        var journal = ReadTrialJournal(gmodAddonStateStore.NoMountFilePath);
        return journal.Active.Union(journal.Next ?? Array.Empty<string>(), StringComparer.Ordinal)
            .OrderBy(id => id, StringComparer.Ordinal).ToArray();
    }

    // Names are optional. Reading them must not depend on a valid mount file or
    // current subscriptions, and must never change the set of IDs in the journal.
    public IReadOnlyDictionary<string, string> GetTrialRecoveryTitles(
        IReadOnlyList<string> ids, AddonEnvironment? original)
    {
        static bool IsKnown(string id, string? title) =>
            !string.IsNullOrWhiteSpace(title) && title != id && title != $"Workshop-{id}";

        var titles = new Dictionary<string, string>(StringComparer.Ordinal);
        Dictionary<string, WorkshopItemInfo>? cached = null;
        foreach (var id in ids)
        {
            var title = original?.Items.GetValueOrDefault(id)?.Title;
            if (!IsKnown(id, title))
                title = configuration.AddonMetadata.GetValueOrDefault(id)?.Title;
            if (!IsKnown(id, title))
            {
                cached ??= GetAddonDetailsFromCache();
                title = cached.GetValueOrDefault(id)?.Title;
            }
            if (IsKnown(id, title)) titles[id] = title!;
        }
        return titles;
    }

    public async Task KeepCurrentTrialSettingsAsync()
    {
        await assetStatesGate.WaitAsync();
        try
        {
            await _runtimeReconcileGate.WaitAsync();
            try
            {
                await Task.Run(() => ExecuteWithConfigurationPathMutex(() =>
                {
                    if (!trialActive) return;
                    if (TrialGameRunning)
                        throw new InvalidOperationException("Close GMod before accepting the current settings.");
                    // Explicit opt-out leaves GMod untouched and retains the original recovery evidence.
                    File.Move(TrialPath, TrialPath + "." + Guid.NewGuid().ToString("N") + ".archived");
                    trialActive = recoverTrialOnRefresh = false;
                }));
            }
            finally
            {
                _runtimeReconcileGate.Release();
            }
        }
        finally
        {
            assetStatesGate.Release();
        }
    }

    private async Task ChangeTrialAsync(HashSet<string>? original, HashSet<string> next)
    {
        if (!_initializationCompleted || !await assetStatesGate.WaitAsync(0))
            throw new InvalidOperationException("Addon state is not ready or another operation is running.");

        var runtimeGateAcquired = false;
        try
        {
            if (!await _runtimeReconcileGate.WaitAsync(0))
                throw new InvalidOperationException("Addon state is not ready or another operation is running.");
            runtimeGateAcquired = true;

            await Task.Run(() => ExecuteWithConfigurationPathMutex(() => ChangeTrial(original, next)));
        }
        finally
        {
            if (runtimeGateAcquired)
            {
                _runtimeReconcileGate.Release();
            }

            assetStatesGate.Release();
        }
    }

    private async Task RecoverTrialAtStartupAsync()
    {
        if (DisableMode != DisableMode.Soft)
            return;

        try
        {
            File.GetAttributes(TrialPath);
        }
        catch (FileNotFoundException)
        {
            return;
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            // Inaccessible intent must also prevent attribution and normal writes.
            errorHandler.HandleWarning(ex.Message, nameof(RecoverTrialAtStartupAsync));
        }

        trialActive = recoverTrialOnRefresh = true;
        await TryRecoverInterruptedTrialAsync();
    }

    // Called before initialization starts observing, or under _runtimeReconcileGate.
    // A live session keeps its trial after game exit until the UI records an answer.
    private async Task TryRecoverInterruptedTrialAsync()
    {
        try
        {
            await Task.Run(() => ExecuteWithConfigurationPathMutex(
                () => ChangeTrial(null, new HashSet<string>(StringComparer.Ordinal), automatic: true)));
        }
        catch (Exception ex)
        {
            errorHandler.HandleWarning(
                $"Addon trial recovery deferred: {ex.Message}", nameof(TryRecoverInterruptedTrialAsync));
        }
    }

    private void ChangeTrial(HashSet<string>? original, HashSet<string> next, bool automatic = false)
    {
        if (original == null && !trialActive)
            return;
        if (original != null && recoverTrialOnRefresh)
            throw new InvalidOperationException("Restore the interrupted addon trial first.");

        var store = gmodAddonStateStore;
        if (DisableMode != DisableMode.Soft || store == null ||
            !Directory.Exists(gmodRootPath) ||
            (configuration.GmodObservationBaselineInitialized &&
             !string.Equals(configuration.LastObservedGmodStateStorePath,
                 store.NoMountFilePath, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("GMod settings path is unavailable or changed.");

        CheckTrialSafety();
        var workshop = GetWorkshopSnapshotFromCache();
        if (!workshop.IsAuthoritative)
            throw new InvalidOperationException("Current Workshop subscriptions are unavailable.");

        var before = store.ReadSnapshot();
        if (!before.IsValidFormat || Directory.Exists(store.NoMountFilePath))
            throw new InvalidDataException("GMod mount settings are unavailable.");

        var disabled = new HashSet<string>(before.DisabledIds, StringComparer.Ordinal);
        var journal = trialActive ? ReadTrialJournal(store.NoMountFilePath) : new TrialJournal
        {
            Version = 1,
            StateStorePath = store.NoMountFilePath,
            OriginalEnabled = original!.ToArray(),
            OriginalDisabled = before.DisabledIds.ToArray(),
            Active = Array.Empty<string>()
        };
        if (!before.FileExists && (journal.Active.Length != 0 || journal.OriginalDisabled.Length != 0))
            throw new InvalidDataException("The mount file used by this addon trial is missing.");
        if (automatic && journal.Next != null)
            throw new InvalidOperationException("Confirm recovery of the interrupted trial transition.");
        var active = journal.ResolveActive(disabled);

        if (original != null)
        {
            var enabled = new HashSet<string>(workshop.SubscribedIds.Where(IsWorkshopNumericId),
                StringComparer.Ordinal);
            enabled.ExceptWith(disabled);
            if (!original.SetEquals(journal.OriginalEnabled) || !original.IsSubsetOf(workshop.SubscribedIds) ||
                !active.IsSubsetOf(disabled) ||
                !enabled.SetEquals(original.Except(active)))
                throw new InvalidOperationException("Enabled addons changed since the trial was prepared.");
        }

        // On restoration, an ID already re-enabled in GMod needs no write.
        var changes = active.Where(id => disabled.Contains(id) && !next.Contains(id))
            .ToDictionary(id => id, _ => true, StringComparer.Ordinal);
        foreach (var id in next.Except(active))
            changes.Add(id, false);

        if (changes.Count != 0)
        {
            var wasActive = trialActive;
            if (next.Count != 0 || journal.Next != null)
            {
                // Record both sides of the atomic replace. After a crash either
                // side can still be live, and earlier rounds no longer belong to us.
                // Resolve a previous partial switch even when restoring, so a
                // second interruption cannot leave an obsolete pair of rounds.
                journal.Active = active.ToArray();
                journal.Next = next.Count == 0 ? null : next.ToArray();
                journal.TransitionBefore = before.SemanticHash;
                journal.TransitionAfter = GmodAddonStateStore.ComputeSemanticHash(
                    disabled.Except(active, StringComparer.Ordinal).Concat(next));
                SaveTrialJournal(journal, replace: wasActive);
                trialActive = true;
            }

            var attempted = false;
            bool AllowCommit(string sourceHash)
            {
                if (sourceHash != before.PhysicalHash)
                    return false;
                var currentWorkshop = GetWorkshopSnapshotFromCache();
                if (!currentWorkshop.IsAuthoritative || (original != null &&
                    !currentWorkshop.SubscribedIds.SequenceEqual(workshop.SubscribedIds)))
                    return false;
                CheckTrialSafety();
                // Process enumeration and pending-file checks can take time.
                // Re-read after them, under the same state store's path mutex.
                var current = store.ReadSnapshot();
                if (current.PhysicalHash != sourceHash || current.FileExists != before.FileExists)
                    return false;
                attempted = true;
                return true;
            }

            if (!store.SetEnabledBulk(changes, out _, AllowCommit))
            {
                // No write was attempted if the snapshot or game status changed.
                // Do not later claim a concurrent user's OFF as our own.
                if (!attempted && next.Count != 0)
                {
                    journal.Next = null;
                    if (wasActive && active.Count != 0)
                        SaveTrialJournal(journal, replace: true);
                    else
                        ClearTrialJournal();
                }
                throw new IOException("Could not safely update GMod settings for the addon trial.");
            }
            RuntimeWriteObserver?.Invoke(changes);
        }

        if (next.Count == 0)
        {
            if (trialActive)
                ClearTrialJournal();
        }
        else
        {
            journal.Active = next.ToArray();
            journal.Next = null;
            SaveTrialJournal(journal, replace: true);
        }
    }

    private void CheckTrialSafety()
    {
        if (configuration.PendingGamRuntimeWrite != null || configuration.PendingRuntimeApplyRequired ||
            configuration.PathState.PendingMembershipApply != null ||
            runtimeApplyRequiredWhileQueueUnavailable ||
            (PendingChangeCountProvider != null && PendingChangeCountProvider() != 0) ||
            (PendingApplyInProgressProvider != null && PendingApplyInProgressProvider() != false) ||
            HasStoredChanges(pendingPath) || HasStoredChanges(pendingPath + ".bak"))
            throw new InvalidOperationException("An addon change is pending or unresolved.");
        if (TrialGameRunning)
            throw new InvalidOperationException("Close Garry's Mod before changing an addon trial.");
    }

    // Startup recovery runs before PendingChangeManager loads either marker.
    private static bool HasStoredChanges(string path)
    {
        try
        {
            var data = JObject.Parse(File.ReadAllText(path));
            return data.GetValue("changes", StringComparison.OrdinalIgnoreCase) is not JArray changes ||
                changes.Count != 0;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
    }

    private TrialJournal ReadTrialJournal(string path)
    {
        var journal = JsonConvert.DeserializeObject<TrialJournal>(File.ReadAllText(TrialPath));
        if (journal == null || journal.Version != 1 ||
            !string.Equals(journal.StateStorePath, path, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The addon trial belongs to different GMod settings.");

        var original = ValidateTrialIds(journal.OriginalEnabled, nameof(journal.OriginalEnabled));
        var active = ValidateTrialIds(journal.Active, nameof(journal.Active));
        if (original.Count == 0 || journal.OriginalDisabled == null ||
            !journal.OriginalDisabled.SequenceEqual(GmodAddonStateStore.NormalizeDisabledIds(journal.OriginalDisabled)) ||
            original.Overlaps(journal.OriginalDisabled) ||
            !active.IsSubsetOf(original) || (active.Count == 0 && journal.Next == null) ||
            (journal.Next != null && !ValidateTrialIds(journal.Next, nameof(journal.Next)).IsSubsetOf(original)))
            throw new InvalidDataException("Invalid addon trial recovery data.");
        return journal;
    }

    private static HashSet<string> ValidateTrialIds(IReadOnlyList<string> ids, string name)
    {
        if (ids == null)
            throw new ArgumentNullException(name);

        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in ids)
        {
            if (!ulong.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ||
                number == 0 || number.ToString(CultureInfo.InvariantCulture) != id || !result.Add(id))
                throw new ArgumentException("Expected unique positive numeric Workshop IDs.", name);
        }
        return result;
    }

    private void SaveTrialJournal(TrialJournal journal, bool replace)
    {
        var temporary = TrialPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var bytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(journal));
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(bytes, 0, bytes.Length);
                file.Flush(flushToDisk: true);
            }
            if (replace)
                File.Replace(temporary, TrialPath, null);
            else
                File.Move(temporary, TrialPath);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private void ClearTrialJournal()
    {
        File.Delete(TrialPath);
        trialActive = recoverTrialOnRefresh = false;
    }

    private sealed class TrialJournal
    {
        public int Version { get; set; }
        public string StateStorePath { get; set; } = null!;
        public string[] OriginalEnabled { get; set; } = null!;
        public string[] OriginalDisabled { get; set; } = null!;
        public string[] Active { get; set; } = null!;
        public string[]? Next { get; set; }
        public string? TransitionBefore { get; set; }
        public string? TransitionAfter { get; set; }

        public HashSet<string> ResolveActive(HashSet<string> disabled)
        {
            var active = new HashSet<string>(Active, StringComparer.Ordinal);
            if (Next == null)
                return active;

            // A journal saved before replace does not prove we own a later manual OFF.
            // Recover an interrupted transition only if the complete state matches one side.
            var actual = GmodAddonStateStore.ComputeSemanticHash(disabled);
            if (actual == TransitionBefore) return active;
            if (actual == TransitionAfter) return new HashSet<string>(Next, StringComparer.Ordinal);
            throw new InvalidDataException("GMod settings conflict with the interrupted addon trial.");
        }
    }
}
