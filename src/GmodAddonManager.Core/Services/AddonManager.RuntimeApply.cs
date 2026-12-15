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

        internal async Task<RuntimeApplyAttemptResult> UpdateAddonStatesWithResultAsync(
            IProgress<(int current, int total)>? progress = null,
            bool allowConflictSupersede = false,
            GamImportRuntimeImpact? approvedImportImpact = null,
            bool allowDeferral = true)
        {
            // Capture before the first await and the running check. A later
            // enqueue may carry a newer intent even when timestamps coincide.
            var pendingAtStart = CapturePendingRuntimeApply();
            await _runtimeReconcileGate.WaitAsync();
            try
            {
                if (HasActiveTrial)
                    return new RuntimeApplyAttemptResult(false, "addon_trial_active");

                await SaveConfigurationImmediatelyAsync();

                if (approvedImportImpact != null &&
                    !IsApprovedGamImportImpactCurrent(approvedImportImpact))
                {
                    return new RuntimeApplyAttemptResult(false, GamImportImpactChangedFailureCode);
                }

                // A confirmed runtime-only action must never become a future full-profile apply.
                if (!allowDeferral && IsGmodCurrentlyRunning())
                    return new RuntimeApplyAttemptResult(false, "gmod_running");

                if (allowDeferral && DeferRuntimeApplyIfGmodRunning(allowConflictSupersede))
                {
                    return new RuntimeApplyAttemptResult(
                        succeeded: false,
                        failureCode: "gmod_running_deferred");
                }

                var result = await UpdateAddonStatesCoreAsync(
                    logEvents: true,
                    parentOperationId: null,
                    progress: progress,
                    observeExternalChanges: true,
                    allowConflictSupersede: allowConflictSupersede,
                    approvedImportImpact: approvedImportImpact, allowDeferral: allowDeferral);
                if (!result.Succeeded)
                {
                    // A conflict is an intentional fail-closed stop. Re-queueing
                    // it would replace the generation PendingChangeManager must
                    // clear and could overwrite GMod on the next pass.
                    if (approvedImportImpact == null &&
                        result.FailureCode != RuntimeAttributionConflictFailureCode)
                    {
                        var queued = QueueRuntimeApplyOrRemember(
                            "UpdateAddonStatesWithResultAsync",
                            propagateQueueFailure: true);
                        if (queued &&
                            allowConflictSupersede &&
                            !string.IsNullOrWhiteSpace(
                                result.SupersededConflictOperationId))
                        {
                            await FinalizeRuntimeAttributionConflictCoreAsync(
                                result.SupersededConflictOperationId);
                        }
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
                        result.SupersededConflictOperationId);
                }

                CompletePendingRuntimeApply(pendingAtStart, result);
                return new RuntimeApplyAttemptResult(
                    result.Succeeded,
                    result.FailureCode,
                    result.AttributionConflictOperationId);
            }
            finally
            {
                _runtimeReconcileGate.Release();
            }
        }

        internal sealed class RuntimeApplyAttemptResult
        {
            public RuntimeApplyAttemptResult(
                bool succeeded,
                string? failureCode,
                string? attributionConflictOperationId = null)
            {
                Succeeded = succeeded;
                FailureCode = failureCode;
                AttributionConflictOperationId = attributionConflictOperationId;
            }

            public bool Succeeded { get; }
            public string? FailureCode { get; }
            public string? AttributionConflictOperationId { get; }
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
            public bool AppliedFullConfiguration { get; set; }
            public Guid? RecoveredMarkerGeneration { get; set; }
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

        private bool ApplyAddonStateStoreBulk(
            Dictionary<string, bool> expectedStates,
            bool allowConflictSupersede,
            out string? failureCode,
            bool allowDeferral = true,
            bool scoped = false)
        {
            failureCode = null;
            if (expectedStates == null || expectedStates.Count == 0)
            {
                return true;
            }

            if (gmodAddonStateStore == null)
            {
                errorHandler.HandleWarning(
                    "Garry's Mod settings path is unknown; addonnomount.txt will not be updated.",
                    "UpdateAddonStates");
                return false;
            }

            if (allowDeferral ? DeferRuntimeApplyIfGmodRunning(allowConflictSupersede) : IsGmodCurrentlyRunning())
            {
                return false;
            }

            var filteredStates = expectedStates
                .Where(kvp => IsWorkshopNumericId(kvp.Key))
                .ToDictionary(kvp => kvp.Key, kvp => kvp.Value, StringComparer.Ordinal);

            if (filteredStates.Count == 0)
            {
                return true;
            }

            return ExecuteJournaledRuntimeWrite(
                filteredStates,
                () => gmodAddonStateStore.SetEnabledBulk(filteredStates),
                "UpdateAddonStates",
                out failureCode, oneTime: scoped || !allowDeferral);
        }

        private bool TryPersistSingleAddonRuntimeState(string addonId, bool enabled, string operationName)
        {
            if (HasActiveTrial)
                return false;

            if (DeferRuntimeApplyIfGmodRunning(
                    allowConflictSupersede: true))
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
            return ExecuteJournaledRuntimeWrite(
                target,
                () => gmodAddonStateStore.SetEnabled(addonId, enabled),
                operationName,
                out _);
        }

        private bool ExecuteJournaledRuntimeWrite(
            IReadOnlyDictionary<string, bool> targetStates,
            Func<bool> writeRuntimeState,
            string operationName,
            out string? failureCode,
            string? restoreSourceHash = null, bool oneTime = false)
        {
            failureCode = null;
            if (gmodAddonStateStore == null)
            {
                return false;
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
                return false;
            }

            if (!beforeSnapshot.IsValidFormat)
            {
                failureCode = "runtime_state_invalid";
                errorHandler.HandleWarning(
                    "Refusing to write malformed addonnomount.txt; attribution baseline was not advanced.",
                    operationName);
                return false;
            }

            if (restoreSourceHash != null && beforeSnapshot.SemanticHash != restoreSourceHash)
            {
                failureCode = "environment_changed";
                return false;
            }

            var disabledBefore = new HashSet<string>(
                beforeSnapshot.DisabledIds,
                StringComparer.Ordinal);
            var previousStates = targetStates.Keys.ToDictionary(
                id => id,
                id => !disabledBefore.Contains(id),
                StringComparer.Ordinal);
            var configurationBeforeIntent = CloneConfiguration(configuration);
            var pendingIntent = gmodDisabledAddonReconciliationService.CreatePendingWrite(
                targetStates,
                previousStates,
                DateTime.UtcNow,
                gmodAddonStateStore.NoMountFilePath);
            pendingIntent.IsOneTimeApply = oneTime || restoreSourceHash != null;
            configuration.PendingGamRuntimeWrite = pendingIntent;

            try
            {
                SaveConfigurationImmediatelySynchronously();
            }
            catch (Exception ex)
            {
                configuration = configurationBeforeIntent;
                errorHandler.HandleWarning(
                    $"Could not journal GAM runtime write; addonnomount.txt was not changed: {ex.Message}",
                    operationName);
                return false;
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
                return false;
            }

            RuntimeWriteObserver?.Invoke(
                targetStates.ToDictionary(
                    entry => entry.Key,
                    entry => entry.Value,
                    StringComparer.Ordinal));

            gmodDisabledAddonReconciliationService.RecordSuccessfulGamWrite(
                configuration,
                targetStates,
                DateTime.UtcNow,
                gmodAddonStateStore.NoMountFilePath);
            try
            {
                SaveConfigurationImmediatelySynchronously();
                return true;
            }
            catch (Exception ex)
            {
                // Runtime already changed. Restore the durable pending intent in
                // memory; the next valid observation can complete attribution.
                configuration = configurationBeforeIntent;
                configuration.PendingGamRuntimeWrite = pendingIntent;
                errorHandler.HandleWarning(
                    $"GAM changed addonnomount.txt but could not finalize its attribution journal: {ex.Message}",
                    operationName);
                return false;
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
            await _runtimeReconcileGate.WaitAsync();
            try
            {
                var result = await UpdateAddonStatesCoreAsync(
                    logEvents,
                    parentOperationId,
                    progress,
                    observeExternalChanges,
                    allowConflictSupersede);
                CompletePendingRuntimeApply(pendingAtStart, result);
                return result;
            }
            finally
            {
                _runtimeReconcileGate.Release();
            }
        }

        private async Task<StateMatchResult> UpdateAddonStatesCoreAsync(
            bool logEvents,
            string? parentOperationId,
            IProgress<(int current, int total)>? progress,
            bool observeExternalChanges,
            bool allowConflictSupersede = true,
            GamImportRuntimeImpact? approvedImportImpact = null,
            ISet<string>? runtimeScope = null,
            bool allowDeferral = true)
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
            string? supersededConflictOperationId = null;
            if (observeExternalChanges)
            {
                var (observation, observationFailure) = await ReconcileRuntimeWithResultAsync(
                    "UpdateAddonStates",
                    subscribedAddonIds,
                    runtimeApplyAlreadyQueued: CaptureRuntimeApplyGenerationProvider?.Invoke() != null);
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
                if (observation?.PendingRecovery ==
                    PendingGamRuntimeWriteRecovery.Conflicted)
                {
                    supersededConflictOperationId =
                        observation.PendingOperationId;
                    if (allowConflictSupersede)
                    {
                        errorHandler.HandleInfo(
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
                configuration.Assets,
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
                    runtimeWriteSucceeded = ApplyAddonStateStoreBulk(
                        statesToApply,
                        allowConflictSupersede,
                        out runtimeWriteFailureCode, allowDeferral, scoped: runtimeScope != null);
                    bulkStateUpdateDepth.Value--;
                    InvalidateWorkshopScanCache();
                }

                var metrics = linkMetrics?.ToEventMetrics();
                var matchResult = await WaitForExpectedStateAsync(statesToApply, metrics);
                matchResult.RuntimeWriteSucceeded =
                    runtimeWriteSucceeded &&
                    updateError == null;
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
                .Resolve(addonId, configuration.Assets, runtimeTargets)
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
                    undoManager.RecordAction(undoAction);

                    asset.SetAddonState(addonId, state);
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
                assetStatesGate.Wait();
                try
                {
                    asset.SetAddonState(addonId, previousState);
                    if (undoAction != null)
                    {
                        undoManager.RemoveAction(undoAction);
                    }
                }
                finally
                {
                    assetStatesGate.Release();
                }
                stopwatch!.Stop();
                var afterSnapshot = CaptureState();
                var afterHash = ComputeStateHash(afterSnapshot);
                var errorCode = FindStrictLinkModeException(ex) != null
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

                var total = targetIds.Count;
                progress?.Report((0, total));

                var current = 0;
                foreach (var addonId in targetIds)
                {
                    asset.SetAddonState(addonId, state);
                    current++;
                    progress?.Report((current, total));
                }
            }
            finally
            {
                assetStatesGate.Release();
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
