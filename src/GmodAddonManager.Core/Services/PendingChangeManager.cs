using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GmodAddonManager.Core.Models;
using Newtonsoft.Json;

namespace GmodAddonManager.Core.Services
{
    internal enum PendingChangeActionType
    {
        Unknown,
        ApplyStates
    }

    /// <summary>
    /// GMod実行中の変更を「最新構成を全再適用する」一つのmarkerへ畳み込む。
    /// 古い個別操作は再生しない。
    /// </summary>
    public sealed class PendingChangeManager
    {
        private const string ApplyStatesAction = "apply_states";
        private const string ApplyStatesTarget = "*";

        private readonly string pendingPath;
        private readonly string pendingBackupPath;
        private readonly AddonManager addonManager;
        private readonly IErrorHandler? errorHandler;
        private readonly object lockObject = new object();
        private readonly SemaphoreSlim applyGate = new SemaphoreSlim(1, 1);
        private PendingChanges pendingChanges = new PendingChanges();
        private Guid markerGeneration = Guid.Empty;
        private bool pendingStateReadWasAuthoritative;
        private bool markerCleanupFailed;

        internal Func<Task>? BeforeRuntimeApplyAsync { get; set; }

        public event EventHandler<ChangeAppliedEventArgs>? ChangeApplied;
        public event EventHandler<ChangeFailedEventArgs>? ChangeFailed;
        public event EventHandler? ApplyStateChanged;

        private int applyInProgress;
        public bool IsApplyingChanges => Volatile.Read(ref applyInProgress) != 0;
        public PendingApplyFailureKind? LastFailureKind { get; private set; }

        public string? UnconfirmedStateStorePath
        {
            get
            {
                lock (lockObject)
                {
                    return pendingChanges.Changes.Count > 0 && !TargetsCurrentInstallNoLock()
                        ? addonManager.RuntimeStateStorePath
                        : null;
                }
            }
        }

        public PendingChangeManager(
            AddonManager addonManager,
            string managerPath,
            IErrorHandler? errorHandler = null)
        {
            this.addonManager = addonManager ?? throw new ArgumentNullException(nameof(addonManager));
            pendingPath = Path.Combine(managerPath, "pending.json");
            pendingBackupPath = Path.Combine(managerPath, "pending.json.bak");
            this.errorHandler = errorHandler;
            LoadPendingChanges();

            addonManager.PendingChangeCountProvider = () => GetPendingChangeCount();
            addonManager.PendingApplyInProgressProvider = () => IsApplyingChanges;
            addonManager.QueueRuntimeApplyTrackedProvider = QueueApplyStatesTracked;
            addonManager.AllowsAutomaticRuntimeApplyProvider = AllowsAutomaticApply;
            addonManager.CaptureRuntimeApplyGenerationProvider = CaptureGenerationForCurrentInstall;
            addonManager.ClearRuntimeApplyIfGenerationProvider = CompleteFullApply;
            addonManager.QueueRuntimeApplyProvider = QueueApplyStates;
            try
            {
                addonManager.TryFinalizeOrphanedRuntimeAttributionConflict(
                    HasDurablyConfirmedNoPendingMarker());
            }
            catch (Exception ex)
            {
                errorHandler?.HandleWarning(
                    $"An orphaned runtime-attribution conflict could not be finalized: {ex.Message}",
                    "PendingChangeManager.Initialize");
            }
        }

        public void QueueChange(AddonChange change)
        {
            if (change != null)
            {
                QueueApplyStates();
            }
        }

        public void QueueChanges(IEnumerable<AddonChange> changes)
        {
            if (changes != null && changes.Any(change => change != null))
            {
                QueueApplyStates();
            }
        }

        public void AddPendingChange(string action, string assetId)
        {
            _ = action;
            _ = assetId;
            QueueApplyStates();
        }

        public void QueueAssetToggle(string assetId, bool enable)
        {
            _ = assetId;
            _ = enable;
            QueueApplyStates();
        }

        public void QueueApplyStates()
        {
            _ = QueueApplyStatesTracked(addonManager.RuntimeStateStorePath);
        }

        private Guid QueueApplyStatesTracked(string? stateStorePath)
        {
            lock (lockObject)
            {
                var previousChanges = pendingChanges;
                var previousGeneration = markerGeneration;
                ReplaceWithApplyMarkerNoLock(DateTime.UtcNow, stateStorePath);
                if (!TrySavePendingChangesNoLock())
                {
                    pendingChanges = previousChanges;
                    markerGeneration = previousGeneration;
                    throw new IOException(
                        "The pending runtime apply marker could not be persisted.");
                }

                markerCleanupFailed = false;
                return markerGeneration;
            }
        }

