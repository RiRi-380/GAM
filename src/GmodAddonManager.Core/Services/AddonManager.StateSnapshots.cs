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
        public List<string> GetEnabledAddons()
        {
            var enabledAddons = new List<string>();
            var seenIds = new HashSet<string>(StringComparer.Ordinal);
            
            // Check workshop folder for junctions
            var directories = Directory.GetDirectories(workshopPath)
                .Where(d => !Path.GetFileName(d).StartsWith("."));

            foreach (var directory in directories)
            {
                if (junctionService.IsJunction(directory))
                {
                    var addonId = Path.GetFileName(directory);
                    if (seenIds.Add(addonId))
                    {
                        enabledAddons.Add(addonId);
                    }
                }
            }

            // Check cache folder for GMA files
            if (!string.IsNullOrEmpty(gmodCachePath) && Directory.Exists(gmodCachePath))
            {
                var gmaFiles = Directory.GetFiles(gmodCachePath, "*.gma");
                foreach (var gmaFile in gmaFiles)
                {
                    string addonId = Path.GetFileNameWithoutExtension(gmaFile);
                    if (configuration.AddonMetadata.ContainsKey(addonId))
                    {
                        if (seenIds.Add(addonId))
                        {
                            enabledAddons.Add(addonId);
                        }
                    }
                }
            }

            if (EnableLocalAddonManagement)
            {
                foreach (var addon in configuration.AddonMetadata.Values.Where(a => a.IsLocal))
                {
                    if (IsLocalMountPresent(addon) && seenIds.Add(addon.Id))
                    {
                        enabledAddons.Add(addon.Id);
                    }
                }
            }

            return enabledAddons;
        }

        public AddonStateSnapshot CaptureState()
        {
            if (DisableMode == DisableMode.Soft && gmodAddonStateStore != null)
            {
                AddonMountSnapshot mountSnapshot;
                try
                {
                    mountSnapshot = gmodAddonStateStore.ReadSnapshot();
                }
                catch (Exception ex)
                {
                    errorHandler.HandleWarning(
                        $"Failed to read actual GMod addon state: {ex.Message}",
                        "CaptureState");
                    return BuildSnapshot(
                        new Dictionary<string, bool>(StringComparer.Ordinal),
                        "actual:addonnomount.txt:unavailable");
                }

                if (!mountSnapshot.IsValidFormat)
                {
                    errorHandler.HandleWarning(
                        "GMod addonnomount.txt has an invalid format; actual state is unknown.",
                        "CaptureState");
                    return BuildSnapshot(
                        new Dictionary<string, bool>(StringComparer.Ordinal),
                        "actual:addonnomount.txt:invalid");
                }

                var disabledIds = new HashSet<string>(
                    mountSnapshot.DisabledIds,
                    StringComparer.Ordinal);
                var softSnapshotStates = new Dictionary<string, bool>(StringComparer.Ordinal);
                var actualStateIds = new HashSet<string>(
                    configuration.AddonMetadata.Keys.Where(id => id != "*"),
                    StringComparer.Ordinal);
                if (TryGetSubscribedAddonIdSet("CaptureState", out var subscribedAddonIds))
                {
                    actualStateIds.UnionWith(subscribedAddonIds);
                }
                else
                {
                    actualStateIds.UnionWith(
                        configuration.KnownSubscribedAddonIds
                            .Where(IsWorkshopNumericId));
                }

                foreach (var addonId in actualStateIds
                             .OrderBy(id => id, StringComparer.Ordinal))
                {
                    if (!ShouldIncludeAddonInState(addonId))
                    {
                        continue;
                    }

                    if (IsLocalAddonId(addonId))
                    {
                        if (configuration.AddonMetadata.TryGetValue(addonId, out var addon))
                        {
                            softSnapshotStates[addonId] = IsLocalMountPresent(addon);
                        }
                        else
                        {
                            softSnapshotStates[addonId] = false;
                        }
                    }
                    else
                    {
                        softSnapshotStates[addonId] = !disabledIds.Contains(addonId);
                    }
                }

                return BuildSnapshot(softSnapshotStates, "actual:addonnomount.txt");
            }

            var enabledAddons = new HashSet<string>(GetEnabledAddons(), StringComparer.Ordinal);
            var states = new Dictionary<string, bool>(StringComparer.Ordinal);

            foreach (var addonId in configuration.AddonMetadata.Keys
                         .Where(id => id != "*")
                         .OrderBy(id => id, StringComparer.Ordinal))
            {
                if (!ShouldIncludeAddonInState(addonId))
                {
                    continue;
                }

                if (IsLocalAddonId(addonId))
                {
                    if (configuration.AddonMetadata.TryGetValue(addonId, out var addon))
                    {
                        states[addonId] = IsLocalMountPresent(addon);
                    }
                    else
                    {
                        states[addonId] = false;
                    }
                }
                else
                {
                    states[addonId] = enabledAddons.Contains(addonId);
                }
            }

            return BuildSnapshot(states, "actual");
        }

        public AddonStateSnapshot CaptureExpectedStateSnapshot()
        {
            var scope = GetExpectedScopeLabel(assetSpecific: false);
            return BuildSnapshot(BuildExpectedStates(), scope);
        }

        public IReadOnlyDictionary<string, bool> GetFinalAddonStates()
        {
            return BuildExpectedStates();
        }

        public ResolvedAddonState GetResolvedAddonState(string addonId)
        {
            var runtimeTargets = GetRuntimeTargetAddonIds("GetResolvedAddonState");
            return assetStateResolver.Resolve(addonId, configuration.Assets, runtimeTargets);
        }

        public IReadOnlyDictionary<string, ResolvedAddonState> GetResolvedAddonStates()
        {
            var runtimeTargets = GetRuntimeTargetAddonIds("GetResolvedAddonStates");
            return assetStateResolver.ResolveAll(configuration.Assets, runtimeTargets);
        }

        public bool? GetActualAddonEnabledState(string addonId)
        {
            if (string.IsNullOrWhiteSpace(addonId))
            {
                return null;
            }

            if (DisableMode == DisableMode.Soft && gmodAddonStateStore != null)
            {
                return gmodAddonStateStore.GetEnabled(addonId);
            }

            return configuration.AddonMetadata.TryGetValue(addonId, out var addon)
                ? addon.IsEnabled
                : (bool?)null;
        }

        private bool TryCaptureCurrentSubscribedRuntimeStates(
            out Dictionary<string, bool> states)
        {
            states = new Dictionary<string, bool>(StringComparer.Ordinal);
            if (gmodAddonStateStore == null ||
                !TryGetSubscribedAddonIdSet(
                    "CaptureCurrentSubscribedRuntimeStates",
                    out var subscribedIds))
            {
                return false;
            }

            AddonMountSnapshot snapshot;
            try
            {
                snapshot = gmodAddonStateStore.ReadSnapshot();
            }
            catch
            {
                return false;
            }

            if (!snapshot.IsValidFormat)
            {
                return false;
            }

            var disabledIds = new HashSet<string>(
                snapshot.DisabledIds,
                StringComparer.Ordinal);
            states = subscribedIds.ToDictionary(
                id => id,
                id => !disabledIds.Contains(id),
                StringComparer.Ordinal);
            return true;
        }

        public string ComputeStateHash(AddonStateSnapshot snapshot)
        {
            using var sha = SHA256.Create();
            var bytes = Encoding.UTF8.GetBytes(snapshot.NormalizedState);
            var hash = sha.ComputeHash(bytes);
            return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
        }

        private Dictionary<string, bool> BuildExpectedStates()
        {
            return BuildExpectedStatesForAssets(configuration.Assets);
        }

        private Dictionary<string, bool> BuildExpectedStatesForAssets(
            IReadOnlyList<Asset> enabledAssets)
        {
            var subscribedAddonIds = GetRuntimeTargetAddonIds("BuildExpectedStates");
            return BuildExpectedStatesForAssets(enabledAssets, subscribedAddonIds);
        }

        private Dictionary<string, bool> BuildExpectedStatesForAssets(
            IReadOnlyList<Asset> enabledAssets,
            ISet<string> subscribedAddonIds)
        {
            return assetStateResolver.ResolveAll(enabledAssets, subscribedAddonIds)
                .Where(pair => ShouldIncludeAddonInState(pair.Key))
                .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .ToDictionary(pair => pair.Key, pair => pair.Value.DesiredEnabled, StringComparer.Ordinal);
        }

        private HashSet<string> GetRuntimeTargetAddonIds(string operationName)
        {
            if (TryGetSubscribedAddonIdSet(operationName, out var subscribedAddonIds))
            {
                return subscribedAddonIds;
            }

            errorHandler.HandleWarning(
                "Steam subscription state is unavailable; using the last known subscription set for read-only state display.",
                operationName);
            return new HashSet<string>(
                configuration.KnownSubscribedAddonIds
                    .Where(IsWorkshopNumericId),
                StringComparer.Ordinal);
        }

        private bool ShouldIncludeAddonInState(string addonId)
        {
            if (string.IsNullOrWhiteSpace(addonId) || addonId == "*")
            {
                return false;
            }

            if (IsLocalAddonId(addonId))
            {
                return EnableLocalAddonManagement;
            }

            return true;
        }

        private static bool IsWorkshopNumericId(string addonId)
        {
            return !string.IsNullOrWhiteSpace(addonId) && ulong.TryParse(addonId, out _);
        }

        private AddonStateSnapshot? CaptureExpectedStateSnapshotForAsset(string? assetId)
        {
            if (string.IsNullOrWhiteSpace(assetId))
            {
                return null;
            }

            var asset = configuration.Assets.FirstOrDefault(a => a.Id == assetId);
            if (asset == null)
            {
                return null;
            }

            var selectedAssets = configuration.Assets.Where(a => a.Id == assetId).ToList();
            var states = BuildExpectedStatesForAssets(selectedAssets);
            return BuildSnapshot(states, GetExpectedScopeLabel(assetSpecific: true));
        }

        private AddonStateSnapshot BuildSnapshot(Dictionary<string, bool> states, string? source)
        {
            var sb = new StringBuilder();
            bool first = true;

            foreach (var kvp in states.OrderBy(kvp => kvp.Key, StringComparer.Ordinal))
            {
                if (!first)
                {
                    sb.Append('\n');
                }

                sb.Append(kvp.Key).Append('=').Append(kvp.Value ? '1' : '0');
                first = false;
            }

            return new AddonStateSnapshot(
                new Dictionary<string, bool>(states, StringComparer.Ordinal),
                sb.ToString(),
                DateTime.UtcNow,
                source);
        }

        private string GetExpectedScopeLabel(bool assetSpecific)
        {
            var suffix = DisableMode == DisableMode.Soft ? "addonnomount.txt" : "actual";
            return assetSpecific ? $"expected:asset:{suffix}" : $"expected:{suffix}";
        }

        private bool? GetGmodRunning()
        {
            return GmodRunningProvider?.Invoke();
        }

        internal bool IsGmodCurrentlyRunning()
        {
            return GetGmodRunning() ?? SteamProcessChecker.IsGmodRunning(gmodRootPath);
        }

        private bool DeferRuntimeApplyIfGmodRunning(
            bool allowConflictSupersede = false)
        {
            if (!IsGmodCurrentlyRunning())
            {
                return false;
            }

            var conflictedOperationId = allowConflictSupersede &&
                                        configuration.PendingGamRuntimeWrite?.ConflictDetected == true
                ? configuration.PendingGamRuntimeWrite.OperationId
                : null;
            var queued = QueueRuntimeApplyOrRemember(
                "DeferRuntimeApplyIfGmodRunning",
                propagateQueueFailure: true);
            if (queued && !string.IsNullOrWhiteSpace(conflictedOperationId))
            {
                FinalizeRuntimeAttributionConflictSynchronouslyCore(
                    conflictedOperationId);
            }
            return true;
        }

        private bool QueueRuntimeApplyOrRemember(
            string operationName,
            bool propagateQueueFailure = false)
        {
            var queue = QueueRuntimeApplyProvider;
            if (queue == null)
            {
                // Startup can reconcile Smart Asset membership before the UI
                // constructs PendingChangeManager. Persist that runtime intent
                // before returning so a process exit cannot lose it.
                RememberRuntimeApplyDurably(
                    operationName,
                    propagateQueueFailure);
                return false;
            }

            try
            {
                var deferredGeneration = Interlocked.Read(ref deferredApplyGeneration);
                queue.Invoke();
                ClearDeferredRuntimeApply(deferredGeneration, operationName);
                return true;
            }
            catch (Exception ex)
            {
                // Queue providers persist the apply marker. Seal the durable
                // fallback marker BEFORE logging so a throwing warning sink can
                // never prevent recording the fallback or fail a committed mutation.
                RememberRuntimeApplyDurably(
                    operationName,
                    propagateQueueFailure);
                SafeLogWarning(
                    $"Failed to queue deferred runtime apply: {ex.Message}",
                    operationName);
                if (propagateQueueFailure)
                {
                    throw;
                }

                return false;
            }
        }

        private bool RememberRuntimeApplyDurably(
            string operationName,
            bool propagatePersistenceFailure)
        {
            long generation;
            bool oldRequired;
            string? oldPath;
            lock (_saveLock)
            {
                runtimeApplyRequiredWhileQueueUnavailable = true;
                generation = Interlocked.Increment(ref deferredApplyGeneration);
                oldRequired = configuration.PendingRuntimeApplyRequired;
                oldPath = configuration.PendingRuntimeApplyStateStorePath;
                if (oldRequired && string.Equals(oldPath, RuntimeStateStorePath, StringComparison.OrdinalIgnoreCase))
                    return true;

                configuration.PendingRuntimeApplyRequired = true;
                configuration.PendingRuntimeApplyStateStorePath = RuntimeStateStorePath;
            }

            try
            {
                SaveConfigurationImmediatelySynchronously();
                return true;
            }
            catch (Exception ex)
            {
                lock (_saveLock)
                {
                    if (generation == deferredApplyGeneration)
                    {
                        configuration.PendingRuntimeApplyRequired = oldRequired;
                        configuration.PendingRuntimeApplyStateStorePath = oldPath;
                    }
                }
                SafeLogWarning(
                    $"Failed to persist deferred runtime apply: {ex.Message}",
                    operationName);
                if (propagatePersistenceFailure)
                {
                    throw;
                }

                return false;
            }
        }

        private int? GetPendingChangeCount()
        {
            return PendingChangeCountProvider?.Invoke();
        }

        private bool AllowsAutomaticRuntimeApply()
        {
            if (configuration.PendingRuntimeApplyRequired &&
                !PendingChangeManager.TargetsInstall(
                    configuration.PendingRuntimeApplyStateStorePath, RuntimeStateStorePath))
                return false;

            return AllowsAutomaticRuntimeApplyProvider?.Invoke() ??
                PendingChangeManager.AllowsAutomaticApply(pendingPath, RuntimeStateStorePath, errorHandler);
        }

        private (Guid? Marker, long? Deferred) CapturePendingRuntimeApply() =>
            (CaptureRuntimeApplyGenerationProvider?.Invoke(), CaptureDeferredRuntimeApplyGeneration());

        internal long? CaptureDeferredRuntimeApplyGeneration()
        {
            lock (_saveLock)
            {
                var hasDeferred = configuration?.PendingRuntimeApplyRequired == true &&
                    PendingChangeManager.TargetsInstall(
                        configuration.PendingRuntimeApplyStateStorePath, RuntimeStateStorePath);
                return hasDeferred ? deferredApplyGeneration : null;
            }
        }

        private void CompletePendingRuntimeApply(
            (Guid? Marker, long? Deferred) pending, StateMatchResult result)
        {
            if (!result.Succeeded || !result.AppliedFullConfiguration)
                return;

            var marker = result.RecoveredMarkerGeneration ?? pending.Marker;
            if (marker == null && pending.Deferred == null)
                return;

            if (IsGmodCurrentlyRunning())
            {
                if (marker.HasValue)
                {
                    UnretireApplyMarkerGeneration(marker.Value);
                }
                return;
            }

            // Removing the marker raises ChangeApplied. A listener may reload
            // the queue immediately, so persist fallback cleanup first.
            if (pending.Deferred.HasValue)
                ClearDeferredRuntimeApply(pending.Deferred.Value, "UpdateAddonStates");

            if (marker.HasValue)
            {
                try
                {
                    ClearRuntimeApplyIfGenerationProvider?.Invoke(marker.Value);
                }
                catch (Exception ex)
                {
                    // Allow an explicit user retry if durable marker cleanup failed.
                    UnretireApplyMarkerGeneration(marker.Value);
                    // The runtime write succeeded. Do not queue another generation
                    // when it was the removal of the old one that failed.
                    SafeLogWarning(
                        $"The completed runtime apply marker could not be cleared: {ex.Message}",
                        "UpdateAddonStates");
                }
            }
        }

        private void ClearDeferredRuntimeApply(long generation, string operationName)
        {
            string? path;
            lock (_saveLock)
            {
                if (generation != deferredApplyGeneration ||
                    (configuration.PendingRuntimeApplyRequired &&
                     !PendingChangeManager.TargetsInstall(
                         configuration.PendingRuntimeApplyStateStorePath, RuntimeStateStorePath)))
                    return;

                runtimeApplyRequiredWhileQueueUnavailable = false;
                if (!configuration.PendingRuntimeApplyRequired)
                    return;

                path = configuration.PendingRuntimeApplyStateStorePath;
                configuration.PendingRuntimeApplyRequired = false;
                configuration.PendingRuntimeApplyStateStorePath = null;
            }

            try
            {
                SaveConfigurationImmediatelySynchronously();
            }
            catch (Exception ex)
            {
                lock (_saveLock)
                {
                    if (generation == deferredApplyGeneration)
                    {
                        configuration.PendingRuntimeApplyRequired = true;
                        configuration.PendingRuntimeApplyStateStorePath = path;
                        runtimeApplyRequiredWhileQueueUnavailable = true;
                    }
                }
                SafeLogWarning(
                    $"The deferred runtime apply could not be cleared: {ex.Message}",
                    operationName);
            }
        }

        private void LogExperimentEvent(
            string actionType,
            string eventScope = "system",
            string? targetId = null,
            string? result = null,
            long? durationMs = null,
            string? beforeHash = null,
            string? afterHash = null,
            string? expectedHash = null,
            string? errorCode = null,
            string? operationId = null,
            string? assetId = null,
            bool? taskSuccess = null,
            string? finalHash = null,
            string? blMethod = null,
            string? note = null,
            ExperimentEventMetrics? metrics = null,
            string? taskIdOverride = null,
            string? assetLabel = null,
            string? assetDisplayName = null,
            List<string>? fromAssetIds = null,
            List<string>? fromAssetLabels = null,
            List<string>? fromAssetDisplayNames = null,
            string? toAssetId = null,
            string? toAssetLabel = null,
            string? toAssetDisplayName = null,
            string? parentOperationId = null,
            string? stateHashScope = null,
            string? expectedHashScope = null,
            bool? stateChanged = null,
            string? fromAssetResolveMethod = null,
            string? toAssetResolveMethod = null)
        {
            var pendingCount = GetPendingChangeCount();
            var pendingQueued = pendingCount.HasValue ? pendingCount.Value > 0 : (bool?)null;

            eventLogger.LogEvent(
                actionType,
                eventScope: eventScope,
                targetId: targetId,
                result: result,
                durationMs: durationMs,
                beforeHash: beforeHash,
                afterHash: afterHash,
                expectedHash: expectedHash,
                errorCode: errorCode,
                operationId: operationId,
                assetId: assetId,
                taskSuccess: taskSuccess,
                finalHash: finalHash,
                blMethod: blMethod,
                note: note,
                metrics: metrics,
                gmodRunning: GetGmodRunning(),
                pendingChangeQueued: pendingQueued,
                pendingQueueLength: pendingCount,
                taskIdOverride: taskIdOverride,
                assetLabel: assetLabel,
                assetDisplayName: assetDisplayName,
                fromAssetIds: fromAssetIds,
                fromAssetLabels: fromAssetLabels,
                fromAssetDisplayNames: fromAssetDisplayNames,
                toAssetId: toAssetId,
                toAssetLabel: toAssetLabel,
                toAssetDisplayName: toAssetDisplayName,
                parentOperationId: parentOperationId,
                stateHashScope: stateHashScope,
                expectedHashScope: expectedHashScope,
                stateChanged: stateChanged,
                fromAssetResolveMethod: fromAssetResolveMethod,
                toAssetResolveMethod: toAssetResolveMethod);
        }

        private void LogLinkFallbackCopy(string addonId, string context)
        {
            LogExperimentEvent(
                "LinkFallbackCopy",
                eventScope: "system",
                targetId: addonId,
                result: "success",
                errorCode: $"copy_used:{context}");
        }

        private void LogStrictLinkViolation(string addonId, string context)
        {
            LogExperimentEvent(
                "StrictLinkViolation",
                eventScope: "system",
                targetId: addonId,
                result: "fail",
                errorCode: $"strict_link_copy_blocked:{context}");
        }

        private void CreateJunctionWithMetrics(string junctionPath, string targetPath)
        {
            if (DisableMode == DisableMode.Soft)
            {
                return;
            }

            try
            {
                if (Directory.Exists(junctionPath) && junctionService.IsJunction(junctionPath))
                {
                    var existingTarget = junctionService.GetJunctionTarget(junctionPath);
                    var normalizedTarget = Path.GetFullPath(targetPath);
                    if (string.Equals(existingTarget, normalizedTarget, StringComparison.OrdinalIgnoreCase))
                    {
                        return;
                    }
                }
            }
            catch
            {
                // Fall through and attempt creation; metrics will be recorded on success.
            }

            junctionService.CreateJunction(junctionPath, targetPath);
            linkMetricsContext.Value?.RecordJunction();
        }

        private void CopyFileForLinkFallback(string addonId, string source, string destination, string context, bool overwrite = true)
        {
            if (StrictLinkMode)
            {
                LogStrictLinkViolation(addonId, context);
                throw new StrictLinkModeException($"StrictLinkMode blocked File.Copy for addon {addonId} ({context}).");
            }

            LogLinkFallbackCopy(addonId, context);
            long bytes = 0;
            try
            {
                if (File.Exists(source))
                {
                    bytes = new FileInfo(source).Length;
                }
            }
            catch
            {
                bytes = 0;
            }

            File.Copy(source, destination, overwrite);
            linkMetricsContext.Value?.RecordCopy(bytes);
        }

        private static StrictLinkModeException? FindStrictLinkModeException(Exception ex)
        {
            if (ex is StrictLinkModeException strict)
            {
                return strict;
            }

            if (ex is AggregateException aggregate)
            {
                foreach (var inner in aggregate.Flatten().InnerExceptions)
                {
                    var found = FindStrictLinkModeException(inner);
                    if (found != null)
                    {
                        return found;
                    }
                }
            }

            if (ex.InnerException != null)
            {
                return FindStrictLinkModeException(ex.InnerException);
            }

            return null;
        }

    }
}
