using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using GmodAddonManager.Core.Models;

namespace GmodAddonManager.Core.Services;

public partial class AddonManager
{
    private bool CanRestoreEnvironment() =>
        !TrialGameRunning && !HasActiveTrial && configuration.PendingGamRuntimeWrite == null &&
        configuration.PathState.PendingMembershipApply == null && !runtimeApplyRequiredWhileQueueUnavailable &&
        !configuration.PendingRuntimeApplyRequired && PendingApplyInProgressProvider?.Invoke() != true &&
        GetPendingChangeCount().GetValueOrDefault() == 0;

    /// <summary>Recheck the preview, persist the pre-restore record, then apply only its confirmed changes.</summary>
    public async Task<bool> TryRestoreEnvironmentAsync(EnvironmentRestore plan, Action<AddonEnvironment> saveBefore)
    {
        if (plan == null) throw new ArgumentNullException(nameof(plan));
        if (saveBefore == null) throw new ArgumentNullException(nameof(saveBefore));
        if (plan.Changes.Count == 0) return true;

        string? deferredRecoveryOperationId = null;
        var restoreSucceeded = false;
        Exception? restoreFailure = null;
        await _runtimeReconcileGate.WaitAsync();
        try
        {
            if (!CanRestoreEnvironment() || gmodAddonStateStore == null) return false;
            var observed = await TryReconcileGmodDisabledAddonsFromRuntimeAsync("RestoreEnvironment");
            deferredRecoveryOperationId = observed?.DeferredRecoveryOperationId;
            if (observed == null || !CanRestoreEnvironment()) return false;
            var current = ReadAddonEnvironment();
            if (!StringComparer.OrdinalIgnoreCase.Equals(plan.Source.StateStorePath, current.StateStorePath) ||
                current.MountHash != plan.Source.MountHash ||
                current.Items.Count != plan.Source.Items.Count ||
                current.Items.Any(p => !plan.Source.Items.TryGetValue(p.Key, out var old) ||
                    old.Enabled != p.Value.Enabled || old.Installed != p.Value.Installed))
                return false;

            saveBefore(current);
            bool StillCurrent()
            {
                if (TrialGameRunning || HasActiveTrial || configuration.PendingRuntimeApplyRequired ||
                    GetPendingChangeCount().GetValueOrDefault() > 0)
                    return false;
                var snapshot = GetWorkshopSnapshotFromCache();
                return snapshot.IsAuthoritative &&
                    new HashSet<string>(snapshot.SubscribedIds.Where(IsWorkshopNumericId), StringComparer.Ordinal)
                        .SetEquals(current.Items.Keys);
            }

            if (!CanRestoreEnvironment() || !StillCurrent()) return false;
            var changes = plan.Changes.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
            bool AllowCommit(string sourceHash)
            {
                if (!StillCurrent()) return false;
                var latest = gmodAddonStateStore.ReadSnapshot();
                return latest.IsValidFormat && latest.SemanticHash == current.MountHash &&
                    latest.PhysicalHash == sourceHash;
            }
            var (restoreWriteSucceeded, _, _) = await ExecuteJournaledRuntimeWriteAsync(
                changes,
                () => gmodAddonStateStore.SetEnabledBulk(changes, out _, AllowCommit),
                "RestoreEnvironment",
                restoreSourceHash: current.MountHash).ConfigureAwait(false);
            if (!restoreWriteSucceeded)
            {
                var failedObserved = await TryReconcileGmodDisabledAddonsFromRuntimeAsync("RestoreEnvironment");
                deferredRecoveryOperationId = failedObserved?.DeferredRecoveryOperationId ?? deferredRecoveryOperationId;
                restoreFailure = new IOException("Unable to verify the restored GMod settings.");
            }
            else
            {
                var verified = gmodAddonStateStore.ReadSnapshot();
                var disabled = new HashSet<string>(verified.DisabledIds, StringComparer.Ordinal);
                if (!verified.IsValidFormat || plan.Changes.Any(p => p.Value == disabled.Contains(p.Key)))
                    restoreFailure = new IOException("GMod settings changed during verification.");
                else
                    restoreSucceeded = true;
            }
        }
        finally
        {
            _runtimeReconcileGate.Release();
        }

        if (!string.IsNullOrWhiteSpace(deferredRecoveryOperationId))
        {
            await TryQueueRecoveredRuntimeApplyAsync("RestoreEnvironment", deferredRecoveryOperationId);
        }

        if (restoreFailure != null)
        {
            throw restoreFailure;
        }

        return restoreSucceeded;
    }
}
