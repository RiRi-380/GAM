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
        public async Task LoadConfigurationAsync()
        {
            var backupPath = configPath + ".bak";
            if (File.Exists(configPath) || File.Exists(backupPath))
            {
                try
                {
                    (string Json, JObject Raw, Configuration Value) loaded;
                    var recoveredConfigurationFromBackup = false;
                    try
                    {
                        loaded = await ReadConfigurationFileAsync(configPath);
                    }
                    catch (UnsupportedConfigurationSchemaException)
                    {
                        // A newer GAM owns this profile. Falling back to an older
                        // backup would silently discard its fields on the next save.
                        throw;
                    }
                    catch (Exception primaryException) when (File.Exists(backupPath))
                    {
                        try
                        {
                            loaded = await ReadConfigurationFileAsync(backupPath);
                        }
                        catch (UnsupportedConfigurationSchemaException)
                        {
                            throw;
                        }
                        catch (Exception backupException)
                        {
                            throw new InvalidOperationException(
                                "Both the primary configuration and its backup are unreadable.",
                                new AggregateException(primaryException, backupException));
                        }

                        await RestoreConfigurationBackupAsync(backupPath);
                        recoveredConfigurationFromBackup = true;
                        errorHandler.HandleWarning(
                            "Recovered configuration from config.json.bak; the invalid primary was preserved.",
                            "LoadConfiguration");
                    }

                    var jsonObj = loaded.Raw;
                    configuration = loaded.Value;

                    // This marker was introduced after schema v2. An existing v2
                    // profile without it is not a new profile and must not run the
                    // one-time addonnomount import.
                    var missingInitialRuntimeImportMarker =
                        jsonObj.Property(
                            "initialRuntimeImportCompleted",
                            StringComparison.OrdinalIgnoreCase) == null;

                    var rawSwitchSets = jsonObj.GetValue("switchSets", StringComparison.OrdinalIgnoreCase);
                    var missingSwitchSets = rawSwitchSets == null || rawSwitchSets.Type == JTokenType.Null;
                    var configurationNeedsSave = false;
                    string? currentSchemaSnapshotBeforeNormalization = null;
                    if (configurationMigrationService.RequiresMigration(jsonObj))
                    {
                        var migrationBackupPath =
                            configPath + $".pre-schema-{Configuration.CurrentSchemaVersion}.bak";
                        if (!File.Exists(migrationBackupPath))
                        {
                            File.Copy(configPath, migrationBackupPath, overwrite: false);
                        }

                        var migrationResult = configurationMigrationService.Migrate(
                            jsonObj,
                            configuration,
                            removeLegacyJunctionAsset: DisableMode == DisableMode.Soft);
                        errorHandler.HandleInfo(
                            $"Migrated configuration to schema {Configuration.CurrentSchemaVersion}. " +
                            $"Review assets: {migrationResult.NeedsReviewAssetIds.Count}.",
                            "LoadConfiguration");
                        configurationNeedsSave = true;
                    }
                    else
                    {
                        currentSchemaSnapshotBeforeNormalization =
                            JsonConvert.SerializeObject(configuration);
                        configurationMigrationService.NormalizeCurrentSchema(
                            configuration,
                            removeLegacyJunctionAsset: DisableMode == DisableMode.Soft);
                        MigrateSystemAssetNames();

                        if (missingInitialRuntimeImportMarker)
                        {
                            configuration.InitialRuntimeImportCompleted = true;
                            configuration.InitialRuntimeImportCompletedAtUtc ??= DateTime.UtcNow;
                        }
                    }

                    // Fix any invalid CurrentVersion values
                    FixInvalidCurrentVersions();
                    configuration.PathState ??= new PathState();

                    if (currentSchemaSnapshotBeforeNormalization != null)
                    {
                        var currentSchemaWasNormalized = !string.Equals(
                            currentSchemaSnapshotBeforeNormalization,
                            JsonConvert.SerializeObject(configuration),
                            StringComparison.Ordinal);
                        // Preserve a byte-for-byte backup restore as recovery
                        // evidence; the next ordinary load persists the same
                        // idempotent current-schema repairs.
                        configurationNeedsSave = missingInitialRuntimeImportMarker ||
                            ((currentSchemaWasNormalized || missingSwitchSets) &&
                             !recoveredConfigurationFromBackup);
                    }

                    if (configurationNeedsSave)
                    {
                        await SaveConfigurationImmediatelyAsync();
                    }
                }
                catch (Exception ex)
                {
                    errorHandler.HandleError(ex, "Failed to load configuration", ErrorSeverity.Error);
                    throw;
                }
            }
        }

        private async Task<(string Json, JObject Raw, Configuration Value)> ReadConfigurationFileAsync(
            string path)
        {
            var json = await Task.Run(() => File.ReadAllText(path, Encoding.UTF8));
            if (string.IsNullOrWhiteSpace(json))
            {
                throw new InvalidOperationException("Configuration file is empty");
            }

            try
            {
                var raw = JObject.Parse(json);
                configurationMigrationService.EnsureSupportedSchema(raw);
                var value = JsonConvert.DeserializeObject<Configuration>(
                    json,
                    new JsonSerializerSettings
                    {
                        MissingMemberHandling = MissingMemberHandling.Ignore
                    }) ?? throw new InvalidOperationException("Configuration deserialized to null.");
                if (value.SwitchSets.Any(set => set == null) ||
                    value.SwitchSets.Select(set => set.Id).Distinct(StringComparer.Ordinal).Count() != value.SwitchSets.Count ||
                    value.SwitchSets.Select(set => set.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != value.SwitchSets.Count)
                {
                    throw new JsonSerializationException("Switch sets contain an empty entry or duplicate ID or name.");
                }
                return (json, raw, value);
            }
            catch (UnsupportedConfigurationSchemaException)
            {
                throw;
            }
            catch (JsonException ex)
            {
                throw new InvalidOperationException($"Invalid configuration file format: {ex.Message}", ex);
            }
        }

        private async Task RestoreConfigurationBackupAsync(string backupPath)
        {
            var tempPath = configPath + $".{Guid.NewGuid():N}.recovery.tmp";
            var corruptArchivePath =
                configPath + $".corrupt-{DateTime.UtcNow:yyyyMMddHHmmssfff}-{Guid.NewGuid():N}.bak";
            try
            {
                await Task.Run(() => ExecuteWithConfigurationPathMutex(() =>
                {
                    File.Copy(backupPath, tempPath, overwrite: false);
                    if (File.Exists(configPath))
                    {
                        File.Replace(tempPath, configPath, corruptArchivePath);
                    }
                    else
                    {
                        File.Move(tempPath, configPath);
                    }
                }));
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch (Exception ex)
                {
                    errorHandler.HandleWarning(
                        $"Failed to clean up configuration recovery temp file: {ex.Message}",
                        "LoadConfiguration");
                }
            }
        }
        
        private void MigrateSystemAssetNames()
        {
            // Find and update Subscribe asset
            var subscribeAsset = configuration.Assets.FirstOrDefault(a =>
                a.IsSystem && (a.Name == "サブスクライブ" || a.Name == "サブスクライブアセット" || a.Name == "Subscribe" || a.Name == "Subscribe Asset"));
            if (subscribeAsset != null)
            {
                subscribeAsset.Name = "Subscribe Asset";
                if (string.IsNullOrEmpty(subscribeAsset.Id))
                {
                    subscribeAsset.Id = "subscribe-system-asset";
                }
            }
            
            // Find and update Junction asset  
            var junctionAsset = configuration.Assets.FirstOrDefault(a =>
                a.IsSystem && (a.Name == "ジャンクション" || a.Name == "Junction"));
            if (junctionAsset != null)
            {
                junctionAsset.Name = "Junction";
                if (string.IsNullOrEmpty(junctionAsset.Id) || junctionAsset.Id != "junction-system-asset")
                {
                    junctionAsset.Id = "junction-system-asset";
                }
            }
        }
        
        private void FixInvalidCurrentVersions()
        {
            foreach (var asset in configuration.Assets)
            {
                // CurrentVersionが-1の場合、0に修正
                if (asset.CurrentVersion == -1)
                {
                    // [AddonManager] Fixing invalid CurrentVersion -1 for asset '{asset.Name}' to 0
                    asset.CurrentVersion = 0;
                }
                
                // インポートベースラインがある場合でも、CurrentVersionは0以上であるべき
                if (asset.CurrentVersion < 0 ||
                    (asset.CurrentVersion > 0 &&
                     asset.VersionHistory.All(
                         version => version.Version != asset.CurrentVersion)))
                {
                    // Missing/invalid version labels must not survive normalization.
                    asset.CurrentVersion = 0;
                }
            }
        }

        public async Task SaveConfigurationAsync()
        {
            if (configuration != null)
            {
                lock (_saveLock)
                {
                    configuration.LastUpdated = DateTime.UtcNow;
                }
            }

            RequestSave();
            await Task.CompletedTask; // 非同期メソッドを維持
            }
        
        /// <summary>
        /// 設定を即座に保存（デバウンスを無視）
        /// </summary>
        public async Task SaveConfigurationImmediatelyAsync()
        {
            errorHandler.HandleInfo($"SaveConfigurationImmediatelyAsync: Starting immediate save. Current assets count: {configuration.Assets.Count}", "SaveConfiguration");
            
            // Initialize WorkshopIconResolver
            lock (_saveLock)
            {
                _saveDebounceTimer.Change(Timeout.Infinite, Timeout.Infinite);
                _saveRequested = false;
            }
            
            // Initialize WorkshopIconResolver
            await SaveConfigurationInternalAsync();
            errorHandler.HandleInfo("SaveConfigurationImmediatelyAsync: Save completed", "SaveConfiguration");
        }
        
        /// <summary>
        // Initialize WorkshopIconResolver
        /// </summary>
        private void RequestSave()
        {
            lock (_saveLock)
            {
                _saveRequested = true;
                _saveDebounceTimer.Change(_saveDebounceMilliseconds, Timeout.Infinite);
            }
        }

        /// <summary>
        // Initialize WorkshopIconResolver
        private void OnSaveDebounceTimer(object? state)
        {
            _ = ExecutePendingSaveAsyncSafe();
        }

        private async Task ExecutePendingSaveAsyncSafe()
        {
            try
            {
                await ExecutePendingSaveAsync();
            }
            catch (Exception ex)
            {
                errorHandler.HandleError(ex, "SaveConfiguration", ErrorSeverity.Error);
            }
        }

        private async Task ExecutePendingSaveAsync()
        {
            lock (_saveLock)
            {
                if (!_saveRequested) return;
                _saveRequested = false;
            }
            await SaveConfigurationInternalAsync();
        }
        
        /// <summary>
        // Initialize WorkshopIconResolver
        internal Func<Task>? BeforeConfigurationSaveForTestingAsync { get; set; }

        private async Task SaveConfigurationInternalAsync()
        {
            await _configurationSaveGate.WaitAsync();
            try
            {
                if (BeforeConfigurationSaveForTestingAsync != null)
                {
                    await BeforeConfigurationSaveForTestingAsync();
                }

                await SaveConfigurationCoreAsync();
            }
            finally
            {
                _configurationSaveGate.Release();
            }
        }

        private async Task SaveConfigurationCoreAsync()
        {
            const int maxRetries = 3;
            string? json = null;

            for (int attempt = 0; attempt < maxRetries; attempt++)
            {
                try
                {
                    // Initialize WorkshopIconResolver
                    lock (_saveLock)
                    {
                        var now = DateTime.UtcNow;
                        configuration.LastUpdated = now;

                        // Create a manual snapshot to avoid "collection was modified" errors
                        // Take snapshots of keys/values first to minimize race window
                        var addonMetadataSnapshot = configuration.AddonMetadata.Keys.ToArray()
                            .Where(k => configuration.AddonMetadata.ContainsKey(k))
                            .ToDictionary(k => k, k =>
                            {
                                configuration.AddonMetadata.TryGetValue(k, out var v);
                                return v;
                            })
                            .Where(kvp => kvp.Value != null)
                            .ToDictionary(kvp => kvp.Key, kvp => kvp.Value);

                        var junctionHistorySnapshot = configuration.JunctionHistory.Keys.ToArray()
                            .Where(k => configuration.JunctionHistory.ContainsKey(k))
                            .ToDictionary(k => k, k =>
                            {
                                configuration.JunctionHistory.TryGetValue(k, out var v);
                                return v?.ToList() ?? new List<string>();
                            });

                        var configCopy = new Configuration
                        {
                            SchemaVersion = configuration.SchemaVersion,
                            Version = configuration.Version,
                            LastUpdated = now,
                            Assets = configuration.Assets.ToList(),
                            AssetGroups = configuration.AssetGroups.ToList(),
                            SwitchSets = configuration.SwitchSets.ToList(),
                            MaxNestedGroupDepth = configuration.MaxNestedGroupDepth,
                            AddonMetadata = addonMetadataSnapshot,
                            JunctionHistory = junctionHistorySnapshot,
                            PathState = configuration.PathState ?? new PathState(),
                            InitialRuntimeImportCompleted = configuration.InitialRuntimeImportCompleted,
                            InitialRuntimeImportCompletedAtUtc = configuration.InitialRuntimeImportCompletedAtUtc,
                            SubscriptionBaselineInitialized = configuration.SubscriptionBaselineInitialized,
                            KnownSubscribedAddonIds = configuration.KnownSubscribedAddonIds?.ToList() ?? new List<string>(),
                            SubscriptionFirstSeenAtUtc =
                                configuration.SubscriptionFirstSeenAtUtc != null
                                    ? new Dictionary<string, DateTime>(
                                        configuration.SubscriptionFirstSeenAtUtc,
                                        StringComparer.Ordinal)
                                    : new Dictionary<string, DateTime>(StringComparer.Ordinal),
                            RetainMissingAssetReferences = configuration.RetainMissingAssetReferences,
                            GamAppliedRuntimeBaselineInitialized =
                                configuration.GamAppliedRuntimeBaselineInitialized,
                            LastGamAppliedAddonStates =
                                new Dictionary<string, bool>(
                                    configuration.LastGamAppliedAddonStates ??
                                    new Dictionary<string, bool>(),
                                    StringComparer.Ordinal),
                            LastGamAppliedRuntimeAtUtc =
                                configuration.LastGamAppliedRuntimeAtUtc,
                            LastGamAppliedStateStorePath =
                                configuration.LastGamAppliedStateStorePath,
                            GmodObservationBaselineInitialized =
                                configuration.GmodObservationBaselineInitialized,
                            LastObservedGmodAddonStates =
                                new Dictionary<string, bool>(
                                    configuration.LastObservedGmodAddonStates ??
                                    new Dictionary<string, bool>(),
                                    StringComparer.Ordinal),
                            LastObservedGmodRuntimeAtUtc =
                                configuration.LastObservedGmodRuntimeAtUtc,
                            LastObservedGmodStateStorePath =
                                configuration.LastObservedGmodStateStorePath,
                            PendingGamRuntimeWrite =
                                configuration.PendingGamRuntimeWrite == null
                                    ? null
                                    : new PendingGamRuntimeWrite
                                    {
                                        OperationId = configuration.PendingGamRuntimeWrite.OperationId,
                                        TargetStates = new Dictionary<string, bool>(
                                            configuration.PendingGamRuntimeWrite.TargetStates ??
                                            new Dictionary<string, bool>(),
                                            StringComparer.Ordinal),
                                        PreviousStates = new Dictionary<string, bool>(
                                            configuration.PendingGamRuntimeWrite.PreviousStates ??
                                            new Dictionary<string, bool>(),
                                            StringComparer.Ordinal),
                                        CreatedAtUtc = configuration.PendingGamRuntimeWrite.CreatedAtUtc,
                                        StateStorePath = configuration.PendingGamRuntimeWrite.StateStorePath,
                                        IsOneTimeApply = configuration.PendingGamRuntimeWrite.IsOneTimeApply,
                                        ConflictDetected =
                                            configuration.PendingGamRuntimeWrite.ConflictDetected
                                    },
                            PendingRuntimeApplyRequired =
                                configuration.PendingRuntimeApplyRequired,
                            PendingRuntimeApplyStateStorePath =
                                configuration.PendingRuntimeApplyStateStorePath,
                            GmodAttributionMigrationPending =
                                configuration.GmodAttributionMigrationPending
                        };

                        // Initialize WorkshopIconResolver
                        json = JsonConvert.SerializeObject(configCopy, Formatting.Indented);
                    }
                    break; // Success, exit retry loop
                }
                catch (InvalidOperationException ex) when (ex.Message.Contains("Collection was modified"))
                {
                    if (attempt < maxRetries - 1)
                    {
                        errorHandler.HandleWarning($"Configuration snapshot failed (attempt {attempt + 1}/{maxRetries}), retrying...", "SaveConfiguration");
                        await Task.Delay(50 * (attempt + 1)); // Progressive delay
                        continue;
                    }
                    throw; // Rethrow on final attempt
                }
            }

            if (string.IsNullOrEmpty(json))
            {
                var snapshotError = new InvalidOperationException(
                    "Failed to create configuration snapshot.");
                errorHandler.HandleError(
                    snapshotError,
                    "Failed to save configuration - could not create snapshot",
                    ErrorSeverity.Error);
                throw snapshotError;
            }

            var tempPath = configPath + $".{Guid.NewGuid():N}.tmp";
            try
            {
                var backupPath = configPath + ".bak";

                await Task.Run(() => ExecuteWithConfigurationPathMutex(() =>
                {
                    File.WriteAllText(tempPath, json);

                    if (File.Exists(configPath))
                    {
                        File.Replace(tempPath, configPath, backupPath);
                    }
                    else
                    {
                        File.Move(tempPath, configPath);
                    }
                }));

                errorHandler.HandleInfo($"Configuration saved successfully (atomic). Assets count: {configuration.Assets.Count}", "SaveConfiguration");
            }
            catch (Exception ex)
            {
                errorHandler.HandleError(ex, "Failed to save configuration", ErrorSeverity.Error);
                throw;
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch (Exception)
                {
                    // Failed to clean up temp file - not critical
                    errorHandler.HandleInfo($"Failed to clean up temp file", "SaveConfiguration");
                }
            }
        }

        private void ExecuteWithConfigurationPathMutex(Action action)
        {
            using var pathMutex = new Mutex(
                initiallyOwned: false,
                name: configurationPathMutexName);
            var acquired = false;
            try
            {
                try
                {
                    acquired = pathMutex.WaitOne(ConfigurationPathMutexTimeout);
                }
                catch (AbandonedMutexException)
                {
                    acquired = true;
                }

                if (!acquired)
                {
                    throw new TimeoutException(
                        $"Timed out after {ConfigurationPathMutexTimeout.TotalSeconds:0} seconds " +
                        "while waiting to save the shared GAM configuration.");
                }

                action();
            }
            finally
            {
                if (acquired)
                {
                    pathMutex.ReleaseMutex();
                }
            }
        }

        private static string BuildConfigurationPathMutexName(string path)
        {
            var normalizedPath = Path.GetFullPath(path)
                .Trim()
                .ToUpperInvariant();
            using var sha = SHA256.Create();
            var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(normalizedPath));
            var hex = BitConverter.ToString(hash).Replace("-", string.Empty);
            return "GmodAddonManager_Configuration_" + hex;
        }
        
        /// <summary>
        // Initialize WorkshopIconResolver
    }
}
