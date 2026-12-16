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
            string? backupRecoveredWarning = null;
            string? migratedInfo = null;
            Exception? loadException = null;

            // Ordered exclusive reload boundary (L1 -> L2 -> L3) so no concurrent
            // mutation, runtime apply, or in-flight save can interleave with reload.
            await assetStatesGate.WaitAsync().ConfigureAwait(false);
            try
            {
                await _runtimeReconcileGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    await _configurationSaveGate.WaitAsync().ConfigureAwait(false);
                    try
                    {
                        var backupPath = configPath + ".bak";
                        if (File.Exists(configPath) || File.Exists(backupPath))
                        {
                            (string Json, JObject Raw, Configuration Value) loaded;
                            var recoveredConfigurationFromBackup = false;
                            try
                            {
                                loaded = await ReadConfigurationFileAsync(configPath).ConfigureAwait(false);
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
                                    loaded = await ReadConfigurationFileAsync(backupPath).ConfigureAwait(false);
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

                                await RestoreConfigurationBackupAsync(backupPath).ConfigureAwait(false);
                                recoveredConfigurationFromBackup = true;
                                backupRecoveredWarning =
                                    "Recovered configuration from config.json.bak; the invalid primary was preserved.";
                            }

                            // Parse, migrate, and normalize into a detached Configuration before
                            // publishing to live RAM or clearing any faulted rollback latch.
                            var jsonObj = loaded.Raw;
                            var detachedConfig = loaded.Value;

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
                                    detachedConfig,
                                    removeLegacyJunctionAsset: DisableMode == DisableMode.Soft);
                                migratedInfo =
                                    $"Migrated configuration to schema {Configuration.CurrentSchemaVersion}. " +
                                    $"Review assets: {migrationResult.NeedsReviewAssetIds.Count}.";
                                configurationNeedsSave = true;
                            }
                            else
                            {
                                currentSchemaSnapshotBeforeNormalization =
                                    JsonConvert.SerializeObject(detachedConfig);
                                configurationMigrationService.NormalizeCurrentSchema(
                                    detachedConfig,
                                    removeLegacyJunctionAsset: DisableMode == DisableMode.Soft);
                                MigrateSystemAssetNames(detachedConfig);

                                if (missingInitialRuntimeImportMarker)
                                {
                                    detachedConfig.InitialRuntimeImportCompleted = true;
                                    detachedConfig.InitialRuntimeImportCompletedAtUtc ??= DateTime.UtcNow;
                                }
                            }

                            // Fix any invalid CurrentVersion values on detached instance.
                            FixInvalidCurrentVersions(detachedConfig);
                            detachedConfig.PathState ??= new PathState();

                            if (currentSchemaSnapshotBeforeNormalization != null)
                            {
                                var currentSchemaWasNormalized = !string.Equals(
                                    currentSchemaSnapshotBeforeNormalization,
                                    JsonConvert.SerializeObject(detachedConfig),
                                    StringComparison.Ordinal);
                                // Preserve a byte-for-byte backup restore as recovery
                                // evidence; the next ordinary load persists the same
                                // idempotent current-schema repairs.
                                configurationNeedsSave = missingInitialRuntimeImportMarker ||
                                    ((currentSchemaWasNormalized || missingSwitchSets) &&
                                     !recoveredConfigurationFromBackup);
                            }

                            // Atomically publish verified configuration and clear any prior faulted rollback latch.
                            lock (_saveLock)
                            {
                                _saveDebounceTimer.Change(Timeout.Infinite, Timeout.Infinite);
                                _saveRequested = false;
                                configuration = detachedConfig;
                                _provisionalRollbackBase = null;
                                _provisionalTransactionId = 0;
                                _provisionalCoversRuntimeFields = false;
                                _configurationRollbackFaulted = false;
                                Interlocked.Increment(ref _configMutationVersion);
                            }

                            if (configurationNeedsSave)
                            {
                                await SaveConfigurationCoreAsync(owningTransactionId: 0).ConfigureAwait(false);
                            }
                        }
                    }
                    finally
                    {
                        _configurationSaveGate.Release();
                    }
                }
                finally
                {
                    _runtimeReconcileGate.Release();
                }
            }
            catch (Exception ex)
            {
                loadException = ex;
            }
            finally
            {
                assetStatesGate.Release();
            }

            // Invoke external error/log sinks strictly outside L1, L2, and L3.
            if (backupRecoveredWarning != null)
            {
                SafeLogWarning(backupRecoveredWarning, "LoadConfiguration");
            }
            if (migratedInfo != null)
            {
                SafeLogInfo(migratedInfo, "LoadConfiguration");
            }
            if (loadException != null)
            {
                errorHandler.HandleError(loadException, "Failed to load configuration", ErrorSeverity.Error);
                throw loadException;
            }
        }

        private async Task<(string Json, JObject Raw, Configuration Value)> ReadConfigurationFileAsync(
            string path)
        {
            var json = await Task.Run(() => File.ReadAllText(path, Encoding.UTF8)).ConfigureAwait(false);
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
        
        private static void MigrateSystemAssetNames(Configuration target)
        {
            // Find and update Subscribe asset
            var subscribeAsset = target.Assets.FirstOrDefault(a =>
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
            var junctionAsset = target.Assets.FirstOrDefault(a =>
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
        
        private static void FixInvalidCurrentVersions(Configuration target)
        {
            foreach (var asset in target.Assets)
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
        public Task SaveConfigurationImmediatelyAsync()
        {
            return SaveConfigurationImmediatelyCoreAsync(owningTransactionId: 0);
        }

        private Task SaveRuntimeJournalConfigurationImmediatelyAsync()
        {
            return SaveConfigurationImmediatelyCoreAsync(
                owningTransactionId: 0,
                requireLiveRuntimePersist: true);
        }

        private async Task SaveConfigurationImmediatelyCoreAsync(
            long owningTransactionId,
            bool requireLiveRuntimePersist = false)
        {
            int assetCount;
            lock (_saveLock)
            {
                assetCount = configuration.Assets.Count;
                _saveDebounceTimer.Change(Timeout.Infinite, Timeout.Infinite);
                _saveRequested = false;
            }

            SafeLogInfo(
                $"SaveConfigurationImmediatelyAsync: Starting immediate save. Current assets count: {assetCount}",
                "SaveConfiguration");

            await SaveConfigurationInternalAsync(owningTransactionId, requireLiveRuntimePersist)
                .ConfigureAwait(false);
            SafeLogInfo("SaveConfigurationImmediatelyAsync: Save completed", "SaveConfiguration");
        }

        internal Action? BeforeRollbackRestoreForTesting { get; set; }
        internal Action? OnProvisionalSaveQueuedForTesting { get; set; }

        private readonly struct ConfigurationTransaction : IDisposable
        {
            private readonly AddonManager _owner;
            public long Id { get; }
            public Configuration RollbackSnapshot { get; }
            public bool CanceledPendingDebounce { get; }

            public ConfigurationTransaction(
                AddonManager owner,
                long id,
                Configuration rollbackSnapshot,
                bool canceledPendingDebounce)
            {
                _owner = owner;
                Id = id;
                RollbackSnapshot = rollbackSnapshot;
                CanceledPendingDebounce = canceledPendingDebounce;
            }

            public void Dispose()
            {
                _owner?.ReleaseProvisionalTransactionIfActive(Id, CanceledPendingDebounce);
            }
        }

        private ConfigurationTransaction BeginConfigurationTransaction(
            Configuration? preCapturedRollback = null,
            bool coversRuntimeFields = false)
        {
            Configuration rollback;
            long txId;
            bool canceledPendingDebounce = false;
            lock (_saveLock)
            {
                if (_configurationRollbackFaulted)
                {
                    throw new InvalidOperationException(
                        "Configuration rollback previously faulted; reload configuration before starting new mutations.");
                }
                if (_provisionalTransactionId != 0)
                {
                    throw new InvalidOperationException(
                        "A provisional configuration transaction is already active.");
                }

                rollback = preCapturedRollback ?? CloneConfiguration(configuration);
                txId = Interlocked.Increment(ref _nextTransactionId);
                _provisionalRollbackBase = rollback;
                _provisionalTransactionId = txId;
                _provisionalCoversRuntimeFields = coversRuntimeFields;
                if (coversRuntimeFields)
                {
                    _saveDebounceTimer.Change(Timeout.Infinite, Timeout.Infinite);
                    canceledPendingDebounce = _saveRequested;
                    _saveRequested = false;
                }
            }

            return new ConfigurationTransaction(this, txId, rollback, canceledPendingDebounce);
        }

        private void ReleaseProvisionalTransactionIfActive(long transactionId, bool restoreCanceledDebounce = false)
        {
            if (transactionId == 0)
            {
                return;
            }

            lock (_saveLock)
            {
                // Preserve the rollback overlay while faulted so non-owning saves
                // never serialize partially rolled-back RAM.
                if (_provisionalTransactionId == transactionId && !_configurationRollbackFaulted)
                {
                    _provisionalRollbackBase = null;
                    _provisionalTransactionId = 0;
                    _provisionalCoversRuntimeFields = false;
                    if (restoreCanceledDebounce && !_saveRequested)
                    {
                        _saveRequested = true;
                        _saveDebounceTimer.Change(_saveDebounceMilliseconds, Timeout.Infinite);
                    }
                }
            }
        }

        private Task SaveConfigurationFromTransactionAsync(ConfigurationTransaction transaction)
        {
            OnProvisionalSaveQueuedForTesting?.Invoke();
            return SaveConfigurationImmediatelyCoreAsync(transaction.Id);
        }

        private void SaveConfigurationFromTransactionSynchronously(ConfigurationTransaction transaction)
        {
            OnProvisionalSaveQueuedForTesting?.Invoke();
            Task.Run(() => SaveConfigurationImmediatelyCoreAsync(transaction.Id))
                .GetAwaiter()
                .GetResult();
        }

        private void RollbackConfigurationTransaction(
            ConfigurationTransaction transaction,
            string operationName,
            Action? customInPlaceRollback = null,
            bool restoreFullConfiguration = false)
        {
            lock (_saveLock)
            {
                var rollbackSucceeded = false;
                try
                {
                    BeforeRollbackRestoreForTesting?.Invoke();
                    if (customInPlaceRollback != null)
                    {
                        customInPlaceRollback();
                    }
                    else if (restoreFullConfiguration)
                    {
                        RestoreConfigurationInPlace(configuration, transaction.RollbackSnapshot);
                    }
                    else
                    {
                        RestoreUserGraphInPlace(configuration, transaction.RollbackSnapshot);
                    }
                    rollbackSucceeded = true;
                }
                catch (Exception rollbackEx)
                {
                    _configurationRollbackFaulted = true;
                    SafeLogWarning(
                        $"Failed to restore in-memory configuration after {operationName} error: {rollbackEx.Message}",
                        operationName);
                }
                finally
                {
                    if (rollbackSucceeded && _provisionalTransactionId == transaction.Id)
                    {
                        _provisionalRollbackBase = null;
                        _provisionalTransactionId = 0;
                        _provisionalCoversRuntimeFields = false;
                        _configurationRollbackFaulted = false;
                        if (transaction.CanceledPendingDebounce && !_saveRequested)
                        {
                            _saveRequested = true;
                            _saveDebounceTimer.Change(_saveDebounceMilliseconds, Timeout.Infinite);
                        }
                    }
                }
            }
        }

        private List<Asset> GetCommittedAssetsSnapshotForRuntime()
        {
            lock (_saveLock)
            {
                var userGraphSource = _provisionalRollbackBase ?? configuration;
                var runtimeSource = (_provisionalCoversRuntimeFields || _configurationRollbackFaulted) &&
                    _provisionalRollbackBase != null
                    ? _provisionalRollbackBase
                    : configuration;
                return BuildMergedAssetsLocked(userGraphSource, runtimeSource);
            }
        }

        private static List<Asset> BuildMergedAssetsLocked(
            Configuration userGraphSource,
            Configuration runtimeSource)
        {
            if (ReferenceEquals(userGraphSource, runtimeSource))
            {
                return runtimeSource.Assets.ToList();
            }

            var liveGmodDisabled = runtimeSource.Assets.FirstOrDefault(asset =>
                string.Equals(
                    asset.Id,
                    SystemAssetDefinitions.GmodDisabledId,
                    StringComparison.Ordinal));
            var merged = new List<Asset>(userGraphSource.Assets.Count);
            var replacedGmodDisabled = false;
            foreach (var asset in userGraphSource.Assets)
            {
                if (liveGmodDisabled != null &&
                    string.Equals(
                        asset.Id,
                        SystemAssetDefinitions.GmodDisabledId,
                        StringComparison.Ordinal))
                {
                    merged.Add(CloneAssetWithRuntimeMembership(asset, liveGmodDisabled));
                    replacedGmodDisabled = true;
                }
                else
                {
                    merged.Add(asset);
                }
            }

            if (liveGmodDisabled != null && !replacedGmodDisabled)
            {
                var insertIndex = merged.Any(asset =>
                    string.Equals(
                        asset.Id,
                        SystemAssetDefinitions.SubscribeId,
                        StringComparison.Ordinal))
                    ? 1
                    : 0;
                merged.Insert(Math.Min(insertIndex, merged.Count), CloneAssetForSerialization(liveGmodDisabled));
            }

            return merged;
        }

        private static Asset CloneAssetForSerialization(Asset source)
        {
            return JsonConvert.DeserializeObject<Asset>(
                JsonConvert.SerializeObject(source)) ?? source;
        }

        private static Asset CloneAssetWithRuntimeMembership(Asset committedUserAsset, Asset runtimeAsset)
        {
            // Keep all user-controlled fields (including State and AddonStates) from the
            // committed baseline while merging only the runtime-observed Addons membership.
            var mergedAsset = CloneAssetForSerialization(committedUserAsset);
            mergedAsset.Addons = runtimeAsset.Addons?.ToList() ?? new List<string>();
            return mergedAsset;
        }

        private sealed class RuntimeObservationRollback
        {
            public bool HadGmodDisabledAsset { get; set; }
            public int GmodDisabledIndex { get; set; }
            public Asset? GmodDisabledSnapshot { get; set; }
            public bool InitialRuntimeImportCompleted { get; set; }
            public DateTime? InitialRuntimeImportCompletedAtUtc { get; set; }
            public bool GmodObservationBaselineInitialized { get; set; }
            public Dictionary<string, bool> LastObservedGmodAddonStates { get; set; } = new(StringComparer.Ordinal);
            public DateTime? LastObservedGmodRuntimeAtUtc { get; set; }
            public string? LastObservedGmodStateStorePath { get; set; }
            public bool GmodAttributionMigrationPending { get; set; }
            public Dictionary<string, bool> LastGamAppliedAddonStates { get; set; } = new(StringComparer.Ordinal);
            public PendingGamRuntimeWrite? PendingGamRuntimeWrite { get; set; }
        }

        private static RuntimeObservationRollback CaptureRuntimeObservationRollbackLocked(Configuration target)
        {
            var gmodIndex = target.Assets.FindIndex(asset =>
                string.Equals(asset.Id, SystemAssetDefinitions.GmodDisabledId, StringComparison.Ordinal));
            Asset? gmodSnapshot = null;
            if (gmodIndex >= 0)
            {
                gmodSnapshot = JsonConvert.DeserializeObject<Asset>(
                    JsonConvert.SerializeObject(target.Assets[gmodIndex]));
            }

            PendingGamRuntimeWrite? pendingCopy = target.PendingGamRuntimeWrite == null
                ? null
                : JsonConvert.DeserializeObject<PendingGamRuntimeWrite>(
                    JsonConvert.SerializeObject(target.PendingGamRuntimeWrite));

            return new RuntimeObservationRollback
            {
                HadGmodDisabledAsset = gmodIndex >= 0,
                GmodDisabledIndex = gmodIndex,
                GmodDisabledSnapshot = gmodSnapshot,
                InitialRuntimeImportCompleted = target.InitialRuntimeImportCompleted,
                InitialRuntimeImportCompletedAtUtc = target.InitialRuntimeImportCompletedAtUtc,
                GmodObservationBaselineInitialized = target.GmodObservationBaselineInitialized,
                LastObservedGmodAddonStates = new Dictionary<string, bool>(
                    target.LastObservedGmodAddonStates ?? new Dictionary<string, bool>(),
                    StringComparer.Ordinal),
                LastObservedGmodRuntimeAtUtc = target.LastObservedGmodRuntimeAtUtc,
                LastObservedGmodStateStorePath = target.LastObservedGmodStateStorePath,
                GmodAttributionMigrationPending = target.GmodAttributionMigrationPending,
                LastGamAppliedAddonStates = new Dictionary<string, bool>(
                    target.LastGamAppliedAddonStates ?? new Dictionary<string, bool>(),
                    StringComparer.Ordinal),
                PendingGamRuntimeWrite = pendingCopy
            };
        }

        private static void RestoreRuntimeObservationRollbackLocked(
            Configuration target,
            RuntimeObservationRollback rollback)
        {
            var liveGmod = target.Assets.FirstOrDefault(asset =>
                string.Equals(asset.Id, SystemAssetDefinitions.GmodDisabledId, StringComparison.Ordinal));
            if (rollback.HadGmodDisabledAsset && rollback.GmodDisabledSnapshot != null)
            {
                if (liveGmod != null)
                {
                    PopulateRollbackEntity(rollback.GmodDisabledSnapshot, liveGmod);
                }
                else
                {
                    target.Assets.Insert(
                        Math.Min(Math.Max(0, rollback.GmodDisabledIndex), target.Assets.Count),
                        rollback.GmodDisabledSnapshot);
                }
            }
            else if (!rollback.HadGmodDisabledAsset && liveGmod != null)
            {
                target.Assets.Remove(liveGmod);
            }

            target.InitialRuntimeImportCompleted = rollback.InitialRuntimeImportCompleted;
            target.InitialRuntimeImportCompletedAtUtc = rollback.InitialRuntimeImportCompletedAtUtc;
            target.GmodObservationBaselineInitialized = rollback.GmodObservationBaselineInitialized;
            target.LastObservedGmodAddonStates = new Dictionary<string, bool>(
                rollback.LastObservedGmodAddonStates,
                StringComparer.Ordinal);
            target.LastObservedGmodRuntimeAtUtc = rollback.LastObservedGmodRuntimeAtUtc;
            target.LastObservedGmodStateStorePath = rollback.LastObservedGmodStateStorePath;
            target.GmodAttributionMigrationPending = rollback.GmodAttributionMigrationPending;
            target.LastGamAppliedAddonStates = new Dictionary<string, bool>(
                rollback.LastGamAppliedAddonStates,
                StringComparer.Ordinal);
            target.PendingGamRuntimeWrite = rollback.PendingGamRuntimeWrite;
        }

        private void SafeLogInfo(string message, string context)
        {
            try
            {
                errorHandler.HandleInfo(message, context);
            }
            catch
            {
                // Post-commit and diagnostic info sinks must never abort or invert a durable save outcome.
            }
        }

        private void SafeHandlePostCommitError(
            Exception ex,
            string message,
            ErrorSeverity severity)
        {
            try
            {
                errorHandler.HandleError(ex, message, severity);
            }
            catch
            {
                // Post-commit diagnostic sinks must never turn a committed save into a failure.
            }
        }

        private static WorkshopAddon CloneWorkshopAddon(WorkshopAddon source)
        {
            var json = JsonConvert.SerializeObject(source);
            return JsonConvert.DeserializeObject<WorkshopAddon>(json) ?? new WorkshopAddon();
        }

        private async Task<ScanBaselineSnapshot> CaptureScanBaselineSnapshotAsync()
        {
            await assetStatesGate.WaitAsync();
            try
            {
                lock (_saveLock)
                {
                    var working = new Dictionary<string, WorkshopAddon>(
                        configuration.AddonMetadata.Count,
                        StringComparer.Ordinal);
                    var baselineClones = new Dictionary<string, WorkshopAddon>(
                        configuration.AddonMetadata.Count,
                        StringComparer.Ordinal);
                    var baselineRefs = new Dictionary<string, WorkshopAddon>(
                        configuration.AddonMetadata.Count,
                        StringComparer.Ordinal);
                    foreach (var pair in configuration.AddonMetadata)
                    {
                        if (pair.Value != null)
                        {
                            working[pair.Key] = CloneWorkshopAddon(pair.Value);
                            baselineClones[pair.Key] = CloneWorkshopAddon(pair.Value);
                            baselineRefs[pair.Key] = pair.Value;
                        }
                    }

                    var baselineAssetReferences = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
                    foreach (var asset in configuration.Assets)
                    {
                        foreach (var addonId in asset.Addons)
                        {
                            if (addonId == "*") continue;
                            if (!baselineAssetReferences.TryGetValue(addonId, out var set))
                            {
                                set = new HashSet<string>(StringComparer.Ordinal);
                                baselineAssetReferences[addonId] = set;
                            }
                            set.Add(asset.Id);
                        }
                        foreach (var addonId in asset.AddonStates.Keys)
                        {
                            if (!baselineAssetReferences.TryGetValue(addonId, out var set))
                            {
                                set = new HashSet<string>(StringComparer.Ordinal);
                                baselineAssetReferences[addonId] = set;
                            }
                            set.Add(asset.Id);
                        }
                    }

                    return new ScanBaselineSnapshot(
                        working,
                        baselineClones,
                        baselineRefs,
                        baselineAssetReferences,
                        DateTime.UtcNow);
                }
            }
            finally
            {
                assetStatesGate.Release();
            }
        }

        private async Task<Dictionary<string, WorkshopAddon>> CloneAddonMetadataSnapshotAsync()
        {
            await assetStatesGate.WaitAsync();
            try
            {
                lock (_saveLock)
                {
                    var snapshot = new Dictionary<string, WorkshopAddon>(
                        configuration.AddonMetadata.Count,
                        StringComparer.Ordinal);
                    foreach (var pair in configuration.AddonMetadata)
                    {
                        if (pair.Value != null)
                        {
                            snapshot[pair.Key] = CloneWorkshopAddon(pair.Value);
                        }
                    }
                    return snapshot;
                }
            }
            finally
            {
                assetStatesGate.Release();
            }
        }

        private static PathState ClonePathStateForSerializationLocked(
            PathState? userGraphPathState,
            PathState? runtimePathState)
        {
            var source = runtimePathState ?? new PathState();
            var cloned = JsonConvert.DeserializeObject<PathState>(
                JsonConvert.SerializeObject(source)) ?? new PathState();

            if (!ReferenceEquals(userGraphPathState, runtimePathState))
            {
                var userPending = userGraphPathState?.PendingNewSubscriptionPaths;
                cloned.PendingNewSubscriptionPaths = userPending != null && userPending.Count > 0
                    ? new Dictionary<string, string>(userPending, StringComparer.Ordinal)
                    : null;
            }

            return cloned;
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
            await SaveConfigurationInternalAsync().ConfigureAwait(false);
        }
        
        /// <summary>
        // Initialize WorkshopIconResolver
        internal Func<Task>? BeforeConfigurationSaveForTestingAsync { get; set; }

        private async Task SaveConfigurationInternalAsync(
            long owningTransactionId = 0,
            bool requireLiveRuntimePersist = false)
        {
            await _configurationSaveGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (BeforeConfigurationSaveForTestingAsync != null)
                {
                    await BeforeConfigurationSaveForTestingAsync().ConfigureAwait(false);
                }

                await SaveConfigurationCoreAsync(owningTransactionId, requireLiveRuntimePersist)
                    .ConfigureAwait(false);
            }
            finally
            {
                _configurationSaveGate.Release();
            }
        }

        private async Task SaveConfigurationCoreAsync(
            long owningTransactionId = 0,
            bool requireLiveRuntimePersist = false)
        {
            const int maxRetries = 3;
            string? json = null;
            var savedAssetCount = 0;
            var serializedOwningTransaction = false;

            for (int attempt = 0; attempt < maxRetries; attempt++)
            {
                try
                {
                    lock (_saveLock)
                    {
                        var now = DateTime.UtcNow;
                        configuration.LastUpdated = now;

                        // Non-owning saves (e.g., L2 runtime journal saves or debounce flushes)
                        // must never persist an uncommitted provisional Level-1 user-graph mutation
                        // or Reset's full-configuration provisional runtime fields before atomic replace.
                        var isOwningTransaction =
                            owningTransactionId != 0 &&
                            owningTransactionId == _provisionalTransactionId &&
                            !_configurationRollbackFaulted;
                        serializedOwningTransaction = isOwningTransaction;
                        var useProvisionalOverlay = !isOwningTransaction && _provisionalRollbackBase != null;
                        var runtimeUsesRollbackOverlay = useProvisionalOverlay &&
                            (_provisionalCoversRuntimeFields || _configurationRollbackFaulted);
                        if (requireLiveRuntimePersist &&
                            (_configurationRollbackFaulted || runtimeUsesRollbackOverlay))
                        {
                            throw new InvalidOperationException(
                                "Cannot persist live runtime journal while configuration rollback fault or full-configuration provisional overlay is active.");
                        }
                        var userGraphSource = useProvisionalOverlay
                            ? _provisionalRollbackBase!
                            : configuration;
                        var runtimeSource = runtimeUsesRollbackOverlay
                            ? _provisionalRollbackBase!
                            : configuration;

                        var addonMetadataSnapshot = userGraphSource.AddonMetadata.Keys.ToArray()
                            .Where(k => userGraphSource.AddonMetadata.ContainsKey(k))
                            .ToDictionary(k => k, k =>
                            {
                                userGraphSource.AddonMetadata.TryGetValue(k, out var v);
                                return v;
                            })
                            .Where(kvp => kvp.Value != null)
                            .ToDictionary(kvp => kvp.Key, kvp => kvp.Value);

                        var junctionHistorySnapshot = userGraphSource.JunctionHistory.Keys.ToArray()
                            .Where(k => userGraphSource.JunctionHistory.ContainsKey(k))
                            .ToDictionary(k => k, k =>
                            {
                                userGraphSource.JunctionHistory.TryGetValue(k, out var v);
                                return v?.ToList() ?? new List<string>();
                            });

                        var assetsSnapshot = BuildMergedAssetsLocked(userGraphSource, runtimeSource);
                        savedAssetCount = assetsSnapshot.Count;

                        var configCopy = new Configuration
                        {
                            SchemaVersion = userGraphSource.SchemaVersion,
                            Version = userGraphSource.Version,
                            LastUpdated = now,
                            Assets = assetsSnapshot,
                            AssetGroups = userGraphSource.AssetGroups.ToList(),
                            SwitchSets = userGraphSource.SwitchSets.ToList(),
                            MaxNestedGroupDepth = userGraphSource.MaxNestedGroupDepth,
                            AddonMetadata = addonMetadataSnapshot,
                            JunctionHistory = junctionHistorySnapshot,
                            PathState = ClonePathStateForSerializationLocked(
                                userGraphSource.PathState,
                                runtimeSource.PathState),
                            InitialRuntimeImportCompleted = runtimeSource.InitialRuntimeImportCompleted,
                            InitialRuntimeImportCompletedAtUtc = runtimeSource.InitialRuntimeImportCompletedAtUtc,
                            SubscriptionBaselineInitialized = userGraphSource.SubscriptionBaselineInitialized,
                            KnownSubscribedAddonIds = userGraphSource.KnownSubscribedAddonIds?.ToList() ?? new List<string>(),
                            SubscriptionFirstSeenAtUtc =
                                userGraphSource.SubscriptionFirstSeenAtUtc != null
                                    ? new Dictionary<string, DateTime>(
                                        userGraphSource.SubscriptionFirstSeenAtUtc,
                                        StringComparer.Ordinal)
                                    : new Dictionary<string, DateTime>(StringComparer.Ordinal),
                            RetainMissingAssetReferences = userGraphSource.RetainMissingAssetReferences,
                            GamAppliedRuntimeBaselineInitialized =
                                runtimeSource.GamAppliedRuntimeBaselineInitialized,
                            LastGamAppliedAddonStates =
                                new Dictionary<string, bool>(
                                    runtimeSource.LastGamAppliedAddonStates ??
                                    new Dictionary<string, bool>(),
                                    StringComparer.Ordinal),
                            LastGamAppliedRuntimeAtUtc =
                                runtimeSource.LastGamAppliedRuntimeAtUtc,
                            LastGamAppliedStateStorePath =
                                runtimeSource.LastGamAppliedStateStorePath,
                            GmodObservationBaselineInitialized =
                                runtimeSource.GmodObservationBaselineInitialized,
                            LastObservedGmodAddonStates =
                                new Dictionary<string, bool>(
                                    runtimeSource.LastObservedGmodAddonStates ??
                                    new Dictionary<string, bool>(),
                                    StringComparer.Ordinal),
                            LastObservedGmodRuntimeAtUtc =
                                runtimeSource.LastObservedGmodRuntimeAtUtc,
                            LastObservedGmodStateStorePath =
                                runtimeSource.LastObservedGmodStateStorePath,
                            PendingGamRuntimeWrite =
                                runtimeSource.PendingGamRuntimeWrite == null
                                    ? null
                                    : new PendingGamRuntimeWrite
                                    {
                                        OperationId = runtimeSource.PendingGamRuntimeWrite.OperationId,
                                        TargetStates = new Dictionary<string, bool>(
                                            runtimeSource.PendingGamRuntimeWrite.TargetStates ??
                                            new Dictionary<string, bool>(),
                                            StringComparer.Ordinal),
                                        PreviousStates = new Dictionary<string, bool>(
                                            runtimeSource.PendingGamRuntimeWrite.PreviousStates ??
                                            new Dictionary<string, bool>(),
                                            StringComparer.Ordinal),
                                        CreatedAtUtc = runtimeSource.PendingGamRuntimeWrite.CreatedAtUtc,
                                        StateStorePath = runtimeSource.PendingGamRuntimeWrite.StateStorePath,
                                        IsOneTimeApply = runtimeSource.PendingGamRuntimeWrite.IsOneTimeApply,
                                        ConflictDetected =
                                            runtimeSource.PendingGamRuntimeWrite.ConflictDetected
                                    },
                            PendingRuntimeApplyRequired =
                                runtimeSource.PendingRuntimeApplyRequired,
                            PendingRuntimeApplyStateStorePath =
                                runtimeSource.PendingRuntimeApplyStateStorePath,
                            GmodAttributionMigrationPending =
                                runtimeSource.GmodAttributionMigrationPending
                        };

                        json = JsonConvert.SerializeObject(configCopy, Formatting.Indented);
                    }
                    break; // Success, exit retry loop
                }
                catch (InvalidOperationException ex) when (ex.Message.Contains("Collection was modified"))
                {
                    if (attempt < maxRetries - 1)
                    {
                        SafeLogWarning($"Configuration snapshot failed (attempt {attempt + 1}/{maxRetries}), retrying...", "SaveConfiguration");
                        await Task.Delay(50 * (attempt + 1)).ConfigureAwait(false); // Progressive delay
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
            var committed = false;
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
                })).ConfigureAwait(false);

                committed = true;
                lock (_saveLock)
                {
                    if (serializedOwningTransaction &&
                        owningTransactionId != 0 &&
                        owningTransactionId == _provisionalTransactionId &&
                        !_configurationRollbackFaulted)
                    {
                        _provisionalRollbackBase = null;
                        _provisionalTransactionId = 0;
                        _provisionalCoversRuntimeFields = false;
                        Interlocked.Increment(ref _configMutationVersion);
                    }
                }

                SafeLogInfo(
                    $"Configuration saved successfully (atomic). Assets count: {savedAssetCount}",
                    "SaveConfiguration");
            }
            catch (Exception ex) when (!committed)
            {
                try
                {
                    errorHandler.HandleError(ex, "Failed to save configuration", ErrorSeverity.Error);
                }
                catch
                {
                    // Preserve the primary persistence failure if the error sink also throws.
                }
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
                    // Failed to clean up temp file - not critical and must never throw post-commit.
                    SafeLogInfo("Failed to clean up temp file", "SaveConfiguration");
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