        private bool TargetsCurrentInstallNoLock() =>
            TargetsInstall(pendingChanges.StateStorePath, addonManager.RuntimeStateStorePath);

        internal static bool TargetsInstall(string? pendingTarget, string? currentTarget) =>
            !string.IsNullOrWhiteSpace(pendingTarget) &&
            string.Equals(pendingTarget, currentTarget, StringComparison.OrdinalIgnoreCase);

        private bool AllowsAutomaticApply()
        {
            lock (lockObject)
            {
                return pendingStateReadWasAuthoritative && !markerCleanupFailed &&
                    (pendingChanges.Changes.Count == 0 || TargetsCurrentInstallNoLock());
            }
        }

        // Startup can reconcile membership before the UI attaches this queue.
        // Inspect both copies without normalizing or persisting a marker.
        internal static bool AllowsAutomaticApply(
            string pendingPath, string? currentTarget, IErrorHandler errorHandler)
        {
            var marker = ReadPendingMarker(pendingPath, errorHandler);
            return marker.Authoritative &&
                (marker.Timestamp == null || TargetsInstall(marker.StateStorePath, currentTarget));
        }

        private Guid? CaptureGenerationForCurrentInstall()
        {
            lock (lockObject)
            {
                return pendingChanges.Changes.Count > 0 && TargetsCurrentInstallNoLock()
                    ? markerGeneration
                    : null;
            }
        }

        private bool CompleteFullApply(Guid generation)
        {
            AddonChange marker;
            lock (lockObject)
            {
                if (markerGeneration != generation || pendingChanges.Changes.Count == 0)
                    return false;
                marker = pendingChanges.Changes[0];
            }

            try
            {
                if (!TryClearApplyMarkerIfGeneration(generation))
                    return false;
            }
            catch (IOException ex)
            {
                ReportFailure(marker, ex, PendingApplyFailureKind.PendingStorageFailed);
                throw;
            }

            ReportApplied(marker);
            return true;
        }

        internal bool TryClearApplyMarkerIfGeneration(Guid expectedGeneration)
        {
            lock (lockObject)
            {
                if (markerGeneration != expectedGeneration || pendingChanges.Changes.Count == 0)
                {
                    return false;
                }

                var previousChanges = pendingChanges;
                pendingChanges = new PendingChanges();
                if (!TrySavePendingChangesNoLock())
                {
                    pendingChanges = previousChanges;
                    markerCleanupFailed = true;
                    throw new IOException(
                        "The pending runtime apply marker could not be durably cleared.");
                }

                markerGeneration = Guid.Empty;
                markerCleanupFailed = false;
                return true;
            }
        }

        internal static PendingChangeActionType ParseActionType(string? action)
        {
            return string.Equals(
                    action?.Trim(),
                    ApplyStatesAction,
                    StringComparison.OrdinalIgnoreCase)
                ? PendingChangeActionType.ApplyStates
                : PendingChangeActionType.Unknown;
        }

        public Task ApplyPendingChangesAsync() => ApplyPendingChangesAsync(confirmCurrentTarget: false);

        /// <summary>Only the user-initiated Retry action may adopt another or unknown target.</summary>
        public Task RetryPendingChangesAsync() => ApplyPendingChangesAsync(confirmCurrentTarget: true);

        private async Task ApplyPendingChangesAsync(bool confirmCurrentTarget)
        {
            await applyGate.WaitAsync();
            try
            {
                await ApplyPendingChangesCoreAsync(confirmCurrentTarget);
            }
            finally
            {
                applyGate.Release();
            }
        }

