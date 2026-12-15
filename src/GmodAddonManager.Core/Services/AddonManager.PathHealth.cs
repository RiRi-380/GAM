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
        private List<string> GetVisibleWorkshopDirectoriesOrEmpty(string operationName)
        {
            return GetWorkshopDirectoriesOrEmpty("*", operationName)
                .Where(path =>
                {
                    var name = Path.GetFileName(path);
                    return !string.IsNullOrEmpty(name) && !name.StartsWith(".", StringComparison.Ordinal);
                })
                .ToList();
        }

        private void LogPathSnapshot(PathSnapshot snapshot, string operationName)
        {
            errorHandler.HandleInfo(
                $"Path snapshot: steamRoot={snapshot.SteamRootPath ?? "<none>"}, " +
                $"gmod={snapshot.GmodInstall?.InstallPath ?? "<none>"} ({snapshot.GmodInstall?.Confidence.ToString() ?? "None"}), " +
                $"workshop={snapshot.ActiveWorkshopRoot?.RootPath ?? "<none>"} ({snapshot.ActiveWorkshopRoot?.Confidence.ToString() ?? "None"}), " +
                $"cache={snapshot.GmodCacheWorkshopPath ?? "<none>"}",
                operationName);

            foreach (var issue in snapshot.HealthIssues)
            {
                errorHandler.HandleWarning($"Path snapshot issue: {issue}", operationName);
            }
        }

        private PathSnapshot DetectCurrentPathSnapshot()
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(customGmodInstallPath) ||
                    !string.IsNullOrWhiteSpace(customWorkshopPath))
                {
                    if (PathOverrideResolver.TryCreateSnapshot(
                            customGmodInstallPath,
                            customWorkshopPath,
                            out var overrideSnapshot,
                            out var overrideError))
                    {
                        LogPathSnapshot(overrideSnapshot, "PathHealth.CustomPathOverride");
                        return overrideSnapshot;
                    }

                    errorHandler.HandleWarning($"Failed to refresh custom path snapshot: {overrideError}", "PathHealth");
                }

                var snapshot = steamPathDetector.DetectPathSnapshot();
                LogPathSnapshot(snapshot, "PathHealth");
                return snapshot;
            }
            catch (Exception ex)
            {
                errorHandler.HandleWarning($"Failed to refresh path snapshot: {ex.Message}", "PathHealth");
                return pathSnapshot ?? new PathSnapshot
                {
                    HealthIssues = new[] { $"Failed to refresh path snapshot: {ex.Message}" }
                };
            }
        }

        private void RecordCurrentPathState()
        {
            configuration.PathState ??= new PathState();
            // The constructor already resolved the startup paths. Re-running discovery here
            // used to traverse every Workshop directory for a second time before any window
            // could be shown. Manual path-health operations still request a fresh snapshot.
            var snapshot = pathSnapshot ?? DetectCurrentPathSnapshot();
            PathHealthService.UpdatePathState(configuration, snapshot, managerPath, addonsPath);
        }

        public PathHealthReport GetPathHealthReport()
        {
            configuration.PathState ??= new PathState();
            var snapshot = DetectCurrentPathSnapshot();
            return PathHealthService.BuildReport(configuration, snapshot, managerPath, addonsPath);
        }

        public async Task<PathHealthOperationResult> RepairStalePathMetadataAsync()
        {
            var report = GetPathHealthReport();
            PathHealthOperationResult result;
            await assetStatesGate.WaitAsync();
            try
            {
                using var tx = BeginConfigurationTransaction();
                try
                {
                    result = PathHealthService.RepairMetadata(configuration, report.MetadataRepairCandidates);
                    if (result.ChangedCount > 0)
                    {
                        await SaveConfigurationFromTransactionAsync(tx);
                        InvalidateWorkshopScanCache();
                    }
                }
                catch
                {
                    RollbackConfigurationTransaction(tx, nameof(RepairStalePathMetadataAsync));
                    throw;
                }
            }
            finally
            {
                assetStatesGate.Release();
            }

            return result;
        }

        public async Task<PathHealthOperationResult> MigrateAddonNoMountEntriesAsync(AddonNoMountMigrationPlan? approvedPlan = null)
        {
            var current = GetPathHealthReport().AddonNoMountMigrationPlan;
            if (approvedPlan != null &&
                (!PathReferencesEqual(approvedPlan.SourcePath, current.SourcePath) ||
                 !PathReferencesEqual(approvedPlan.TargetPath, current.TargetPath) ||
                 !approvedPlan.ToMigrateIds.SequenceEqual(current.ToMigrateIds, StringComparer.Ordinal)))
            {
                return new PathHealthOperationResult
                {
                    RequiresNewPreview = true,
                    SkippedCount = approvedPlan.ToMigrateIds.Count
                };
            }
            var plan = approvedPlan ?? current;
            if (plan.HasWork && IsGmodCurrentlyRunning())
            {
                return new PathHealthOperationResult { SkippedCount = plan.ToMigrateIds.Count };
            }
            var result = PathHealthService.MigrateAddonNoMountEntries(plan);
            if (result.ChangedCount > 0)
            {
                await SaveConfigurationImmediatelyAsync();
            }

            return result;
        }

        public async Task<PathHealthOperationResult> MigrateManagedDataAsync()
        {
            var report = GetPathHealthReport();
            var result = PathHealthService.MigrateManagedData(
                report.ManagedDataMigrationCandidates,
                managerPath,
                addonsPath);
            int metadataUpdates;
            await assetStatesGate.WaitAsync();
            try
            {
                using var tx = BeginConfigurationTransaction();
                try
                {
                    metadataUpdates = UpdateManagedDataMetadata(report.ManagedDataMigrationCandidates);
                    if (result.MovedCount > 0 || metadataUpdates > 0)
                    {
                        await SaveConfigurationFromTransactionAsync(tx);
                    }
                }
                catch
                {
                    RollbackConfigurationTransaction(tx, nameof(MigrateManagedDataAsync));
                    throw;
                }
            }
            finally
            {
                assetStatesGate.Release();
            }

            result.ChangedCount += metadataUpdates;
            return result;
        }

        private int UpdateManagedDataMetadata(IEnumerable<ManagedDataMigrationCandidate> candidates)
        {
            var changed = 0;

            foreach (var candidate in candidates)
            {
                if (!PathExists(candidate.TargetPath) || PathExists(candidate.SourcePath))
                {
                    continue;
                }

                foreach (var addon in configuration.AddonMetadata.Values)
                {
                    if (PathReferencesEqual(addon.FolderPath, candidate.SourcePath))
                    {
                        addon.FolderPath = candidate.TargetPath;
                        addon.IsGmaFile = !candidate.IsDirectory &&
                                          candidate.TargetPath.EndsWith(".gma", StringComparison.OrdinalIgnoreCase);
                        changed++;
                    }

                    if (PathReferencesEqual(addon.LocalManagedPath, candidate.SourcePath))
                    {
                        addon.LocalManagedPath = candidate.TargetPath;
                        changed++;
                    }
                }
            }

            return changed;
        }

        private static bool PathExists(string? path)
        {
            return !string.IsNullOrWhiteSpace(path) && (File.Exists(path) || Directory.Exists(path));
        }

        private static bool PathReferencesEqual(string? left, string? right)
        {
            if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
            {
                return false;
            }

            try
            {
                return string.Equals(NormalizeLocalPath(left), NormalizeLocalPath(right), StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);
            }
        }

        private List<string> GetWorkshopDirectoriesOrEmpty(string searchPattern, string operationName)
        {
            if (string.IsNullOrWhiteSpace(workshopPath) || !Directory.Exists(workshopPath))
            {
                errorHandler.HandleWarning(
                    $"Workshop path does not exist; treating it as empty. Path: {workshopPath}",
                    operationName);
                return new List<string>();
            }

            try
            {
                return Directory.GetDirectories(workshopPath, searchPattern).ToList();
            }
            catch (DirectoryNotFoundException)
            {
                errorHandler.HandleWarning(
                    $"Workshop path disappeared during scan; treating it as empty. Path: {workshopPath}",
                    operationName);
                return new List<string>();
            }
        }

    }
}
