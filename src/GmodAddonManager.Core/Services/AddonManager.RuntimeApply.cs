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
        // Initialize WorkshopIconResolver
        /// </summary>
        public async Task<bool> UpdateAddonStatesAsync(IProgress<(int current, int total)>? progress = null)
        {
            var result = await UpdateAddonStatesWithResultAsync(
                progress,
                allowConflictSupersede: true);
            return result.Succeeded;
        }

        internal sealed class RuntimeWriteTracker
        {
            private int _runtimeFileWritten;
            public bool RuntimeFileWritten => Volatile.Read(ref _runtimeFileWritten) != 0;
            public void MarkRuntimeFileWritten() => Interlocked.Exchange(ref _runtimeFileWritten, 1);
        }

        internal async Task<RuntimeApplyAttemptResult> UpdateAddonStatesWithResultAsync(
            IProgress<(int current, int total)>? progress = null,
            bool allowConflictSupersede = false,
            GamImportRuntimeImpact? approvedImportImpact = null,
            bool allowDeferral = true,
            RuntimeWriteTracker? runtimeWriteTracker = null)
        {
            // Capture before the first await and the running check. A later
            // enqueue may carry a newer intent even when timestamps coincide.
            var pendingAtStart = CapturePendingRuntimeApply();
            RuntimeApplyAttemptResult attemptResult;
            StateMatchResult? completedMatchResult = null;
            string? deferredQueueOperation = null;
            string? deferredConflictOperationId = null;
            string? deferredRecoveryOperationId = null;
            var detachedProgress = progress != null
                ? new DetachedProgressReporter<(int current, int total)>(
                    progress,
                    ex => SafeLogWarning($"Runtime progress callback failed: {ex.Message}", "UpdateAddonStates"))
                : null;

            await _runtimeReconcileGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (HasActiveTrial)
                    return new RuntimeApplyAttemptResult(false, "addon_trial_active");

                await SaveConfigurationImmediatelyAsync().ConfigureAwait(false);

                if (approvedImportImpact != null &&
                    !IsApprovedGamImportImpactCurrent(approvedImportImpact))
                {
                    return new RuntimeApplyAttemptResult(false, GamImportImpactChangedFailureCode);
                }

                // A confirmed runtime-only action must never become a future full-profile apply.
                if (!allowDeferral && IsGmodCurrentlyRunning())
                    return new RuntimeApplyAttemptResult(false, "gmod_running");

                if (allowDeferral && IsGmodCurrentlyRunning())
                {
                    deferredQueueOperation = "DeferRuntimeApplyIfGmodRunning";
                    deferredConflictOperationId =
                        allowConflictSupersede &&
                        configuration.PendingGamRuntimeWrite?.ConflictDetected == true
                            ? configuration.PendingGamRuntimeWrite.OperationId
                            : null;
                    attemptResult = new RuntimeApplyAttemptResult(
                        succeeded: false,
                        failureCode: "gmod_running_deferred");
                }
                else
                {
                    var result = await UpdateAddonStatesCoreAsync(
                        logEvents: true,
                        parentOperationId: null,
                        progress: detachedProgress,
                        observeExternalChanges: true,
                        allowConflictSupersede: allowConflictSupersede,
                        approvedImportImpact: approvedImportImpact,
                        allowDeferral: allowDeferral,
                        runtimeApplyAlreadyQueued: pendingAtStart.Marker != null,
                        runtimeWriteTracker: runtimeWriteTracker).ConfigureAwait(false);
                    if (result.Succeeded && result.AppliedFullConfiguration)
                    {
                        RecordCompletedFullApplyLocked(
                            pendingAtStart.Marker,
                            result.RecoveredMarkerGeneration);
                    }
                    if (!result.Succeeded)
                    {
                        // A conflict is an intentional fail-closed stop. Re-queueing
                        // it would replace the generation PendingChangeManager must
                        // clear and could overwrite GMod on the next pass.
                        if (approvedImportImpact == null &&
                            result.FailureCode != RuntimeAttributionConflictFailureCode)
                        {
                            deferredQueueOperation = result.FailureCode == "gmod_running_deferred"
                                ? "DeferRuntimeApplyIfGmodRunning"
                                : "UpdateAddonStatesWithResultAsync";
                            deferredConflictOperationId = allowConflictSupersede
                                ? result.SupersededConflictOperationId ??
                                  (configuration.PendingGamRuntimeWrite?.ConflictDetected == true
                                      ? configuration.PendingGamRuntimeWrite.OperationId
                                      : null)
                                : null;
                        }
                    }

                    // Empty target scopes and no-op writes do not replace the old
                    // journal. A successful explicit operation may still safely
                    // finalize that exact conflict while holding the runtime gate.
                    if (result.Succeeded &&
                        allowConflictSupersede &&
                        !string.IsNullOrWhiteSpace(
                            result.SupersededConflictOperationId))
                    {
                        await FinalizeRuntimeAttributionConflictCoreAsync(
                            result.SupersededConflictOperationId).ConfigureAwait(false);
                    }

                    completedMatchResult = result;
                    deferredRecoveryOperationId = result.DeferredRecoveryOperationId;
                    attemptResult = new RuntimeApplyAttemptResult(
                        result.Succeeded,
                        result.FailureCode,
                        result.AttributionConflictOperationId,
                        result.RuntimeFileWritten);
                }
            }
            finally
            {
                _runtimeReconcileGate.Release();
            }

            if (!string.IsNullOrWhiteSpace(deferredRecoveryOperationId))
            {
                await TryQueueRecoveredRuntimeApplyAsync(
                    "UpdateAddonStatesWithResult",
                    deferredRecoveryOperationId);
            }

            if (completedMatchResult != null)
            {
                CompletePendingRuntimeApply(pendingAtStart, completedMatchResult);
            }

            if (deferredQueueOperation != null)
            {
                var queued = QueueRuntimeApplyOrRemember(
                    deferredQueueOperation,
                    propagateQueueFailure: true);
                if (queued && !string.IsNullOrWhiteSpace(deferredConflictOperationId))
                {
                    await FinalizeRuntimeAttributionConflictAsync(deferredConflictOperationId);
                }
            }

            if (detachedProgress != null)
            {
                await detachedProgress.FlushAsync();
            }

            return attemptResult;
        }

        private sealed class DetachedProgressReporter<T> : IProgress<T>
        {
            private readonly IProgress<T> _inner;
            private readonly Action<Exception> _onError;
            private readonly object _gate = new object();
            private readonly Queue<T> _queue = new Queue<T>();
            private Task _drainTask = Task.CompletedTask;
            private bool _draining;

            public DetachedProgressReporter(IProgress<T> inner, Action<Exception> onError)
            {
                _inner = inner;
                _onError = onError;
            }

            public void Report(T value)
            {
                lock (_gate)
                {
                    _queue.Enqueue(value);
                    if (!_draining)
                    {
                        _draining = true;
                        _drainTask = Task.Run(DrainLoop);
                    }
                }
            }

            public async Task FlushAsync()
            {
                while (true)
                {
                    Task activeDrain;
                    lock (_gate)
                    {
                        if (!_draining && _queue.Count == 0)
                        {
                            return;
                        }
                        activeDrain = _drainTask;
                    }

                    await activeDrain;
                }
            }

            private void DrainLoop()
            {
                while (true)
                {
                    T next;
                    lock (_gate)
                    {
                        if (_queue.Count == 0)
                        {
                            _draining = false;
                            return;
                        }
                        next = _queue.Dequeue();
                    }

                    try
                    {
                        _inner.Report(next);
                    }
                    catch (Exception ex)
                    {
                        _onError(ex);
                    }
                }
            }
        }

        private void ReportProgressBestEffort<T>(
            IProgress<T>? progress,
            T value,
            string context)
        {
            if (progress == null)
            {
                return;
            }

            try
            {
                progress.Report(value);
            }
            catch (Exception ex)
            {
                SafeLogWarning($"Progress callback failed: {ex.Message}", context);
            }
        }

        internal sealed class RuntimeApplyAttemptResult
        {
            public RuntimeApplyAttemptResult(
                bool succeeded,
                string? failureCode,
                string? attributionConflictOperationId = null,
                bool runtimeFileWritten = false)
            {
                Succeeded = succeeded;
                FailureCode = failureCode;
                AttributionConflictOperationId = attributionConflictOperationId;
                RuntimeFileWritten = runtimeFileWritten;
            }

            public bool Succeeded { get; }
            public string? FailureCode { get; }
            public string? AttributionConflictOperationId { get; }
            public bool RuntimeFileWritten { get; }
        }

        private sealed class AssetResolution
        {
            public Asset? Asset { get; set; }
            public string? ResolvedId { get; set; }
            public string? LabelCode { get; set; }
            public string? DisplayName { get; set; }
            public string? ResolveMethod { get; set; }
            public string? ErrorCode { get; set; }

            public bool IsResolved => Asset != null;
        }

        private static string NormalizeAssetLabel(string label, out string? methodDetail)
        {
            var trimmed = label.Trim();
            methodDetail = null;

            const string assetPrefix = "asset ";
            if (trimmed.StartsWith(assetPrefix, StringComparison.OrdinalIgnoreCase))
            {
                methodDetail = "label_normalized:strip_prefix(Asset )";
                trimmed = trimmed.Substring(assetPrefix.Length).Trim();
            }

            return trimmed;
        }

        private static string GetAssetLabelCode(string label)
        {
            var normalized = NormalizeAssetLabel(label, out _);
            return normalized.Trim();
        }

        private AssetResolution ResolveAssetReference(string? assetId, string? assetLabel)
        {
            if (string.IsNullOrWhiteSpace(assetId) && string.IsNullOrWhiteSpace(assetLabel))
            {
                return new AssetResolution();
            }

            if (!string.IsNullOrWhiteSpace(assetId))
            {
                var matches = configuration.Assets
                    .Where(a => string.Equals(a.Id, assetId, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (matches.Count == 1)
                {
                    var asset = matches[0];
                    return new AssetResolution
                    {
                        Asset = asset,
                        ResolvedId = asset.Id,
                        LabelCode = GetAssetLabelCode(asset.Name),
                        DisplayName = asset.Name,
                        ResolveMethod = "id"
                    };
                }

                return new AssetResolution
                {
                    ResolvedId = assetId.Trim(),
                    LabelCode = assetId.Trim(),
                    ResolveMethod = "id",
                    ErrorCode = matches.Count > 1 ? "asset_resolve_ambiguous:id" : "asset_not_found:id"
                };
            }

            var rawLabel = assetLabel?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(rawLabel))
            {
                return new AssetResolution { ErrorCode = "asset_label_missing" };
            }

            var matchesByName = configuration.Assets
                .Where(a => string.Equals(a.Name, rawLabel, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (matchesByName.Count == 1)
            {
                var asset = matchesByName[0];
                return new AssetResolution
                {
                    Asset = asset,
                    ResolvedId = asset.Id,
                    LabelCode = GetAssetLabelCode(asset.Name),
                    DisplayName = asset.Name,
                    ResolveMethod = "label_exact"
                };
            }

            if (matchesByName.Count > 1)
            {
                return new AssetResolution
                {
                    LabelCode = GetAssetLabelCode(rawLabel),
                    ResolveMethod = "label_exact",
                    ErrorCode = "asset_resolve_ambiguous:label_exact"
                };
            }

            var matchesById = configuration.Assets
                .Where(a => string.Equals(a.Id, rawLabel, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (matchesById.Count == 1)
            {
                var asset = matchesById[0];
                return new AssetResolution
                {
                    Asset = asset,
                    ResolvedId = asset.Id,
                    LabelCode = GetAssetLabelCode(asset.Name),
                    DisplayName = asset.Name,
                    ResolveMethod = "label_id"
                };
            }

            if (matchesById.Count > 1)
            {
                return new AssetResolution
                {
                    LabelCode = GetAssetLabelCode(rawLabel),
                    ResolveMethod = "label_id",
                    ErrorCode = "asset_resolve_ambiguous:label_id"
                };
            }

            var matchesByCode = configuration.Assets
                .Where(a => string.Equals(GetAssetLabelCode(a.Name), rawLabel, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (matchesByCode.Count == 1)
            {
                var asset = matchesByCode[0];
                return new AssetResolution
                {
                    Asset = asset,
                    ResolvedId = asset.Id,
                    LabelCode = GetAssetLabelCode(asset.Name),
                    DisplayName = asset.Name,
                    ResolveMethod = "label_code"
                };
            }

            if (matchesByCode.Count > 1)
            {
                return new AssetResolution
                {
                    LabelCode = GetAssetLabelCode(rawLabel),
                    ResolveMethod = "label_code",
                    ErrorCode = "asset_resolve_ambiguous:label_code"
                };
            }

            var normalized = NormalizeAssetLabel(rawLabel, out var normalizeMethod);
            if (!string.Equals(normalized, rawLabel, StringComparison.Ordinal))
            {
                var matchesByNormalizedName = configuration.Assets
                    .Where(a => string.Equals(a.Name, normalized, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (matchesByNormalizedName.Count == 1)
                {
                    var asset = matchesByNormalizedName[0];
                    return new AssetResolution
                    {
                        Asset = asset,
                        ResolvedId = asset.Id,
                        LabelCode = GetAssetLabelCode(asset.Name),
                        DisplayName = asset.Name,
                        ResolveMethod = normalizeMethod ?? "label_normalized"
                    };
                }

                if (matchesByNormalizedName.Count > 1)
                {
                    return new AssetResolution
                    {
                        LabelCode = GetAssetLabelCode(normalized),
                        ResolveMethod = normalizeMethod ?? "label_normalized",
                        ErrorCode = "asset_resolve_ambiguous:label_normalized"
                    };
                }

                var matchesByNormalizedId = configuration.Assets
                    .Where(a => string.Equals(a.Id, normalized, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (matchesByNormalizedId.Count == 1)
                {
                    var asset = matchesByNormalizedId[0];
                    return new AssetResolution
                    {
                        Asset = asset,
                        ResolvedId = asset.Id,
                        LabelCode = GetAssetLabelCode(asset.Name),
                        DisplayName = asset.Name,
                        ResolveMethod = (normalizeMethod ?? "label_normalized") + ":id"
                    };
                }

                if (matchesByNormalizedId.Count > 1)
                {
                    return new AssetResolution
                    {
                        LabelCode = GetAssetLabelCode(normalized),
                        ResolveMethod = (normalizeMethod ?? "label_normalized") + ":id",
                        ErrorCode = "asset_resolve_ambiguous:label_normalized"
                    };
                }

                var matchesByNormalizedCode = configuration.Assets
                    .Where(a => string.Equals(GetAssetLabelCode(a.Name), normalized, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (matchesByNormalizedCode.Count == 1)
                {
                    var asset = matchesByNormalizedCode[0];
                    return new AssetResolution
                    {
                        Asset = asset,
                        ResolvedId = asset.Id,
                        LabelCode = GetAssetLabelCode(asset.Name),
                        DisplayName = asset.Name,
                        ResolveMethod = (normalizeMethod ?? "label_normalized") + ":code"
                    };
                }

                if (matchesByNormalizedCode.Count > 1)
                {
                    return new AssetResolution
                    {
                        LabelCode = GetAssetLabelCode(normalized),
                        ResolveMethod = (normalizeMethod ?? "label_normalized") + ":code",
                        ErrorCode = "asset_resolve_ambiguous:label_normalized"
                    };
                }

                return new AssetResolution
                {
                    LabelCode = GetAssetLabelCode(normalized),
                    ResolveMethod = normalizeMethod ?? "label_normalized",
                    ErrorCode = "asset_not_found:label_normalized"
                };
            }

            return new AssetResolution
            {
                LabelCode = GetAssetLabelCode(rawLabel),
                ResolveMethod = "label_exact",
                ErrorCode = "asset_not_found:label_exact"
            };
        }

        private static string? BuildAssetResolutionError(AssetResolution fromAsset, AssetResolution toAsset)
        {
            if (fromAsset.ErrorCode == null && toAsset.ErrorCode == null)
            {
                return null;
            }

            if (fromAsset.ErrorCode != null && toAsset.ErrorCode != null)
            {
                return $"from_{fromAsset.ErrorCode};to_{toAsset.ErrorCode}";
            }

            if (fromAsset.ErrorCode != null)
            {
                return $"from_{fromAsset.ErrorCode}";
            }

            return $"to_{toAsset.ErrorCode}";
        }

        public bool LogTaskStart(
            string taskId,
            out string? errorCode,
            string? note = null,
            string? fromAssetId = null,
            string? fromAssetLabel = null,
            string? toAssetId = null,
            string? toAssetLabel = null)
        {
            errorCode = null;
            if (string.IsNullOrWhiteSpace(taskId))
            {
                errorCode = "task_id_missing";
                return false;
            }

            var snapshot = CaptureState();
            var beforeHash = ComputeStateHash(snapshot);
            var fromAsset = ResolveAssetReference(fromAssetId, fromAssetLabel);
            var toAsset = ResolveAssetReference(toAssetId, toAssetLabel);
            errorCode = BuildAssetResolutionError(fromAsset, toAsset);

            var resolvedFromId = fromAsset.ResolvedId ?? fromAssetId;
            var resolvedFromLabel = fromAsset.LabelCode ?? (string.IsNullOrWhiteSpace(fromAssetLabel) ? null : GetAssetLabelCode(fromAssetLabel));
            var resolvedFromDisplay = fromAsset.DisplayName;
            var resolvedToId = toAsset.ResolvedId ?? toAssetId;
            var resolvedToLabel = toAsset.LabelCode ?? (string.IsNullOrWhiteSpace(toAssetLabel) ? null : GetAssetLabelCode(toAssetLabel));
            var resolvedToDisplay = toAsset.DisplayName;

            var fromAssetIds = string.IsNullOrWhiteSpace(resolvedFromId) ? null : new List<string> { resolvedFromId };
            var fromAssetLabels = string.IsNullOrWhiteSpace(resolvedFromLabel) ? null : new List<string> { resolvedFromLabel };
            var fromAssetDisplayNames = string.IsNullOrWhiteSpace(resolvedFromDisplay) ? null : new List<string> { resolvedFromDisplay };
            var expectedSnapshot = CaptureExpectedStateSnapshotForAsset(resolvedToId);
            var expectedHash = expectedSnapshot != null ? ComputeStateHash(expectedSnapshot) : null;

            LogExperimentEvent(
                "TaskStart",
                eventScope: "external",
                targetId: taskId,
                result: errorCode == null ? "start" : "fail",
                beforeHash: beforeHash,
                expectedHash: expectedHash,
                errorCode: errorCode,
                note: note,
                taskIdOverride: taskId,
                fromAssetIds: fromAssetIds,
                fromAssetLabels: fromAssetLabels,
                fromAssetDisplayNames: fromAssetDisplayNames,
                toAssetId: resolvedToId,
                toAssetLabel: resolvedToLabel,
                toAssetDisplayName: resolvedToDisplay,
                stateHashScope: snapshot.Source,
                expectedHashScope: expectedSnapshot?.Source,
                fromAssetResolveMethod: fromAsset.ResolveMethod,
                toAssetResolveMethod: toAsset.ResolveMethod);

            return errorCode == null;
        }

        public bool LogTaskEnd(
            string taskId,
            out string? errorCode,
            string? expectedHash = null,
            bool? taskSuccess = null,
            string? note = null,
            string? fromAssetId = null,
            string? fromAssetLabel = null,
            string? toAssetId = null,
            string? toAssetLabel = null)
        {
            errorCode = null;
            if (string.IsNullOrWhiteSpace(taskId))
            {
                errorCode = "task_id_missing";
                return false;
            }

            var snapshot = CaptureState();
            var finalHash = ComputeStateHash(snapshot);
            var success = taskSuccess;
            var fromAsset = ResolveAssetReference(fromAssetId, fromAssetLabel);
            var toAsset = ResolveAssetReference(toAssetId, toAssetLabel);
            errorCode = BuildAssetResolutionError(fromAsset, toAsset);

            var resolvedFromId = fromAsset.ResolvedId ?? fromAssetId;
            var resolvedFromLabel = fromAsset.LabelCode ?? (string.IsNullOrWhiteSpace(fromAssetLabel) ? null : GetAssetLabelCode(fromAssetLabel));
            var resolvedFromDisplay = fromAsset.DisplayName;
            var resolvedToId = toAsset.ResolvedId ?? toAssetId;
            var resolvedToLabel = toAsset.LabelCode ?? (string.IsNullOrWhiteSpace(toAssetLabel) ? null : GetAssetLabelCode(toAssetLabel));
            var resolvedToDisplay = toAsset.DisplayName;
            var fromAssetIds = string.IsNullOrWhiteSpace(resolvedFromId) ? null : new List<string> { resolvedFromId };
            var fromAssetLabels = string.IsNullOrWhiteSpace(resolvedFromLabel) ? null : new List<string> { resolvedFromLabel };
            var fromAssetDisplayNames = string.IsNullOrWhiteSpace(resolvedFromDisplay) ? null : new List<string> { resolvedFromDisplay };
            var resolvedExpectedHash = expectedHash;
            AddonStateSnapshot? expectedSnapshot = null;

            if (string.IsNullOrWhiteSpace(resolvedExpectedHash) && !string.IsNullOrWhiteSpace(resolvedToId))
            {
                expectedSnapshot = CaptureExpectedStateSnapshotForAsset(resolvedToId);
                resolvedExpectedHash = expectedSnapshot != null ? ComputeStateHash(expectedSnapshot) : null;
            }

            if (!string.IsNullOrWhiteSpace(resolvedExpectedHash) && !success.HasValue)
            {
                success = string.Equals(finalHash, resolvedExpectedHash, StringComparison.Ordinal);
            }

            var result = errorCode != null
                ? "fail"
                : (success.HasValue ? (success.Value ? "success" : "fail") : "end");

            LogExperimentEvent(
                "TaskEnd",
                eventScope: "external",
                targetId: taskId,
                result: result,
                afterHash: finalHash,
                expectedHash: resolvedExpectedHash,
                taskSuccess: success,
                finalHash: finalHash,
                errorCode: errorCode,
                note: note,
                taskIdOverride: taskId,
                fromAssetIds: fromAssetIds,
                fromAssetLabels: fromAssetLabels,
                fromAssetDisplayNames: fromAssetDisplayNames,
                toAssetId: resolvedToId,
                toAssetLabel: resolvedToLabel,
                toAssetDisplayName: resolvedToDisplay,
                stateHashScope: snapshot.Source,
                expectedHashScope: expectedSnapshot?.Source,
                fromAssetResolveMethod: fromAsset.ResolveMethod,
                toAssetResolveMethod: toAsset.ResolveMethod);

            return errorCode == null;
        }

        public bool LogBlSwitchStart(
            out string? errorCode,
            string? blMethod = null,
            string? note = null,
            string? fromAssetId = null,
            string? fromAssetLabel = null,
            string? toAssetId = null,
            string? toAssetLabel = null)
        {
            errorCode = null;
            var snapshot = CaptureState();
            var beforeHash = ComputeStateHash(snapshot);
            var fromAsset = ResolveAssetReference(fromAssetId, fromAssetLabel);
            var toAsset = ResolveAssetReference(toAssetId, toAssetLabel);
            errorCode = BuildAssetResolutionError(fromAsset, toAsset);

            var resolvedFromId = fromAsset.ResolvedId ?? fromAssetId;
            var resolvedFromLabel = fromAsset.LabelCode ?? (string.IsNullOrWhiteSpace(fromAssetLabel) ? null : GetAssetLabelCode(fromAssetLabel));
            var resolvedFromDisplay = fromAsset.DisplayName;
            var resolvedToId = toAsset.ResolvedId ?? toAssetId;
            var resolvedToLabel = toAsset.LabelCode ?? (string.IsNullOrWhiteSpace(toAssetLabel) ? null : GetAssetLabelCode(toAssetLabel));
            var resolvedToDisplay = toAsset.DisplayName;
            var fromAssetIds = string.IsNullOrWhiteSpace(resolvedFromId) ? null : new List<string> { resolvedFromId };
            var fromAssetLabels = string.IsNullOrWhiteSpace(resolvedFromLabel) ? null : new List<string> { resolvedFromLabel };
            var fromAssetDisplayNames = string.IsNullOrWhiteSpace(resolvedFromDisplay) ? null : new List<string> { resolvedFromDisplay };

            LogExperimentEvent(
                "BlSwitchStart",
                eventScope: "external",
                targetId: blMethod ?? "bl",
                result: errorCode == null ? "start" : "fail",
                beforeHash: beforeHash,
                blMethod: blMethod,
                note: note,
                errorCode: errorCode,
                fromAssetIds: fromAssetIds,
                fromAssetLabels: fromAssetLabels,
                fromAssetDisplayNames: fromAssetDisplayNames,
                toAssetId: resolvedToId,
                toAssetLabel: resolvedToLabel,
                toAssetDisplayName: resolvedToDisplay,
                stateHashScope: snapshot.Source,
                fromAssetResolveMethod: fromAsset.ResolveMethod,
                toAssetResolveMethod: toAsset.ResolveMethod);

            return errorCode == null;
        }

        public bool LogBlSwitchEnd(
            out string? errorCode,
            string? blMethod = null,
            string? expectedHash = null,
            bool? success = null,
            string? note = null,
            string? fromAssetId = null,
            string? fromAssetLabel = null,
            string? toAssetId = null,
            string? toAssetLabel = null)
        {
            errorCode = null;
            var snapshot = CaptureState();
            var finalHash = ComputeStateHash(snapshot);
            var resolved = success;
            var fromAsset = ResolveAssetReference(fromAssetId, fromAssetLabel);
            var toAsset = ResolveAssetReference(toAssetId, toAssetLabel);
            errorCode = BuildAssetResolutionError(fromAsset, toAsset);

            var resolvedFromId = fromAsset.ResolvedId ?? fromAssetId;
            var resolvedFromLabel = fromAsset.LabelCode ?? (string.IsNullOrWhiteSpace(fromAssetLabel) ? null : GetAssetLabelCode(fromAssetLabel));
            var resolvedFromDisplay = fromAsset.DisplayName;
            var resolvedToId = toAsset.ResolvedId ?? toAssetId;
            var resolvedToLabel = toAsset.LabelCode ?? (string.IsNullOrWhiteSpace(toAssetLabel) ? null : GetAssetLabelCode(toAssetLabel));
            var resolvedToDisplay = toAsset.DisplayName;
            var fromAssetIds = string.IsNullOrWhiteSpace(resolvedFromId) ? null : new List<string> { resolvedFromId };
            var fromAssetLabels = string.IsNullOrWhiteSpace(resolvedFromLabel) ? null : new List<string> { resolvedFromLabel };
            var fromAssetDisplayNames = string.IsNullOrWhiteSpace(resolvedFromDisplay) ? null : new List<string> { resolvedFromDisplay };
            var resolvedExpectedHash = expectedHash;
            AddonStateSnapshot? expectedSnapshot = null;

            if (string.IsNullOrWhiteSpace(resolvedExpectedHash) && !string.IsNullOrWhiteSpace(resolvedToId))
            {
                expectedSnapshot = CaptureExpectedStateSnapshotForAsset(resolvedToId);
                resolvedExpectedHash = expectedSnapshot != null ? ComputeStateHash(expectedSnapshot) : null;
            }

            if (!string.IsNullOrWhiteSpace(resolvedExpectedHash) && !resolved.HasValue)
            {
                resolved = string.Equals(finalHash, resolvedExpectedHash, StringComparison.Ordinal);
            }

            var result = errorCode != null
                ? "fail"
                : (resolved.HasValue ? (resolved.Value ? "success" : "fail") : "end");

            LogExperimentEvent(
                "BlSwitchEnd",
                eventScope: "external",
                targetId: blMethod ?? "bl",
                result: result,
                afterHash: finalHash,
                expectedHash: resolvedExpectedHash,
                finalHash: finalHash,
                blMethod: blMethod,
                note: note,
                errorCode: errorCode,
                fromAssetIds: fromAssetIds,
                fromAssetLabels: fromAssetLabels,
                fromAssetDisplayNames: fromAssetDisplayNames,
                toAssetId: resolvedToId,
                toAssetLabel: resolvedToLabel,
                toAssetDisplayName: resolvedToDisplay,
                stateHashScope: snapshot.Source,
                expectedHashScope: expectedSnapshot?.Source,
                fromAssetResolveMethod: fromAsset.ResolveMethod,
                toAssetResolveMethod: toAsset.ResolveMethod);

            return errorCode == null;
        }

        private sealed class StateMatchResult
        {
            public StateMatchResult(
                AddonStateSnapshot snapshot,
                AddonStateSnapshot expectedSnapshot,
                bool matched,
                long durationMs,
                ExperimentEventMetrics? metrics)
            {
                Snapshot = snapshot;
                ExpectedSnapshot = expectedSnapshot;
                Matched = matched;
                DurationMs = durationMs;
                Metrics = metrics;
            }

            public AddonStateSnapshot Snapshot { get; }
            public AddonStateSnapshot ExpectedSnapshot { get; }
            public bool Matched { get; }
            public long DurationMs { get; }
            public ExperimentEventMetrics? Metrics { get; }
            public bool RuntimeWriteSucceeded { get; set; } = true;
            public bool RuntimeFileWritten { get; set; }
            public bool AppliedFullConfiguration { get; set; }
            public Guid? RecoveredMarkerGeneration { get; set; }
            public string? DeferredRecoveryOperationId { get; set; }
            public string? FailureCode { get; set; }
            public string? AttributionConflictOperationId { get; set; }
            public string? SupersededConflictOperationId { get; set; }
            public bool Succeeded =>
                Matched &&
                RuntimeWriteSucceeded &&
                string.IsNullOrWhiteSpace(FailureCode);
        }

        private sealed class LinkOperationMetrics
        {
            private long hardlinkCount;
            private long junctionCount;
            private long copyBytes;
            private long filesTouched;

            public void RecordHardlink()
            {
                Interlocked.Increment(ref hardlinkCount);
                Interlocked.Increment(ref filesTouched);
            }

            public void RecordJunction()
            {
                Interlocked.Increment(ref junctionCount);
                Interlocked.Increment(ref filesTouched);
            }

            public void RecordCopy(long bytes)
            {
                Interlocked.Add(ref copyBytes, bytes);
                Interlocked.Increment(ref filesTouched);
            }

            public ExperimentEventMetrics? ToEventMetrics()
            {
                var hardlinks = (int)Interlocked.Read(ref hardlinkCount);
                var junctions = (int)Interlocked.Read(ref junctionCount);
                var copies = Interlocked.Read(ref copyBytes);
                var files = (int)Interlocked.Read(ref filesTouched);

                if (hardlinks == 0 && junctions == 0 && copies == 0 && files == 0)
                {
                    return null;
                }

                return new ExperimentEventMetrics
                {
                    LinkCreatedHardlinkCount = hardlinks,
                    LinkCreatedJunctionCount = junctions,
                    CopyBytes = copies,
                    FilesTouchedCount = files
                };
            }
        }

        private async Task<(bool Succeeded, string? FailureCode, bool RuntimeFileWritten)> ApplyAddonStateStoreBulkAsync(
            Dictionary<string, bool> expectedStates,
            bool allowConflictSupersede,
            bool allowDeferral = true,
            bool scoped = false,
            RuntimeWriteTracker? runtimeWriteTracker = null)
        {
            if (expectedStates == null || expectedStates.Count == 0)
            {
                return (true, null, false);
            }

            if (gmodAddonStateStore == null)
            {
                errorHandler.HandleWarning(
                    "Garry's Mod settings path is unknown; addonnomount.txt will not be updated.",
                    "UpdateAddonStates");
                return (false, null, false);
            }

            if (IsGmodCurrentlyRunning())
            {
                return (false, allowDeferral ? "gmod_running_deferred" : "gmod_running", false);
            }

            var filteredStates = expectedStates
                .Where(kvp => IsWorkshopNumericId(kvp.Key))
                .ToDictionary(kvp => kvp.Key, kvp => kvp.Value, StringComparer.Ordinal);

            if (filteredStates.Count == 0)
            {
                return (true, null, false);
            }

            return await ExecuteJournaledRuntimeWriteAsync(
                filteredStates,
                () => gmodAddonStateStore.SetEnabledBulk(filteredStates),
                "UpdateAddonStates",
                oneTime: scoped || !allowDeferral,
                runtimeWriteTracker: runtimeWriteTracker).ConfigureAwait(false);
        }

        private bool TryPersistSingleAddonRuntimeState(string addonId, bool enabled, string operationName)
        {
            if (HasActiveTrial)
                return false;

            if (IsGmodCurrentlyRunning())
            {
                return false;
            }

            if (gmodAddonStateStore == null)
            {
                errorHandler.HandleWarning("Garry's Mod settings path is unknown; addonnomount.txt will not be updated.", operationName);
                return false;
            }

            var target = new Dictionary<string, bool>(StringComparer.Ordinal)
            {
                [addonId] = enabled
            };
            var (succeeded, _, _) = Task.Run(() => ExecuteJournaledRuntimeWriteAsync(
                target,
                () => gmodAddonStateStore.SetEnabled(addonId, enabled),
                operationName)).GetAwaiter().GetResult();
            return succeeded;
        }

        private async Task<(bool Succeeded, string? FailureCode, bool RuntimeFileWritten)> ExecuteJournaledRuntimeWriteAsync(
            IReadOnlyDictionary<string, bool> targetStates,
            Func<bool> writeRuntimeState,
            string operationName,
            string? restoreSourceHash = null,
            bool oneTime = false,
            RuntimeWriteTracker? runtimeWriteTracker = null)
        {
            if (gmodAddonStateStore == null)
            {
                return (false, null, false);
            }

            lock (_saveLock)
            {
                if (_configurationRollbackFaulted)
                {
                    errorHandler.HandleWarning(
                        "Configuration rollback fault is active; refusing to update addonnomount.txt until configuration is reloaded.",
                        operationName);
                    return (false, "configuration_rollback_faulted", false);
                }
            }

            AddonMountSnapshot beforeSnapshot;
            try
            {
                beforeSnapshot = gmodAddonStateStore.ReadSnapshot();
            }
            catch (Exception ex)
            {
                errorHandler.HandleWarning(
                    $"Failed to read addonnomount.txt before GAM runtime write: {ex.Message}",
                    operationName);
                return (false, null, false);
            }

            if (!beforeSnapshot.IsValidFormat)
            {
                errorHandler.HandleWarning(
                    "Refusing to write malformed addonnomount.txt; attribution baseline was not advanced.",
                    operationName);
                return (false, "runtime_state_invalid", false);
            }

            if (restoreSourceHash != null && beforeSnapshot.SemanticHash != restoreSourceHash)
            {
                return (false, "environment_changed", false);
            }

            var disabledBefore = new HashSet<string>(
                beforeSnapshot.DisabledIds,
                StringComparer.Ordinal);
            var previousStates = targetStates.Keys.ToDictionary(
                id => id,
                id => !disabledBefore.Contains(id),
                StringComparer.Ordinal);
            PendingGamRuntimeWrite? previousPendingWrite;
            var pendingIntent = gmodDisabledAddonReconciliationService.CreatePendingWrite(
                targetStates,
                previousStates,
                DateTime.UtcNow,
                gmodAddonStateStore.NoMountFilePath);
            pendingIntent.IsOneTimeApply = oneTime || restoreSourceHash != null;
            lock (_saveLock)
            {
                if (_configurationRollbackFaulted)
                {
                    errorHandler.HandleWarning(
                        "Configuration rollback fault is active; refusing to update addonnomount.txt until configuration is reloaded.",
                        operationName);
                    return (false, "configuration_rollback_faulted", false);
                }

                previousPendingWrite = configuration.PendingGamRuntimeWrite;
                configuration.PendingGamRuntimeWrite = pendingIntent;
            }

            try
            {
                await SaveRuntimeJournalConfigurationImmediatelyAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                lock (_saveLock)
                {
                    configuration.PendingGamRuntimeWrite = previousPendingWrite;
                }
                errorHandler.HandleWarning(
                    $"Could not journal GAM runtime write; addonnomount.txt was not changed: {ex.Message}",
                    operationName);
                return (false, null, false);
            }

            bool persisted;
            try
            {
                persisted = writeRuntimeState();
            }
            catch (Exception ex)
            {
                persisted = false;
                errorHandler.HandleWarning(
                    $"Failed to update addonnomount.txt: {ex.Message}",
                    operationName);
            }

            if (!persisted)
            {
                // Keep the already-durable intent. Recovery can prove that the
                // pre-write state survived, queue the still-durable desired state,
                // and avoid misclassifying it as a GMod-originated transition.
                errorHandler.HandleWarning(
                    "Failed to persist addon states to addonnomount.txt; attribution baseline was not advanced.",
                    operationName);
                return (false, null, false);
            }

            // Record the physical file mutation immediately on the caller's tracker so any
            // subsequent exception (observer, journal finalization, state match, or logging)
            // can never erase the fact that addonnomount.txt already changed.
            runtimeWriteTracker?.MarkRuntimeFileWritten();

            // addonnomount.txt has already been written. Any subsequent observer or
            // journal-finalization failure must report RuntimeFileWritten = true so
            // callers (such as .gam import Undo scoping) know the runtime file changed.
            try
            {
                RuntimeWriteObserver?.Invoke(
                    targetStates.ToDictionary(
                        entry => entry.Key,
                        entry => entry.Value,
                        StringComparer.Ordinal));
            }
            catch (Exception ex) when (FindStrictLinkModeException(ex) == null)
            {
                SafeLogWarning(
                    $"GAM changed addonnomount.txt but a post-write observer failed before journal finalization: {ex.Message}",
                    operationName);
                return (false, "runtime_journal_finalize_failed", true);
            }

            RuntimeJournalSnapshot journalBeforeFinalize;
            lock (_saveLock)
            {
                journalBeforeFinalize = CaptureRuntimeJournalSnapshot(configuration);
                gmodDisabledAddonReconciliationService.RecordSuccessfulGamWrite(
                    configuration,
                    targetStates,
                    DateTime.UtcNow,
                    gmodAddonStateStore.NoMountFilePath);
            }
            try
            {
                await SaveRuntimeJournalConfigurationImmediatelyAsync().ConfigureAwait(false);
                return (true, null, true);
            }
            catch (Exception ex)
            {
                // Runtime already changed. Restore only journal/attribution fields so
                // concurrent Level-1 configuration mutations are never overwritten.
                lock (_saveLock)
                {
                    RestoreRuntimeJournalSnapshot(configuration, journalBeforeFinalize, pendingIntent);
                }
                SafeLogWarning(
                    $"GAM changed addonnomount.txt but could not finalize its attribution journal: {ex.Message}",
                    operationName);
                return (false, "runtime_journal_finalize_failed", true);
            }
        }

        private sealed class RuntimeJournalSnapshot
        {
            public bool GamAppliedRuntimeBaselineInitialized { get; set; }
            public Dictionary<string, bool> LastGamAppliedAddonStates { get; set; } = new(StringComparer.Ordinal);
            public DateTime? LastGamAppliedRuntimeAtUtc { get; set; }
            public string? LastGamAppliedStateStorePath { get; set; }
            public bool GmodObservationBaselineInitialized { get; set; }
            public Dictionary<string, bool> LastObservedGmodAddonStates { get; set; } = new(StringComparer.Ordinal);
            public DateTime? LastObservedGmodRuntimeAtUtc { get; set; }
            public string? LastObservedGmodStateStorePath { get; set; }
            public PendingMembershipApply? PendingMembershipApply { get; set; }
            public Dictionary<string, string>? PendingNewSubscriptionPaths { get; set; }
        }

        private static RuntimeJournalSnapshot CaptureRuntimeJournalSnapshot(Configuration target)
        {
            var retry = target.PathState?.PendingMembershipApply;
            var retryCopy = retry == null
                ? null
                : new PendingMembershipApply
                {
                    StateStorePath = retry.StateStorePath,
                    LastGamAppliedRuntimeAtUtc = retry.LastGamAppliedRuntimeAtUtc,
                    TargetStates = retry.TargetStates == null
                        ? new Dictionary<string, bool>(StringComparer.Ordinal)
                        : new Dictionary<string, bool>(retry.TargetStates, StringComparer.Ordinal)
                };
            var pendingSubs = target.PathState?.PendingNewSubscriptionPaths;
            var pendingSubsCopy = pendingSubs == null
                ? null
                : new Dictionary<string, string>(pendingSubs, StringComparer.Ordinal);

            return new RuntimeJournalSnapshot
            {
                GamAppliedRuntimeBaselineInitialized = target.GamAppliedRuntimeBaselineInitialized,
                LastGamAppliedAddonStates = new Dictionary<string, bool>(
                    target.LastGamAppliedAddonStates,
                    StringComparer.Ordinal),
                LastGamAppliedRuntimeAtUtc = target.LastGamAppliedRuntimeAtUtc,
                LastGamAppliedStateStorePath = target.LastGamAppliedStateStorePath,
                GmodObservationBaselineInitialized = target.GmodObservationBaselineInitialized,
                LastObservedGmodAddonStates = new Dictionary<string, bool>(
                    target.LastObservedGmodAddonStates,
                    StringComparer.Ordinal),
                LastObservedGmodRuntimeAtUtc = target.LastObservedGmodRuntimeAtUtc,
                LastObservedGmodStateStorePath = target.LastObservedGmodStateStorePath,
                PendingMembershipApply = retryCopy,
                PendingNewSubscriptionPaths = pendingSubsCopy
            };
        }

        private static void RestoreRuntimeJournalSnapshot(
            Configuration target,
            RuntimeJournalSnapshot snapshot,
            PendingGamRuntimeWrite durablePendingIntent)
        {
            target.GamAppliedRuntimeBaselineInitialized = snapshot.GamAppliedRuntimeBaselineInitialized;
            target.LastGamAppliedAddonStates = new Dictionary<string, bool>(
                snapshot.LastGamAppliedAddonStates,
                StringComparer.Ordinal);
            target.LastGamAppliedRuntimeAtUtc = snapshot.LastGamAppliedRuntimeAtUtc;
            target.LastGamAppliedStateStorePath = snapshot.LastGamAppliedStateStorePath;
            target.GmodObservationBaselineInitialized = snapshot.GmodObservationBaselineInitialized;
            target.LastObservedGmodAddonStates = new Dictionary<string, bool>(
                snapshot.LastObservedGmodAddonStates,
                StringComparer.Ordinal);
            target.LastObservedGmodRuntimeAtUtc = snapshot.LastObservedGmodRuntimeAtUtc;
            target.LastObservedGmodStateStorePath = snapshot.LastObservedGmodStateStorePath;
            target.PendingGamRuntimeWrite = durablePendingIntent;
            if (target.PathState != null)
            {
                target.PathState.PendingMembershipApply = snapshot.PendingMembershipApply;
                target.PathState.PendingNewSubscriptionPaths = snapshot.PendingNewSubscriptionPaths;
            }
        }

        private async Task<StateMatchResult> UpdateAddonStatesInternalAsync(
            bool logEvents,
            string? parentOperationId = null,
            IProgress<(int current, int total)>? progress = null,
            bool observeExternalChanges = true,
            bool allowConflictSupersede = true)
        {
            var pendingAtStart = CapturePendingRuntimeApply();
            StateMatchResult result;
            string? deferredConflictOperationId = null;
            var shouldDeferQueue = false;
            var detachedProgress = progress != null
                ? new DetachedProgressReporter<(int current, int total)>(
                    progress,
                    ex => SafeLogWarning($"Runtime progress callback failed: {ex.Message}", "UpdateAddonStates"))
                : null;

            await _runtimeReconcileGate.WaitAsync();
            try
            {
                result = await UpdateAddonStatesCoreAsync(
                    logEvents,
                    parentOperationId,
                    detachedProgress,
                    observeExternalChanges,
                    allowConflictSupersede,
                    runtimeApplyAlreadyQueued: pendingAtStart.Marker != null);
                if (result.Succeeded && result.AppliedFullConfiguration)
                {
                    RecordCompletedFullApplyLocked(
                        pendingAtStart.Marker,
                        result.RecoveredMarkerGeneration);
                }
                if (!result.Succeeded && result.FailureCode == "gmod_running_deferred")
                {
                    shouldDeferQueue = true;
                    deferredConflictOperationId =
                        allowConflictSupersede &&
                        configuration.PendingGamRuntimeWrite?.ConflictDetected == true
                            ? configuration.PendingGamRuntimeWrite.OperationId
                            : null;
                }
            }
            finally
            {
                _runtimeReconcileGate.Release();
            }

            if (!string.IsNullOrWhiteSpace(result.DeferredRecoveryOperationId))
            {
                await TryQueueRecoveredRuntimeApplyAsync(
                    "UpdateAddonStatesInternal",
                    result.DeferredRecoveryOperationId);
            }

            CompletePendingRuntimeApply(pendingAtStart, result);

            if (shouldDeferQueue)
            {
                var queued = QueueRuntimeApplyOrRemember(
                    "DeferRuntimeApplyIfGmodRunning",
                    propagateQueueFailure: true);
                if (queued && !string.IsNullOrWhiteSpace(deferredConflictOperationId))
                {
                    await FinalizeRuntimeAttributionConflictAsync(deferredConflictOperationId);
                }
            }

            if (detachedProgress != null)
            {
                await detachedProgress.FlushAsync();
            }

            return result;
        }

        private async Task<StateMatchResult> UpdateAddonStatesCoreAsync(
            bool logEvents,
            string? parentOperationId,
            IProgress<(int current, int total)>? progress,
            bool observeExternalChanges,
            bool allowConflictSupersede = true,
            GamImportRuntimeImpact? approvedImportImpact = null,
            ISet<string>? runtimeScope = null,
            bool allowDeferral = true,
            bool runtimeApplyAlreadyQueued = false,
            RuntimeWriteTracker? runtimeWriteTracker = null)
        {
            if (HasActiveTrial)
                throw new InvalidOperationException("Restore the addon trial before applying addon states.");

            if (!TryGetSubscribedAddonIdSet(
                    "UpdateAddonStates",
                    out var subscribedAddonIds))
            {
                errorHandler.HandleWarning(
                    "Steam subscription state is unavailable; runtime addon state was not changed.",
                    "UpdateAddonStates");
                var unavailableActual = CaptureState();
                var unavailableExpected = BuildSnapshot(
                    new Dictionary<string, bool>(StringComparer.Ordinal),
                    "expected:steam-subscription-unavailable");
                return new StateMatchResult(
                    unavailableActual,
                    unavailableExpected,
                    matched: false,
                    durationMs: 0,
                    metrics: null)
                {
                    RuntimeWriteSucceeded = false,
                    FailureCode = "subscription_state_unavailable"
                };
            }

            Guid? recoveredMarkerGeneration = null;
            string? deferredRecoveryOperationId = null;
            string? supersededConflictOperationId = null;
            if (observeExternalChanges)
            {
                var (observation, observationFailure) = await ReconcileRuntimeWithResultAsync(
                    "UpdateAddonStates",
                    subscribedAddonIds,
                    runtimeApplyAlreadyQueued: runtimeApplyAlreadyQueued);
                if (observation == null && !allowConflictSupersede)
                {
                    // A later valid pre-write snapshot cannot classify the old
                    // journal. Only a new reconciliation may authorize a retry.
                    return new StateMatchResult(
                        BuildSnapshot(new Dictionary<string, bool>(), "actual:runtime-unavailable"),
                        BuildSnapshot(new Dictionary<string, bool>(), "expected:runtime-unavailable"),
                        matched: false, durationMs: 0, metrics: null)
                    {
                        RuntimeWriteSucceeded = false,
                        FailureCode = observationFailure
                    };
                }
                recoveredMarkerGeneration =
                    observation?.QueuedRuntimeApplyGeneration;
                deferredRecoveryOperationId =
                    observation?.DeferredRecoveryOperationId;
                if (observation?.PendingRecovery ==
                    PendingGamRuntimeWriteRecovery.Conflicted)
                {
                    supersededConflictOperationId =
                        observation.PendingOperationId;
                    if (allowConflictSupersede)
                    {
                        SafeLogInfo(
                            "An explicit GAM operation is superseding a previously latched runtime-attribution conflict.",
                            "UpdateAddonStates");
                    }
                    else
                    {
                    var conflictedActual = CaptureState();
                    var conflictedExpected = BuildSnapshot(
                        new Dictionary<string, bool>(StringComparer.Ordinal),
                        "expected:runtime-attribution-conflict");
                    return new StateMatchResult(
                        conflictedActual,
                        conflictedExpected,
                        matched: false,
                        durationMs: 0,
                        metrics: null)
                    {
                        RuntimeWriteSucceeded = false,
                        FailureCode = RuntimeAttributionConflictFailureCode,
                        AttributionConflictOperationId =
                            observation.PendingOperationId
                    };
                    }
                }
            }

            if (runtimeScope != null)
            {
                subscribedAddonIds.IntersectWith(runtimeScope);
            }
            var expectedStates = BuildExpectedStatesForAssets(
                GetCommittedAssetsSnapshotForRuntime(),
                subscribedAddonIds);
            if (approvedImportImpact != null &&
                !approvedImportImpact.Matches(ReadGamImportRuntimeImpact(expectedStates)))
            {
                return new StateMatchResult(
                    CaptureState(),
                    BuildSnapshot(expectedStates, GetExpectedScopeLabel(assetSpecific: false)),
                    matched: false,
                    durationMs: 0,
                    metrics: null)
                {
                    RuntimeWriteSucceeded = false,
                    FailureCode = GamImportImpactChangedFailureCode
                };
            }

            var statesToApply = approvedImportImpact == null
                ? expectedStates
                : approvedImportImpact.Changes.ToDictionary(
                    pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
            var allAddonIds = statesToApply.Keys.ToList();

            var totalAddons = allAddonIds.Count;
            progress?.Report((0, totalAddons));

            var linkMetrics = logEvents ? new LinkOperationMetrics() : null;
            linkMetricsContext.Value = linkMetrics;

            string? operationId = logEvents ? eventLogger.NewOperationId() : null;
            AddonStateSnapshot? beforeSnapshot = null;
            string? beforeHash = null;
            string? beforeHashScope = null;

            if (logEvents)
            {
                beforeSnapshot = CaptureState();
                beforeHash = ComputeStateHash(beforeSnapshot);
                beforeHashScope = beforeSnapshot.Source;
                LogExperimentEvent(
                    "UpdateAddonStatesStart",
                    eventScope: "system",
                    targetId: "all",
                    result: "start",
                    beforeHash: beforeHash,
                    operationId: operationId,
                    parentOperationId: parentOperationId,
                    stateHashScope: beforeHashScope);
            }

            var stopwatch = Stopwatch.StartNew();

            Exception? updateError = null;
            var runtimeWriteSucceeded = false;
            var runtimeFileWritten = false;
            string? runtimeWriteFailureCode = null;
            try
            {
                var progressCurrent = 0;
                bulkStateUpdateDepth.Value++;
                try
                {
                    using var semaphore = new SemaphoreSlim(_maxParallelAddonStateUpdates, _maxParallelAddonStateUpdates);
                    var tasks = allAddonIds.Select(async addonId =>
                    {
                        await semaphore.WaitAsync();
                        try
                        {
                            var finalState = expectedStates.TryGetValue(addonId, out var state)
                                ? state
                                : CalculateFinalAddonState(addonId);

                            try
                            {
                                if (finalState)
                                {
                                    EnableAddon(addonId);
                                }
                                else
                                {
                                    DisableAddon(addonId);
                                }
                            }
                            catch (Exception ex)
                            {
                                if (FindStrictLinkModeException(ex) != null)
                                {
                                    throw;
                                }

                                errorHandler.HandleError(ex, $"Failed to update addon state for {addonId}", ErrorSeverity.Warning);
                            }
                        }
                        finally
                        {
                            semaphore.Release();
                            if (progress != null)
                            {
                                var completed = Interlocked.Increment(ref progressCurrent);
                                progress.Report((completed, totalAddons));
                            }
                        }
                    }).ToList();

                    await Task.WhenAll(tasks);
                }
                catch (Exception ex)
                {
                    updateError = ex;
                    if (FindStrictLinkModeException(ex) != null)
                    {
                        var afterSnapshot = CaptureState();
                        var expectedSnapshot = BuildSnapshot(expectedStates, GetExpectedScopeLabel(assetSpecific: false));
                        var afterHash = ComputeStateHash(afterSnapshot);
                        var expectedHash = ComputeStateHash(expectedSnapshot);
                        var metricsSnapshot = linkMetrics?.ToEventMetrics();

                        if (logEvents)
                        {
                            LogExperimentEvent(
                                "UpdateAddonStatesEnd",
                                eventScope: "system",
                                targetId: "all",
                                result: "fail",
                                durationMs: stopwatch.ElapsedMilliseconds,
                                beforeHash: beforeHash,
                                afterHash: afterHash,
                                expectedHash: expectedHash,
                                errorCode: "strict_link_copy_blocked",
                                operationId: operationId,
                                metrics: metricsSnapshot,
                                parentOperationId: parentOperationId,
                                stateHashScope: afterSnapshot.Source,
                                expectedHashScope: expectedSnapshot.Source);
                        }

                        throw;
                    }
                }
                finally
                {
                    var bulkWriteResult = await ApplyAddonStateStoreBulkAsync(
                        statesToApply,
                        allowConflictSupersede,
                        allowDeferral,
                        scoped: runtimeScope != null,
                        runtimeWriteTracker: runtimeWriteTracker).ConfigureAwait(false);
                    runtimeWriteSucceeded = bulkWriteResult.Succeeded;
                    runtimeFileWritten = bulkWriteResult.RuntimeFileWritten;
                    runtimeWriteFailureCode = bulkWriteResult.FailureCode;
                    bulkStateUpdateDepth.Value--;
                    InvalidateWorkshopScanCache();
                }

                var metrics = linkMetrics?.ToEventMetrics();
                var matchResult = await WaitForExpectedStateAsync(statesToApply, metrics).ConfigureAwait(false);
                matchResult.RuntimeWriteSucceeded =
                    runtimeWriteSucceeded &&
                    updateError == null;
                matchResult.RuntimeFileWritten = runtimeFileWritten;
                matchResult.FailureCode = updateError != null
                    ? "update_failed"
                    : runtimeWriteSucceeded
                        ? null
                        : runtimeWriteFailureCode ?? "runtime_write_failed";
                matchResult.SupersededConflictOperationId =
                    supersededConflictOperationId;
                stopwatch.Stop();

                if (eventLogger.IsExperimentContextActive)
                {
                    await SaveConfigurationImmediatelyAsync();
                }

                if (logEvents)
                {
                    var afterHash = ComputeStateHash(matchResult.Snapshot);
                    var expectedHash = ComputeStateHash(matchResult.ExpectedSnapshot);
                    var result = matchResult.Succeeded ? "success" : "fail";
                    var errorCode = matchResult.FailureCode ??
                                    (matchResult.Matched ? null : "state_mismatch");

                    LogExperimentEvent(
                        "UpdateAddonStatesEnd",
                        eventScope: "system",
                        targetId: "all",
                        result: result,
                        durationMs: stopwatch.ElapsedMilliseconds,
                        beforeHash: beforeHash,
                        afterHash: afterHash,
                        expectedHash: expectedHash,
                        errorCode: errorCode,
                        operationId: operationId,
                        metrics: matchResult.Metrics,
                        parentOperationId: parentOperationId,
                        stateHashScope: matchResult.Snapshot.Source,
                        expectedHashScope: matchResult.ExpectedSnapshot.Source);
                }

                matchResult.AppliedFullConfiguration = runtimeScope == null && approvedImportImpact == null &&
                    ReferenceEquals(statesToApply, expectedStates);
                matchResult.RecoveredMarkerGeneration = recoveredMarkerGeneration;
                if (!matchResult.Succeeded && !string.IsNullOrWhiteSpace(deferredRecoveryOperationId))
                {
                    matchResult.DeferredRecoveryOperationId = deferredRecoveryOperationId;
                }

                return matchResult;
            }
            finally
            {
                linkMetricsContext.Value = null;
            }
        }

        private async Task<StateMatchResult> WaitForExpectedStateAsync(
            Dictionary<string, bool> expectedStates,
            ExperimentEventMetrics? metrics)
        {
            var expectedSnapshot = BuildSnapshot(expectedStates, GetExpectedScopeLabel(assetSpecific: false));
            var expectedNormalized = expectedSnapshot.NormalizedState;
            var stopwatch = Stopwatch.StartNew();

            var currentSnapshot = CaptureStateForExpectedScope(expectedStates.Keys);
            var pollInterval = Math.Max(50, StateMatchPollIntervalMs);

            if (StateMatchTimeout <= TimeSpan.Zero)
            {
                var matched = string.Equals(currentSnapshot.NormalizedState, expectedNormalized, StringComparison.Ordinal);
                return new StateMatchResult(currentSnapshot, expectedSnapshot, matched, stopwatch.ElapsedMilliseconds, metrics);
            }

            while (stopwatch.Elapsed < StateMatchTimeout)
            {
                if (string.Equals(currentSnapshot.NormalizedState, expectedNormalized, StringComparison.Ordinal))
                {
                    return new StateMatchResult(currentSnapshot, expectedSnapshot, true, stopwatch.ElapsedMilliseconds, metrics);
                }

                await Task.Delay(pollInterval);
                currentSnapshot = CaptureStateForExpectedScope(expectedStates.Keys);
            }

            var finalMatch = string.Equals(currentSnapshot.NormalizedState, expectedNormalized, StringComparison.Ordinal);
            return new StateMatchResult(currentSnapshot, expectedSnapshot, finalMatch, stopwatch.ElapsedMilliseconds, metrics);
        }

        private AddonStateSnapshot CaptureStateForExpectedScope(
            IEnumerable<string> expectedAddonIds)
        {
            var actualSnapshot = CaptureState();
            var expectedIdSet = new HashSet<string>(
                expectedAddonIds ?? Enumerable.Empty<string>(),
                StringComparer.Ordinal);
            var projectedStates = actualSnapshot.States
                .Where(entry => expectedIdSet.Contains(entry.Key))
                .ToDictionary(
                    entry => entry.Key,
                    entry => entry.Value,
                    StringComparer.Ordinal);

            return BuildSnapshot(
                projectedStates,
                actualSnapshot.Source + ":managed-scope");
        }
        
        /// <summary>
        // Initialize WorkshopIconResolver
        private void UpdateAddonStates()
        {
            Task.Run(EnsureAddonStatesUpdatedAsync).GetAwaiter().GetResult();
        }

        private async Task EnsureAddonStatesUpdatedAsync()
        {
            var wasGmodRunning = IsGmodCurrentlyRunning();
            var applied = await UpdateAddonStatesAsync();
            if (!applied && !wasGmodRunning)
            {
                throw new InvalidOperationException(
                    "The desired addon state was saved, but runtime reconciliation did not complete.");
            }
        }

        private void SaveConfigurationImmediatelySynchronously()
        {
            Task.Run(() => SaveConfigurationImmediatelyAsync())
                .GetAwaiter()
                .GetResult();
        }

        private static Configuration CloneConfiguration(Configuration source)
        {
            var json = JsonConvert.SerializeObject(source);
            return JsonConvert.DeserializeObject<Configuration>(json)
                ?? throw new InvalidOperationException(
                    "Failed to clone configuration for transactional rollback.");
        }

        private static void RestoreConfigurationInPlace(
            Configuration target,
            Configuration snapshot)
        {
            // Keep the live collection and entity identities that UI view-models may
            // already reference. Replacing only the Configuration object is not
            // enough: a failed Smart import can temporarily mutate an existing
            // Asset before save, leaving an AssetItemViewModel pointed at the stale
            // instance after a wholesale JSON rollback.
            var liveAssetCollection = target.Assets ?? new List<Asset>();
            var liveAssetsById = liveAssetCollection
                .Where(asset => !string.IsNullOrWhiteSpace(asset.Id))
                .GroupBy(asset => asset.Id, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
            var liveGroupCollection = target.AssetGroups ?? new List<AssetGroup>();
            var liveGroupsById = liveGroupCollection
                .Where(group => !string.IsNullOrWhiteSpace(group.Id))
                .GroupBy(group => group.Id, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
            var liveMetadataCollection = target.AddonMetadata ??
                new Dictionary<string, WorkshopAddon>(StringComparer.Ordinal);
            var liveMetadataById = new Dictionary<string, WorkshopAddon>(
                liveMetadataCollection,
                StringComparer.Ordinal);

            var json = JsonConvert.SerializeObject(snapshot);
            JsonConvert.PopulateObject(
                json,
                target,
                new JsonSerializerSettings
                {
                    ObjectCreationHandling = ObjectCreationHandling.Replace
                });

            var populatedAssetsById = (target.Assets ?? new List<Asset>())
                .Where(asset => !string.IsNullOrWhiteSpace(asset.Id))
                .GroupBy(asset => asset.Id, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
            liveAssetCollection.Clear();
            foreach (var snapshotAsset in snapshot.Assets ?? new List<Asset>())
            {
                if (liveAssetsById.TryGetValue(snapshotAsset.Id, out var liveAsset))
                {
                    PopulateRollbackEntity(snapshotAsset, liveAsset);
                    liveAssetCollection.Add(liveAsset);
                }
                else if (populatedAssetsById.TryGetValue(snapshotAsset.Id, out var populatedAsset))
                {
                    liveAssetCollection.Add(populatedAsset);
                }
            }
            target.Assets = liveAssetCollection;

            var populatedGroupsById = (target.AssetGroups ?? new List<AssetGroup>())
                .Where(group => !string.IsNullOrWhiteSpace(group.Id))
                .GroupBy(group => group.Id, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
            liveGroupCollection.Clear();
            foreach (var snapshotGroup in snapshot.AssetGroups ?? new List<AssetGroup>())
            {
                if (liveGroupsById.TryGetValue(snapshotGroup.Id, out var liveGroup))
                {
                    PopulateRollbackEntity(snapshotGroup, liveGroup);
                    liveGroupCollection.Add(liveGroup);
                }
                else if (populatedGroupsById.TryGetValue(snapshotGroup.Id, out var populatedGroup))
                {
                    liveGroupCollection.Add(populatedGroup);
                }
            }
            target.AssetGroups = liveGroupCollection;

            var populatedMetadata = target.AddonMetadata ??
                new Dictionary<string, WorkshopAddon>(StringComparer.Ordinal);
            liveMetadataCollection.Clear();
            foreach (var snapshotEntry in snapshot.AddonMetadata ??
                     new Dictionary<string, WorkshopAddon>())
            {
                if (liveMetadataById.TryGetValue(snapshotEntry.Key, out var liveMetadata))
                {
                    PopulateRollbackEntity(snapshotEntry.Value, liveMetadata);
                    liveMetadataCollection[snapshotEntry.Key] = liveMetadata;
                }
                else if (populatedMetadata.TryGetValue(snapshotEntry.Key, out var populatedEntry))
                {
                    liveMetadataCollection[snapshotEntry.Key] = populatedEntry;
                }
            }
            target.AddonMetadata = liveMetadataCollection;
        }

        private static void RestoreUserGraphInPlace(
            Configuration target,
            Configuration snapshot)
        {
            var livePathState = target.PathState;
            var liveInitialImportCompleted = target.InitialRuntimeImportCompleted;
            var liveInitialImportCompletedAtUtc = target.InitialRuntimeImportCompletedAtUtc;
            var liveGamAppliedInitialized = target.GamAppliedRuntimeBaselineInitialized;
            var liveGamAppliedStates = target.LastGamAppliedAddonStates;
            var liveGamAppliedAtUtc = target.LastGamAppliedRuntimeAtUtc;
            var liveGamAppliedStorePath = target.LastGamAppliedStateStorePath;
            var liveGmodObsInitialized = target.GmodObservationBaselineInitialized;
            var liveGmodObsStates = target.LastObservedGmodAddonStates;
            var liveGmodObsAtUtc = target.LastObservedGmodRuntimeAtUtc;
            var liveGmodObsStorePath = target.LastObservedGmodStateStorePath;
            var livePendingGamRuntimeWrite = target.PendingGamRuntimeWrite;
            var livePendingRuntimeApplyRequired = target.PendingRuntimeApplyRequired;
            var livePendingRuntimeApplyStateStorePath = target.PendingRuntimeApplyStateStorePath;
            var liveGmodAttributionMigrationPending = target.GmodAttributionMigrationPending;
            var liveGmodDisabled = target.Assets.FirstOrDefault(asset =>
                string.Equals(asset.Id, SystemAssetDefinitions.GmodDisabledId, StringComparison.Ordinal));
            var liveGmodDisabledAddons = liveGmodDisabled?.Addons.ToList();

            RestoreConfigurationInPlace(target, snapshot);

            target.PathState = livePathState ?? new PathState();
            var snapshotPendingNewSubs = snapshot.PathState?.PendingNewSubscriptionPaths;
            target.PathState.PendingNewSubscriptionPaths =
                snapshotPendingNewSubs != null && snapshotPendingNewSubs.Count > 0
                    ? new Dictionary<string, string>(snapshotPendingNewSubs, StringComparer.Ordinal)
                    : null;
            target.InitialRuntimeImportCompleted = liveInitialImportCompleted;
            target.InitialRuntimeImportCompletedAtUtc = liveInitialImportCompletedAtUtc;
            target.GamAppliedRuntimeBaselineInitialized = liveGamAppliedInitialized;
            target.LastGamAppliedAddonStates = liveGamAppliedStates ?? new Dictionary<string, bool>(StringComparer.Ordinal);
            target.LastGamAppliedRuntimeAtUtc = liveGamAppliedAtUtc;
            target.LastGamAppliedStateStorePath = liveGamAppliedStorePath;
            target.GmodObservationBaselineInitialized = liveGmodObsInitialized;
            target.LastObservedGmodAddonStates = liveGmodObsStates ?? new Dictionary<string, bool>(StringComparer.Ordinal);
            target.LastObservedGmodRuntimeAtUtc = liveGmodObsAtUtc;
            target.LastObservedGmodStateStorePath = liveGmodObsStorePath;
            target.PendingGamRuntimeWrite = livePendingGamRuntimeWrite;
            target.PendingRuntimeApplyRequired = livePendingRuntimeApplyRequired;
            target.PendingRuntimeApplyStateStorePath = livePendingRuntimeApplyStateStorePath;
            target.GmodAttributionMigrationPending = liveGmodAttributionMigrationPending;

            if (liveGmodDisabledAddons != null)
            {
                var restoredGmodDisabled = target.Assets.FirstOrDefault(asset =>
                    string.Equals(asset.Id, SystemAssetDefinitions.GmodDisabledId, StringComparison.Ordinal));
                if (restoredGmodDisabled != null)
                {
                    restoredGmodDisabled.Addons = liveGmodDisabledAddons;
                }
            }
        }

        private static void PopulateRollbackEntity<T>(T snapshot, T target)
            where T : class
        {
            JsonConvert.PopulateObject(
                JsonConvert.SerializeObject(snapshot),
                target,
                new JsonSerializerSettings
                {
                    ObjectCreationHandling = ObjectCreationHandling.Replace
                });
        }
        
        /// <summary>
        // Initialize WorkshopIconResolver
        private bool CalculateFinalAddonState(string addonId)
        {
            if (!TryGetSubscribedAddonIdSet(
                    "CalculateFinalAddonState",
                    out var runtimeTargets))
            {
                throw new InvalidOperationException(
                    "Steam subscription state is unavailable; addon state cannot be safely applied.");
            }

            return assetStateResolver
                .Resolve(addonId, GetCommittedAssetsSnapshotForRuntime(), runtimeTargets)
                .DesiredEnabled;
        }
        
        /// <summary>
        // Initialize WorkshopIconResolver
        public void SetAddonState(string assetId, string addonId, AddonState state)
        {
            RequireNoActiveTrial();
            if (GmodDisabledAddonReconciliationService.IsProtectedSystemAsset(assetId))
            {
                return;
            }

            Asset? asset = null;
            string? operationId = null;
            string? beforeHash = null;
            Stopwatch? stopwatch = null;
            AddonState previousState = default;
            UndoAction? undoAction = null;
            long committedVersion = 0;

            assetStatesGate.Wait();
            try
            {
                RequireNoActiveTrial();
                asset = configuration.Assets.FirstOrDefault(a => a.Id == assetId);
                if (asset != null && (asset.Addons.Contains(addonId) || asset.ContainsAllAddons()))
                {
                    operationId = eventLogger.NewOperationId();
                    var beforeSnapshot = CaptureState();
                    beforeHash = ComputeStateHash(beforeSnapshot);
                    stopwatch = Stopwatch.StartNew();

                    // Initialize WorkshopIconResolver
                    previousState = asset.GetAddonState(addonId);

                    // Undo記録
                    var addonInfo = configuration.AddonMetadata.ContainsKey(addonId)
                        ? configuration.AddonMetadata[addonId]
                        : null;
                    var addonName = addonInfo?.Title ?? addonId;

                    undoAction = new UndoAction(
                        UndoActionType.AddonStateChanged,
                        $"Changed '{addonName}' state to {GetStateDisplayName(state)}")
                    {
                        AssetId = assetId,
                        AssetName = asset.Name,
                        AddonId = addonId,
                        AddonName = addonName,
                        PreviousAddonState = previousState,
                        NewAddonState = state,
                        AffectedAddonIds = new List<string> { addonId },
                        PreviousAddonStates = new Dictionary<string, AddonState>
                        {
                            [addonId] = previousState
                        }
                    };

                    using var tx = BeginConfigurationTransaction();
                    asset.SetAddonState(addonId, state);
                    try
                    {
                        SaveConfigurationFromTransactionSynchronously(tx);
                    }
                    catch
                    {
                        RollbackConfigurationTransaction(
                            tx,
                            nameof(SetAddonState),
                            () => asset.SetAddonState(addonId, previousState));
                        throw;
                    }

                    committedVersion = Interlocked.Read(ref _configMutationVersion);
                    undoManager.RecordAction(undoAction);
                }
                else
                {
                    asset = null;
                }
            }
            finally
            {
                assetStatesGate.Release();
            }

            if (asset == null)
            {
                return;
            }

            try
            {
                // This legacy synchronous API still uses the authoritative
                // full reconcile so external observation, journaling and
                // attribution share one serialized runtime transaction.
                UpdateAddonStates();

                stopwatch!.Stop();
                var afterSnapshot = CaptureState();
                var afterHash = ComputeStateHash(afterSnapshot);

                LogExperimentEvent(
                    "AddonToggle",
                    eventScope: "user",
                    targetId: addonId,
                    result: "success",
                    durationMs: stopwatch.ElapsedMilliseconds,
                    beforeHash: beforeHash,
                    afterHash: afterHash,
                    operationId: operationId,
                    assetId: assetId);
            }
            catch (Exception ex)
            {
                var isStrictBlock = FindStrictLinkModeException(ex) != null;
                if (isStrictBlock)
                {
                    assetStatesGate.Wait();
                    try
                    {
                        // Compensate strictly via generation + live asset identity CAS so a later
                        // writer's intent (even cycling back to 'state') is never reverted.
                        var liveAsset = configuration.Assets.FirstOrDefault(a =>
                            ReferenceEquals(a, asset) && string.Equals(a.Id, assetId, StringComparison.Ordinal));
                        if (liveAsset != null &&
                            Interlocked.Read(ref _configMutationVersion) == committedVersion &&
                            liveAsset.GetAddonState(addonId) == state)
                        {
                            using var compTx = BeginConfigurationTransaction();
                            liveAsset.SetAddonState(addonId, previousState);
                            try
                            {
                                SaveConfigurationFromTransactionSynchronously(compTx);
                                if (undoAction != null)
                                {
                                    undoManager.RemoveAction(undoAction);
                                }
                            }
                            catch (Exception compSaveEx)
                            {
                                // Disk still holds committed 'state'. Restore RAM and retain Undo
                                // so disk, RAM, and Undo history stay consistent.
                                RollbackConfigurationTransaction(
                                    compTx,
                                    nameof(SetAddonState),
                                    () => liveAsset.SetAddonState(addonId, state));
                                SafeLogWarning(
                                    $"Failed to persist compensating rollback after strict-link block; preserved committed state: {compSaveEx.Message}",
                                    "SetAddonState");
                            }
                        }
                    }
                    finally
                    {
                        assetStatesGate.Release();
                    }
                }
                else
                {
                    QueueRuntimeApplyOrRemember("SetAddonState");
                }
                stopwatch!.Stop();
                var afterSnapshot = CaptureState();
                var afterHash = ComputeStateHash(afterSnapshot);
                var errorCode = isStrictBlock
                    ? "strict_link_copy_blocked"
                    : "toggle_failed";

                LogExperimentEvent(
                    "AddonToggle",
                    eventScope: "user",
                    targetId: addonId,
                    result: "fail",
                    durationMs: stopwatch.ElapsedMilliseconds,
                    beforeHash: beforeHash,
                    afterHash: afterHash,
                    errorCode: errorCode,
                    operationId: operationId,
                    assetId: assetId);

                throw;
            }
        }

        /// <summary>
        /// In-memory staged batch addon-state mutation. Callers are responsible for
        /// persisting via SaveConfigurationAsync / SaveConfigurationImmediatelyAsync.
        /// </summary>
        public void SetAddonStatesBatch(string assetId, List<string> addonIds, AddonState state, IProgress<(int current, int total)>? progress = null)
        {
            RequireNoActiveTrial();
            if (GmodDisabledAddonReconciliationService.IsProtectedSystemAsset(assetId))
            {
                return;
            }

            if (addonIds == null || addonIds.Count == 0)
            {
                return;
            }

            int totalCommitted = 0;
            assetStatesGate.Wait();
            try
            {
                RequireNoActiveTrial();
                var asset = configuration.Assets.FirstOrDefault(a => a.Id == assetId);
                if (asset == null)
                {
                    return;
                }

                var targetIds = addonIds
                    .Where(id => !string.IsNullOrWhiteSpace(id))
                    .Distinct()
                    .Where(id => asset.ContainsAllAddons() || asset.Addons.Contains(id))
                    .ToList();

                if (targetIds.Count == 0)
                {
                    return;
                }

                var previousAddonStates = new Dictionary<string, AddonState>();
                foreach (var addonId in targetIds)
                {
                    previousAddonStates[addonId] = asset.GetAddonState(addonId);
                }

                foreach (var addonId in targetIds)
                {
                    asset.SetAddonState(addonId, state);
                }

                Interlocked.Increment(ref _configMutationVersion);
                undoManager.RecordAction(new UndoAction(
                    UndoActionType.AddonStateChanged,
                    $"Changed {targetIds.Count} addons to {GetStateDisplayName(state)}")
                {
                    AssetId = assetId,
                    AssetName = asset.Name,
                    AffectedAddonIds = targetIds,
                    PreviousAddonStates = previousAddonStates,
                    NewAddonState = state
                });
                totalCommitted = targetIds.Count;
            }
            finally
            {
                assetStatesGate.Release();
            }

            if (progress != null && totalCommitted > 0)
            {
                ReportProgressBestEffort(progress, (0, totalCommitted), nameof(SetAddonStatesBatch));
                for (var i = 1; i <= totalCommitted; i++)
                {
                    ReportProgressBestEffort(progress, (i, totalCommitted), nameof(SetAddonStatesBatch));
                }
            }
        }
        
        private string GetStateDisplayName(AddonState state)
        {
            switch (state)
            {
                case AddonState.Enabled: return "Enabled";
                case AddonState.Disabled: return "Disabled";
                case AddonState.Excluded: return "Excluded";
                default: return state.ToString();
            }
        }
        
        /// <summary>
        // Initialize WorkshopIconResolver
        /// </summary>
        private void UpdateSingleAddonState(string addonId)
        {
            try
            {
                // Initialize WorkshopIconResolver
                if (addonId == "*")
                {
                    // Initialize WorkshopIconResolver
                    errorHandler.HandleInfo("Skipping wildcard addon ID '*' (this is normal behavior)", "UpdateSingleAddonState");
                    return;
                }
                
                // Initialize WorkshopIconResolver
                if (!configuration.AddonMetadata.ContainsKey(addonId))
                {
                    errorHandler.HandleWarning($"Addon not found: {addonId}", "UpdateSingleAddonState");
                    return;
                }
                
                var finalState = CalculateFinalAddonState(addonId);
                
                if (finalState)
                {
                    EnableAddon(addonId);
                }
                else
                {
                    DisableAddon(addonId);
                }
            }
            catch (Exception ex)
            {
                if (FindStrictLinkModeException(ex) != null)
                {
                    throw;
                }

                errorHandler.HandleError(ex, $"Failed to update addon state for {addonId}", ErrorSeverity.Warning);
                throw;
            }
        }
        
    }
}