        private async Task ApplyPendingChangesCoreAsync(bool confirmCurrentTarget)
        {
            var deferredGeneration = addonManager.CaptureDeferredRuntimeApplyGeneration();
            AddonChange? marker;
            Guid generation;
            bool targetMatches;
            lock (lockObject)
            {
                marker = pendingChanges.Changes.FirstOrDefault();
                generation = markerGeneration;
                targetMatches = TargetsCurrentInstallNoLock();
                if (markerCleanupFailed && !confirmCurrentTarget)
                    return;
            }

            if (marker == null || addonManager.IsGmodCurrentlyRunning())
                return;

            try
            {
                if (!targetMatches)
                {
                    var target = addonManager.RuntimeStateStorePath;
                    if (!confirmCurrentTarget || target == null)
                    {
                        ReportFailure(marker, new InvalidOperationException(
                            "Pending changes require confirmation of the current GMod installation."),
                            target == null ? PendingApplyFailureKind.RuntimeWriteFailed
                                           : PendingApplyFailureKind.TargetConfirmationRequired);
                        return;
                    }

                    lock (lockObject)
                    {
                        if (generation != markerGeneration)
                            return;
                        generation = QueueApplyStatesTracked(target);
                        marker = pendingChanges.Changes[0];
                    }
                }

                Volatile.Write(ref applyInProgress, 1);
                ApplyStateChanged?.Invoke(this, EventArgs.Empty);
                if (BeforeRuntimeApplyAsync != null)
                    await BeforeRuntimeApplyAsync();

                var result = await addonManager.ApplyPendingRuntimeStatesAsync(generation, deferredGeneration);
                if (result == null)
                    return;

                if (result.FailureCode == AddonManager.RuntimeAttributionConflictFailureCode)
                {
                    if (TryClearApplyMarkerIfGeneration(generation))
                    {
                        await addonManager.FinalizeRuntimeAttributionConflictAsync(
                            result.AttributionConflictOperationId);
                    }

                    ReportFailure(marker, new InvalidOperationException(
                        "Automatic runtime apply was cancelled because GMod changed while a prior GAM write was unresolved."),
                        PendingApplyFailureKind.ConflictingGameChanges);
                    return;
                }

                if (!result.Succeeded)
                {
                    ReportFailure(marker, new InvalidOperationException(
                        "The latest desired addon state could not be reconciled."),
                        result.FailureCode switch
                        {
                            "subscription_state_unavailable" => PendingApplyFailureKind.SubscriptionUnavailable,
                            "runtime_state_invalid" => PendingApplyFailureKind.InvalidRuntimeState,
                            "runtime_write_failed" => PendingApplyFailureKind.RuntimeWriteFailed,
                            _ => PendingApplyFailureKind.Other
                        });
                }
            }
            catch (Exception ex)
            {
                ReportFailure(marker, ex, ex is IOException && !pendingStateReadWasAuthoritative
                    ? PendingApplyFailureKind.PendingStorageFailed
                    : PendingApplyFailureKind.Other);
            }
            finally
            {
                Volatile.Write(ref applyInProgress, 0);
                ApplyStateChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        private void ReportFailure(AddonChange marker, Exception error, PendingApplyFailureKind kind)
        {
            LastFailureKind = kind;
            ChangeFailed?.Invoke(this, new ChangeFailedEventArgs
            {
                Change = marker,
                Error = error,
                FailureKind = kind
            });
            errorHandler?.HandleWarning(error.Message, "PendingChangeManager.ApplyPendingChangesAsync");
        }

        private void ReportApplied(AddonChange marker)
        {
            LastFailureKind = null;
            ChangeApplied?.Invoke(this, new ChangeAppliedEventArgs { Change = marker });
        }

        public bool HasPendingChanges()
        {
            lock (lockObject)
            {
                return pendingChanges.Changes.Any(
                    change => ParseActionType(change.Action) == PendingChangeActionType.ApplyStates);
            }
        }

        public int GetPendingChangeCount()
        {
            return HasPendingChanges() ? 1 : 0;
        }

        public List<AddonChange> GetPendingChanges()
        {
            lock (lockObject)
            {
                return pendingChanges.Changes
                    .Where(change => ParseActionType(change.Action) == PendingChangeActionType.ApplyStates)
                    .Take(1)
                    .ToList();
            }
        }

        public void ClearPendingChanges()
        {
            lock (lockObject)
            {
                pendingChanges = new PendingChanges();
                markerGeneration = Guid.Empty;
                markerCleanupFailed = false;
                LastFailureKind = null;
                TryDeletePendingFile(pendingPath);
                TryDeletePendingFile(pendingBackupPath);
            }
        }

        private void LoadPendingChanges()
        {
            lock (lockObject)
            {
                var marker = ReadPendingMarker(pendingPath, errorHandler);
                pendingStateReadWasAuthoritative = marker.Authoritative;
                if (marker.Timestamp == null)
                {
                    if (!pendingStateReadWasAuthoritative)
                        LastFailureKind = PendingApplyFailureKind.PendingStorageFailed;
                    return;
                }

                ReplaceWithApplyMarkerNoLock(marker.Timestamp.Value, marker.StateStorePath);
                TrySavePendingChangesNoLock();
            }
        }

        private static (DateTime? Timestamp, string? StateStorePath, bool Authoritative)
            ReadPendingMarker(string pendingPath, IErrorHandler? errorHandler)
        {
            var backupPath = pendingPath + ".bak";
            var primaryExists = File.Exists(pendingPath);
            var backupExists = File.Exists(backupPath);
            var primaryReadable = TryReadPendingChanges(pendingPath, errorHandler, out var primary);
            var backupReadable = TryReadPendingChanges(backupPath, errorHandler, out var backup);
            var authoritative = (!primaryExists || primaryReadable) && (!backupExists || backupReadable);
            var timestamp = primary.Changes.Concat(backup.Changes).Max(change => (DateTime?)change.Timestamp);

            // Neither a legacy marker without a target nor disagreeing
            // copies prove authority to write to the current installation.
            var path = primaryReadable ? primary.StateStorePath : backup.StateStorePath;
            if (!authoritative || (primaryReadable && backupReadable &&
                (primary.Changes.Count == 0 || backup.Changes.Count == 0 ||
                 !string.Equals(primary.StateStorePath, backup.StateStorePath,
                     StringComparison.OrdinalIgnoreCase))))
            {
                path = null;
            }

            return (timestamp, path, authoritative);
        }

        private bool HasDurablyConfirmedNoPendingMarker()
        {
            lock (lockObject)
            {
                return pendingStateReadWasAuthoritative &&
                       pendingChanges.Changes.All(
                           change => ParseActionType(change.Action) !=
                                     PendingChangeActionType.ApplyStates);
            }
        }

        private void ReplaceWithApplyMarkerNoLock(DateTime timestamp, string? stateStorePath)
        {
            pendingChanges = new PendingChanges { StateStorePath = stateStorePath };
            pendingChanges.Changes.Add(new AddonChange(ApplyStatesAction, ApplyStatesTarget)
            {
                Timestamp = timestamp
            });
            markerGeneration = Guid.NewGuid();
        }

        private static bool TryReadPendingChanges(
            string path, IErrorHandler? errorHandler, out PendingChanges loaded)
        {
            loaded = new PendingChanges();
            if (!File.Exists(path))
            {
                return false;
            }

            try
            {
                var json = File.ReadAllText(path);
                if (string.IsNullOrWhiteSpace(json))
                {
                    return true;
                }

                loaded = JsonConvert.DeserializeObject<PendingChanges>(json) ?? new PendingChanges();
                loaded.Changes ??= new List<AddonChange>();
                if (loaded.Changes.RemoveAll(change => change == null) > 0)
                {
                    errorHandler?.HandleWarning(
                        $"Ignored empty pending change entries ({Path.GetFileName(path)}).",
                        "PendingChangeManager.LoadPendingChanges");
                }
                return true;
            }
            catch (Exception ex)
            {
                errorHandler?.HandleWarning(
                    $"Pending changes file could not be read ({Path.GetFileName(path)}): {ex.Message}",
                    "PendingChangeManager.LoadPendingChanges");
                return false;
            }
        }

        private bool TrySavePendingChangesNoLock()
        {
            var json = JsonConvert.SerializeObject(pendingChanges, Formatting.Indented);
            var backupSaved = TryWritePendingFile(pendingBackupPath, json);
            // On removal, leave evidence of completion in whichever copy is
            // writable. Disagreeing copies require confirmation after restart.
            var primarySaved = (backupSaved || pendingChanges.Changes.Count == 0) &&
                TryWritePendingFile(pendingPath, json);
            pendingStateReadWasAuthoritative = backupSaved && primarySaved;
            if (!pendingStateReadWasAuthoritative)
                LastFailureKind = PendingApplyFailureKind.PendingStorageFailed;
            return pendingStateReadWasAuthoritative;
        }

        private bool TryWritePendingFile(string path, string json)
        {
            try
            {
                WriteAtomic(path, json);
                return true;
            }
            catch (Exception ex)
            {
                errorHandler?.HandleError(
                    ex,
                    "PendingChangeManager.SavePendingChanges",
                    ErrorSeverity.Warning);
                return false;
            }
        }

        private static void WriteAtomic(string path, string content)
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var temporaryPath = path + ".tmp";
            File.WriteAllText(temporaryPath, content);
            if (File.Exists(path))
            {
                File.Replace(temporaryPath, path, null);
            }
            else
            {
                File.Move(temporaryPath, path);
            }
        }

        private void TryDeletePendingFile(string path)
        {
            if (!File.Exists(path))
            {
                return;
            }

            try
            {
                File.Delete(path);
            }
            catch (Exception ex)
            {
                errorHandler?.HandleWarning(
                    $"Pending changes file could not be deleted ({Path.GetFileName(path)}): {ex.Message}",
                    "PendingChangeManager.ClearPendingChanges");
            }
        }
    }

    public sealed class ChangeAppliedEventArgs : EventArgs
    {
        public AddonChange Change { get; set; } = null!;
    }

    public enum PendingApplyFailureKind
    {
        Other,
        ConflictingGameChanges,
        SubscriptionUnavailable,
        InvalidRuntimeState,
        RuntimeWriteFailed,
        TargetConfirmationRequired,
        PendingStorageFailed
    }

    public sealed class ChangeFailedEventArgs : EventArgs
    {
        public AddonChange Change { get; set; } = null!;
        public Exception Error { get; set; } = null!;
        public PendingApplyFailureKind FailureKind { get; set; }
    }
}
