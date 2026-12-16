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
    public enum DisableMode
    {
        Soft,
        Hard
    }

    public partial class AddonManager : IDisposable
    {
        private readonly string workshopPath;
        private readonly string managerPath;
        private readonly string configPath;
        private readonly string configurationPathMutexName;
        private readonly string pendingPath;
        private readonly string addonsPath;
        private readonly string? gmodCachePath;
        private readonly IReadOnlyList<string>? customWorkshopCacheFilePaths;
        private readonly int _maxParallelWorkshopScans;
        private string? gmodCacheManagerPath;
        private string? gmodCacheAddonsPath;
        private string? gmodRootPath;
        private string? localAddonsPath;
        private string? localGmaAddonsPath;
        private string? localRootGmaPath;
        private string? localManagedRootPath;
        private GmodAddonStateStore? gmodAddonStateStore;
        private readonly IAddonModeStrategy modeStrategy;
        
        private readonly JunctionService junctionService;
        private readonly SteamPathDetector steamPathDetector;
        private readonly WorkshopIconResolver workshopIconResolver;
        private readonly PathSnapshot? pathSnapshot;
        private readonly string? customGmodInstallPath;
        private readonly string? customWorkshopPath;
        private readonly SteamWorkshopService steamWorkshopService;
        private readonly UndoManager undoManager;
        private readonly AssetStateResolver assetStateResolver;
        private readonly AssetVersionService assetVersionService;
        private readonly AssetGroupService assetGroupService;
        private readonly SmartAssetReconciliationService smartAssetReconciliationService;
        private readonly GamAssetFileService gamAssetFileService;
        private readonly ConfigurationMigrationService configurationMigrationService;
        private readonly GmodDisabledAddonReconciliationService gmodDisabledAddonReconciliationService;
        private readonly SubscriptionObservationService subscriptionObservationService;
        private readonly IErrorHandler errorHandler;
        private readonly ExperimentEventLogger eventLogger;
        private readonly AsyncLocal<LinkOperationMetrics?> linkMetricsContext = new AsyncLocal<LinkOperationMetrics?>();
        
        private readonly System.Threading.Timer _saveDebounceTimer;
        private readonly object _saveLock = new object();
        private Configuration? _provisionalRollbackBase;
        private long _provisionalTransactionId;
        private bool _provisionalCoversRuntimeFields;
        private bool _configurationRollbackFaulted;
        private long _nextTransactionId;
        private long _configMutationVersion;
        private readonly SemaphoreSlim _workshopScanGate = new SemaphoreSlim(1, 1);
        private readonly object _pendingDownloadLock = new object();
        private long _pendingDownloadGeneration;
        private long _completedFullApplySequence;
        private readonly HashSet<Guid> _retiredApplyMarkerGenerations = new HashSet<Guid>();
        private readonly Queue<Guid> _retiredApplyMarkerOrder = new Queue<Guid>();
        private readonly HashSet<string> _inFlightRecoveryOperationIds = new HashSet<string>(StringComparer.Ordinal);
        private bool _saveRequested = false;
        private int _saveDebounceMilliseconds = 1000; // デフォルト1秒
        private static readonly TimeSpan DisposeSaveFlushTimeout = TimeSpan.FromSeconds(5);
        private int _softModeNoFileOpsNoticeLogged = 0;
        private int _localManagementDisabledNoticeLogged = 0;
        private int _sessionLogged = 0;
        private bool _initializationCompleted;
        private readonly object _scanCacheLock = new object();
        private List<WorkshopAddon>? _scanCache;
        private DateTime _scanCacheTimestampUtc = DateTime.MinValue;
        private TimeSpan _scanCacheTtl = TimeSpan.Zero;
        private readonly AsyncLocal<int> bulkStateUpdateDepth = new AsyncLocal<int>();
        private readonly int _maxParallelAddonStateUpdates;
        // Lock ordering invariant (outer -> inner; never acquire in reverse order):
        //   0. _workshopScanGate (serializes detached workshop/new-addon scan phases; released before external callbacks or runtime apply)
        //   1. assetStatesGate (all asset/group/batch/switch-set/import/scan/reset/undo/trial config mutations)
        //   2. _runtimeReconcileGate (runtime observation, journaled apply, trial transitions)
        //   3. _configurationSaveGate (config.json serialization & atomic replace)
        //   4. configurationPathMutex (cross-process config/trial file lock)
        // Leaf locks (_saveLock, _scanCacheLock, _pendingDownloadLock) must never hold I/O, awaits, or external callbacks.
        private readonly SemaphoreSlim _configurationSaveGate = new SemaphoreSlim(1, 1);
        private readonly SemaphoreSlim _runtimeReconcileGate = new SemaphoreSlim(1, 1);
        private static readonly TimeSpan ConfigurationPathMutexTimeout =
            TimeSpan.FromSeconds(10);
        private const int MaximumLocalAddonJsonBytes = 1024 * 1024;

        public DisableMode DisableMode { get; private set; }
        public bool StrictLinkMode
        {
            get => strictLinkMode;
            set
            {
                strictLinkMode = value;
                eventLogger.StrictLinkMode = value;
            }
        }
        public bool EnableLocalAddonManagement
        {
            get => enableLocalAddonManagement;
            set
            {
                if (enableLocalAddonManagement == value)
                {
                    return;
                }

                enableLocalAddonManagement = value;
                if (value)
                {
                    enableLocalAddonDiscovery = true;
                }
                InvalidateWorkshopScanCache();
            }
        }
        /// <summary>
        /// Indicates whether local addons are discovered for read-only display.
        /// This does not authorize any payload move, link, copy, delete, or toggle.
        /// </summary>
        public bool EnableLocalAddonDiscovery =>
            enableLocalAddonDiscovery || enableLocalAddonManagement;
        public bool IsExperimentContextActive => eventLogger.IsExperimentContextActive;
        public Func<bool?>? GmodRunningProvider { get; set; }
        public Func<int?>? PendingChangeCountProvider { get; set; }
        public Func<bool?>? PendingApplyInProgressProvider { get; set; }
        public Action? QueueRuntimeApplyProvider
        {
            get => queueRuntimeApplyProvider;
            set
            {
                queueRuntimeApplyProvider = value;
                var currentConfiguration = configuration;
                PendingGamRuntimeWrite? recoveredIntent;
                string? activeRecoveredOpId;
                bool queueRecoveredWrite;
                bool queueDeferredRuntimeApply;
                lock (_saveLock)
                {
                    recoveredIntent = currentConfiguration?.PendingGamRuntimeWrite;
                    activeRecoveredOpId = recoveredRuntimeApplyOperationId;
                    queueRecoveredWrite = activeRecoveredOpId != null &&
                        recoveredIntent is { ConflictDetected: false } &&
                        recoveredIntent.OperationId == activeRecoveredOpId;
                    queueDeferredRuntimeApply =
                        runtimeApplyRequiredWhileQueueUnavailable ||
                        (currentConfiguration != null &&
                         currentConfiguration.PendingRuntimeApplyRequired);
                }
                if (value != null &&
                    (queueRecoveredWrite || queueDeferredRuntimeApply) &&
                    AllowsAutomaticRuntimeApplyProvider?.Invoke() != false)
                {
                    var deferredPath = currentConfiguration?.PendingRuntimeApplyStateStorePath;
                    PendingGamRuntimeWrite? clearedPendingIntent = null;
                    var clearedDeferredRuntimeApply = false;
                    try
                    {
                        // The provider may only become available on a later launch,
                        // after the user has selected another GMod installation.
                        if (queueDeferredRuntimeApply && QueueRuntimeApplyTrackedProvider != null)
                            QueueRuntimeApplyTrackedProvider(deferredPath);
                        else
                            value.Invoke();
                        lock (_saveLock)
                        {
                            if (queueRecoveredWrite && currentConfiguration != null)
                            {
                                var pendingIntent = currentConfiguration.PendingGamRuntimeWrite;
                                if (pendingIntent != null && !pendingIntent.ConflictDetected &&
                                    pendingIntent.OperationId == activeRecoveredOpId)
                                {
                                    clearedPendingIntent = pendingIntent;
                                    currentConfiguration.PendingGamRuntimeWrite = null;
                                }
                            }
                            if (queueDeferredRuntimeApply &&
                                currentConfiguration != null &&
                                currentConfiguration.PendingRuntimeApplyRequired)
                            {
                                clearedDeferredRuntimeApply = true;
                                currentConfiguration.PendingRuntimeApplyRequired = false;
                                currentConfiguration.PendingRuntimeApplyStateStorePath = null;
                            }
                        }
                        if (clearedPendingIntent != null || clearedDeferredRuntimeApply)
                        {
                            try
                            {
                                SaveConfigurationImmediatelySynchronously();
                            }
                            catch
                            {
                                lock (_saveLock)
                                {
                                    if (clearedPendingIntent != null &&
                                        currentConfiguration != null &&
                                        currentConfiguration.PendingGamRuntimeWrite == null)
                                    {
                                        currentConfiguration.PendingGamRuntimeWrite =
                                            clearedPendingIntent;
                                    }
                                    if (clearedDeferredRuntimeApply &&
                                        currentConfiguration != null)
                                    {
                                        currentConfiguration.PendingRuntimeApplyRequired = true;
                                        currentConfiguration.PendingRuntimeApplyStateStorePath = deferredPath;
                                    }
                                }
                                throw;
                            }
                        }
                        lock (_saveLock)
                        {
                            if (activeRecoveredOpId != null &&
                                string.Equals(recoveredRuntimeApplyOperationId, activeRecoveredOpId, StringComparison.Ordinal))
                            {
                                recoveredRuntimeApplyOperationId = null;
                            }
                            runtimeApplyRequiredWhileQueueUnavailable = false;
                        }
                    }
                    catch (Exception ex)
                    {
                        runtimeApplyRequiredWhileQueueUnavailable =
                            queueDeferredRuntimeApply;
                        SafeLogWarning(
                            $"Failed to queue deferred runtime apply: {ex.Message}",
                            "QueueRuntimeApplyProvider");
                    }
                }
            }
        }
        internal string? RuntimeStateStorePath => gmodAddonStateStore?.NoMountFilePath;
        internal Func<string?, Guid>? QueueRuntimeApplyTrackedProvider { get; set; }
        internal Func<bool>? AllowsAutomaticRuntimeApplyProvider { get; set; }
        internal Func<Guid?>? CaptureRuntimeApplyGenerationProvider { get; set; }
        internal Func<Guid, bool>? ClearRuntimeApplyIfGenerationProvider { get; set; }
        internal Action<IReadOnlyDictionary<string, bool>>? RuntimeWriteObserver { get; set; }
        public int PendingDownloadCount
        {
            get
            {
                lock (_pendingDownloadLock)
                {
                    return _pendingDownloadCount;
                }
            }
            private set
            {
                lock (_pendingDownloadLock)
                {
                    _pendingDownloadCount = value;
                    _pendingDownloadGeneration++;
                }
            }
        }
        private int _pendingDownloadCount;

        private long PublishPendingDownloadCount(int value)
        {
            lock (_pendingDownloadLock)
            {
                _pendingDownloadCount = value;
                return ++_pendingDownloadGeneration;
            }
        }

        private void RecordCompletedFullApplyLocked(Guid? capturedMarker, Guid? recoveredMarker)
        {
            Interlocked.Increment(ref _completedFullApplySequence);
            var marker = recoveredMarker ?? capturedMarker;
            if (!marker.HasValue)
            {
                return;
            }

            lock (_saveLock)
            {
                if (_retiredApplyMarkerGenerations.Add(marker.Value))
                {
                    _retiredApplyMarkerOrder.Enqueue(marker.Value);
                    while (_retiredApplyMarkerOrder.Count > 64)
                    {
                        var oldest = _retiredApplyMarkerOrder.Dequeue();
                        _retiredApplyMarkerGenerations.Remove(oldest);
                    }
                }
            }
        }

        private void UnretireApplyMarkerGeneration(Guid marker)
        {
            lock (_saveLock)
            {
                _retiredApplyMarkerGenerations.Remove(marker);
            }
        }

        private bool IsApplyMarkerGenerationRetired(Guid generation)
        {
            lock (_saveLock)
            {
                return _retiredApplyMarkerGenerations.Contains(generation);
            }
        }
        public TimeSpan StateMatchTimeout { get; set; } = TimeSpan.FromSeconds(5);
        public int StateMatchPollIntervalMs { get; set; } = 200;
        public TimeSpan ScanCacheTtl
        {
            get => _scanCacheTtl;
            set => _scanCacheTtl = value < TimeSpan.Zero ? TimeSpan.Zero : value;
        }
        
        private Configuration configuration = null!;
        private OperationLogManager operationLogManager = null!;

        private bool strictLinkMode;
        private bool enableLocalAddonManagement;
        private bool enableLocalAddonDiscovery;
        private Action? queueRuntimeApplyProvider;
        private string? recoveredRuntimeApplyOperationId;
        private bool runtimeApplyRequiredWhileQueueUnavailable;
        private long deferredApplyGeneration;
        private bool IsBulkStateUpdate => bulkStateUpdateDepth.Value > 0;

        private const int ERROR_NOT_SAME_DEVICE = 17;
        private const string SubscribeSystemAssetId = SystemAssetDefinitions.SubscribeId;
        private const string JunctionSystemAssetId = SystemAssetDefinitions.JunctionId;
        internal const string RuntimeAttributionConflictFailureCode =
            "runtime_attribution_conflict";
        private const string AssetImageDirectoryName = "asset-images";
        private const int AssetImageOutputSize = 512;
        private const float AssetImageCornerRadiusRatio = 0.15625f;

        public AddonManager() : this(new AddonManagerOptions())
        {
        }

        public AddonManager(string? customWorkshopPath) : this(new AddonManagerOptions
        {
            CustomWorkshopPath = customWorkshopPath
        })
        {
        }

        public AddonManager(string? customWorkshopPath, IErrorHandler? customErrorHandler) : this(new AddonManagerOptions
        {
            CustomWorkshopPath = customWorkshopPath,
            ErrorHandler = customErrorHandler
        })
        {
        }

        public AddonManager(string? customWorkshopPath, IErrorHandler? customErrorHandler, DisableMode disableMode) : this(new AddonManagerOptions
        {
            CustomWorkshopPath = customWorkshopPath,
            ErrorHandler = customErrorHandler,
            DisableMode = disableMode
        })
        {
        }

        public AddonManager(AddonManagerOptions? options)
        {
            options ??= new AddonManagerOptions();
            _scanCacheTtl = options.ScanCacheTtl;
            _maxParallelAddonStateUpdates = options.MaxParallelAddonStateUpdates.HasValue
                ? Math.Max(1, options.MaxParallelAddonStateUpdates.Value)
                : Math.Clamp(Environment.ProcessorCount, 2, 6);
            _maxParallelWorkshopScans = options.MaxParallelWorkshopScans.HasValue
                ? Math.Max(1, options.MaxParallelWorkshopScans.Value)
                : Math.Clamp(Environment.ProcessorCount, 2, 4);
            customGmodInstallPath = string.IsNullOrWhiteSpace(options.CustomGmodInstallPath)
                ? null
                : options.CustomGmodInstallPath;
            customWorkshopPath = string.IsNullOrWhiteSpace(options.CustomWorkshopPath)
                ? null
                : options.CustomWorkshopPath;
            steamPathDetector = new SteamPathDetector();
            junctionService = new JunctionService();
            
            // Initialize WorkshopIconResolver
            var appDataPath = !string.IsNullOrWhiteSpace(options.CustomAppDataPath)
                ? options.CustomAppDataPath
                : Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "GmodAddonManager"
                );
            workshopIconResolver = new WorkshopIconResolver(steamPathDetector, null, appDataPath);
            
            steamWorkshopService = new SteamWorkshopService(workshopIconResolver);
            // Update the iconResolver with the workshop service reference
            workshopIconResolver.SetWorkshopService(steamWorkshopService);
            
            undoManager = new UndoManager();
            assetStateResolver = new AssetStateResolver();
            assetVersionService = new AssetVersionService();
            assetGroupService = new AssetGroupService();
            smartAssetReconciliationService = new SmartAssetReconciliationService();
            gamAssetFileService = new GamAssetFileService();
            configurationMigrationService = new ConfigurationMigrationService();
            gmodDisabledAddonReconciliationService =
                new GmodDisabledAddonReconciliationService();
            subscriptionObservationService = new SubscriptionObservationService();
            errorHandler = options.ErrorHandler ?? new DefaultErrorHandler(
                Path.Combine(appDataPath, "logs"));
            eventLogger = ExperimentEventLogger.CreateDefault(appDataPath);
            StrictLinkMode = GetStrictLinkModeFromEnvironment();
            enableLocalAddonDiscovery = options.EnableLocalAddonDiscoveryExperimental;
            EnableLocalAddonManagement = options.EnableLocalAddonsExperimental;
            customWorkshopCacheFilePaths = options.CustomWorkshopCacheFilePaths;
            DisableMode = options.DisableMode;
            modeStrategy = DisableMode == DisableMode.Hard
                ? new HardAddonModeStrategy()
                : new SoftAddonModeStrategy();

            var configuredGmodRoot = customGmodInstallPath;
            if (!string.IsNullOrWhiteSpace(customGmodInstallPath) ||
                !string.IsNullOrWhiteSpace(customWorkshopPath))
            {
                if (PathOverrideResolver.TryCreateSnapshot(
                        customGmodInstallPath,
                        customWorkshopPath,
                        out var overrideSnapshot,
                        out var overrideError))
                {
                    pathSnapshot = overrideSnapshot;
                    configuredGmodRoot = overrideSnapshot.GmodInstall?.InstallPath;
                    LogPathSnapshot(pathSnapshot, "Constructor.CustomPathOverride");
                }
                else
                {
                    errorHandler.HandleWarning($"Failed to use custom path override: {overrideError}", "Constructor");
                }
            }

            if (pathSnapshot == null)
            {
                try
                {
                    pathSnapshot = steamPathDetector.DetectPathSnapshot();
                    LogPathSnapshot(pathSnapshot, "Constructor");
                }
                catch (Exception ex)
                {
                    errorHandler.HandleWarning($"Failed to resolve Steam/GMod path snapshot: {ex.Message}", "Constructor");
                }
            }

            // A valid Workshop override remains useful even when the paired GMod
            // override cannot form a complete snapshot. Never adopt a raw,
            // unreadable Workshop path merely because it was configured.
            var hasCustomWorkshopPath =
                !string.IsNullOrWhiteSpace(customWorkshopPath) &&
                PathOverrideResolver.IsDirectoryUsable(customWorkshopPath);
            var detectedWorkshopPath = pathSnapshot?.ActiveWorkshopRoot?.RootPath;
            workshopPath = hasCustomWorkshopPath
                ? customWorkshopPath!
                : !string.IsNullOrWhiteSpace(detectedWorkshopPath) &&
                  PathOverrideResolver.IsDirectoryUsable(detectedWorkshopPath)
                    ? detectedWorkshopPath
                    : Path.Combine(appDataPath, "unavailable-workshop");

            if (DisableMode == DisableMode.Soft)
            {
                managerPath = appDataPath;
                configPath = Path.Combine(managerPath, "config.json");
                pendingPath = Path.Combine(managerPath, "pending.json");
                addonsPath = Path.Combine(managerPath, "addons");
            }
            else
            {
                managerPath = Path.Combine(workshopPath, ".addon-manager");
                configPath = Path.Combine(managerPath, "config.json");
                pendingPath = Path.Combine(managerPath, "pending.json");
                addonsPath = Path.Combine(managerPath, "addons");
            }

            configurationPathMutexName = BuildConfigurationPathMutexName(configPath);

            localManagedRootPath = Path.Combine(managerPath, "local-addons");
            
            // Detect Gmod cache path
            try
            {
                gmodCachePath = options.DisableCacheScan
                    ? null
                    : !string.IsNullOrWhiteSpace(options.CustomGmodCachePath)
                        ? options.CustomGmodCachePath
                        : !hasCustomWorkshopPath
                            ? pathSnapshot?.GmodCacheWorkshopPath ?? steamPathDetector.DetectGmodCachePath()
                            : steamPathDetector.DetectGmodCachePath();
                // エラーが発生してもnullとして続行
            }
            catch (Exception)
            {
                // Error detecting cache path
                // エラーが発生してもnullとして続行
                gmodCachePath = null;
            }
            
            // Set up cache manager paths
            if (DisableMode == DisableMode.Hard && !string.IsNullOrEmpty(gmodCachePath))
            {
                gmodCacheManagerPath = Path.Combine(gmodCachePath, ".addon-manager");
                gmodCacheAddonsPath = Path.Combine(gmodCacheManagerPath, "addons");
                errorHandler.HandleInfo($"Set gmodCacheManagerPath: {gmodCacheManagerPath}", "Constructor");
                errorHandler.HandleInfo($"Set gmodCacheAddonsPath: {gmodCacheAddonsPath}", "Constructor");
            }
            else
            {
                gmodCacheManagerPath = null;
                gmodCacheAddonsPath = null;
                if (string.IsNullOrEmpty(gmodCachePath))
                {
                    errorHandler.HandleWarning("gmodCachePath is null or empty, cache addon management will be disabled", "Constructor");
                }
            }

            // Detect Gmod root path for settings management (addonnomount.txt)
            try
            {
                var candidate = configuredGmodRoot;
                if (candidate == null && !hasCustomWorkshopPath)
                {
                    candidate = pathSnapshot?.GmodInstall?.InstallPath;
                }
                if (string.IsNullOrWhiteSpace(candidate) && !hasCustomWorkshopPath)
                {
                    candidate = Path.GetFullPath(Path.Combine(workshopPath, @"..\..\..\common\GarrysMod"));
                    errorHandler.HandleWarning(
                        "Garry's Mod appmanifest path was not resolved; falling back to workshop-relative path inference.",
                        "Constructor");
                }

                if (candidate != null && Directory.Exists(candidate))
                {
                    gmodRootPath = candidate;
                    gmodAddonStateStore = new GmodAddonStateStore(gmodRootPath);
                    errorHandler.HandleInfo($"Set gmodRootPath: {gmodRootPath}", "Constructor");
                    localAddonsPath = Path.Combine(gmodRootPath, "garrysmod", "addons");
                    localGmaAddonsPath = Path.Combine(localAddonsPath, "gma");
                    localRootGmaPath = Path.Combine(gmodRootPath, "garrysmod");
                }
                else
                {
                    errorHandler.HandleWarning("Garry's Mod root path not found; will not edit addonnomount.txt state store", "Constructor");
                }
            }
            catch (Exception ex)
            {
                errorHandler.HandleWarning($"Failed to resolve GMod root path: {ex.Message}", "Constructor");
            }
            
            // デバウンスタイマーの初期化
            _saveDebounceTimer = new System.Threading.Timer(
                OnSaveDebounceTimer,
                null,
                Timeout.Infinite,
                Timeout.Infinite
            );
        }



        public async Task InitializeAsync()
        {
            // Initializing Addon Manager
            try
            {
                if (eventLogger.IsExperimentContextActive && !eventLogger.Enabled)
                {
                    eventLogger.Enabled = true;
                }

                eventLogger.EnsureLogFileReady();

                if (Interlocked.Exchange(ref _sessionLogged, 1) == 0)
                {
                    LogExperimentEvent("SessionStart", eventScope: "system", result: "success");
                }

                if (modeStrategy.RequiresAdmin)
                {
                    junctionService.ValidateAdminPrivileges();
                }

                await modeStrategy.InitializeAsync(this);

                // 操作ログマネージャーを初期化
                operationLogManager = new OperationLogManager(managerPath);
                
                // 起動時に古いログをクリーンアップ
                operationLogManager.CleanupOldLogs();

                if (File.Exists(configPath) || File.Exists(configPath + ".bak"))
                {
                    await LoadConfigurationAsync();
                    
                    // ジャンクションアセットが存在しない場合は追加
                    if (DisableMode == DisableMode.Hard)
                    {
                        EnsureJunctionAssetExists();
                    }
                }
                else
                {
                    configuration = new Configuration();
                    configuration.CreateDefaultAssets(DisableMode == DisableMode.Hard);
                    await SaveConfigurationAsync();
                }

                // Recover a previous session before any observation or automatic
                // membership write can consume its temporary disabled IDs.
                await RecoverTrialAtStartupAsync();
                RecordCurrentPathState();
                await SaveConfigurationAsync();
                
                // 起動時のシステム整合性チェック
                await CheckIncompleteOperationsAsync();

                await MigrateExistingAddonsAsync();
                
                // 起動時のシステム整合性チェック
                await modeStrategy.ValidateSystemIntegrityAsync(this);
                
                // ジャンクション状態のアドオンを検出して更新
                if (DisableMode == DisableMode.Hard)
                {
                    await UpdateJunctionAssetAsync();
                }
                
                // Subscribeアセットに全アドオンが含まれていることを確認
                await EnsureAllAddonsInSubscribeAssetAsync();

                // Read-only observation: seed a brand-new profile or reconcile
                // GMod-side transitions before any explicit GAM runtime write.
                var initialObservation = await TryReconcileGmodDisabledAddonsFromRuntimeAsync(
                    "InitializeAsync");
                if (!string.IsNullOrWhiteSpace(initialObservation?.DeferredRecoveryOperationId))
                {
                    await TryQueueRecoveredRuntimeApplyAsync(
                        "InitializeAsync",
                        initialObservation.DeferredRecoveryOperationId);
                }
                
                // 最後にサブスクライブ解除されたアドオンをクリーンアップ
                await modeStrategy.CleanupUnsubscribedAddonsAsync(this);

                await SaveConfigurationImmediatelyAsync();

                // Initialization owns this cleanup. Await it so callers can safely dispose or
                // replace the manager directory as soon as InitializeAsync completes.
                await CleanupStaleIconCacheAsync();
                _initializationCompleted = true;
                
                // Addon Manager initialization complete
            }
            catch (Exception)
            {
                throw; // エラーを再スローして、呼び出し元で処理できるようにする
            }
        }

        private async Task CleanupStaleIconCacheAsync()
        {
            try
            {
                var snapshot = GetWorkshopSnapshotFromCache();
                if (!snapshot.IsAuthoritative)
                {
                    errorHandler.HandleWarning(
                        "Steam subscription state is not authoritative; skipping stale icon cleanup.",
                        "InitializeAsync");
                    return;
                }

                var activeIds = new HashSet<string>(
                    snapshot.SubscribedIds,
                    StringComparer.Ordinal);
                await workshopIconResolver.CleanupStaleIconsAsync(activeIds, TimeSpan.FromDays(30));
            }
            catch (Exception ex)
            {
                errorHandler.HandleWarning($"Failed to cleanup icon cache: {ex.Message}", "InitializeAsync");
            }
        }

        internal void EnsureManagerDirectories()
        {
            if (!Directory.Exists(managerPath))
            {
                ValidatePath(managerPath, "managerPath");
                Directory.CreateDirectory(managerPath);
                var dirInfo = new DirectoryInfo(managerPath);
                dirInfo.Attributes |= FileAttributes.Hidden;
            }

            if (!Directory.Exists(addonsPath))
            {
                ValidatePath(addonsPath, "addonsPath");
                Directory.CreateDirectory(addonsPath);
            }
        }

        internal void EnsureDataDirectory()
        {
            if (!Directory.Exists(managerPath))
            {
                ValidatePath(managerPath, "managerPath");
                Directory.CreateDirectory(managerPath);
            }
        }

        internal void TryMigrateLegacyManagerData()
        {
            if (DisableMode != DisableMode.Soft)
            {
                return;
            }

            var legacyManagerPath = Path.Combine(workshopPath, ".addon-manager");
            if (!Directory.Exists(legacyManagerPath))
            {
                return;
            }

            var legacyConfigPath = Path.Combine(legacyManagerPath, "config.json");
            if (!File.Exists(configPath) && File.Exists(legacyConfigPath))
            {
                try
                {
                    ValidatePath(legacyConfigPath, "legacyConfigPath");
                    ValidatePath(configPath, "configPath");
                    File.Copy(legacyConfigPath, configPath, true);
                    errorHandler.HandleInfo("Migrated legacy config.json to AppData for soft mode", "InitializeAsync");
                }
                catch (Exception ex)
                {
                    errorHandler.HandleWarning($"Failed to migrate legacy config.json: {ex.Message}", "InitializeAsync");
                }
            }

            var legacyPendingPath = Path.Combine(legacyManagerPath, "pending.json");
            if (!File.Exists(pendingPath) && File.Exists(legacyPendingPath))
            {
                try
                {
                    ValidatePath(legacyPendingPath, "legacyPendingPath");
                    ValidatePath(pendingPath, "pendingPath");
                    File.Copy(legacyPendingPath, pendingPath, true);
                    errorHandler.HandleInfo("Migrated legacy pending.json to AppData for soft mode", "InitializeAsync");
                }
                catch (Exception ex)
                {
                    errorHandler.HandleWarning($"Failed to migrate legacy pending.json: {ex.Message}", "InitializeAsync");
                }
            }
        }

        internal void WarnIfCacheOnDifferentDrive()
        {
            if (!string.IsNullOrEmpty(gmodCachePath) && !AreSameDrive(workshopPath, gmodCachePath))
            {
                errorHandler.HandleWarning(
                    $"Workshop content is located at {workshopPath}, while the Garry's Mod cache is at {gmodCachePath}. " +
                    "These paths reside on different drives, so hard link optimisation will fall back to file copies. " +
                    "Move the Steam library so both folders share the same volume to keep a single physical copy of each addon.",
                    "InitializeAsync");
            }
        }

        internal void EnsureCacheManagerDirectories()
        {
            if (string.IsNullOrEmpty(gmodCachePath))
            {
                return;
            }

            if (string.IsNullOrEmpty(gmodCacheManagerPath) || string.IsNullOrEmpty(gmodCacheAddonsPath))
            {
                return;
            }

            try
            {
                if (!Directory.Exists(gmodCachePath))
                {
                    errorHandler.HandleError(
                        new DirectoryNotFoundException($"Gmod cache path not found: {gmodCachePath}"),
                        "Cache path not found",
                        ErrorSeverity.Warning
                    );
                    gmodCacheManagerPath = null;
                    gmodCacheAddonsPath = null;
                    return;
                }

                if (!Directory.Exists(gmodCacheManagerPath))
                {
                    ValidatePath(gmodCacheManagerPath, "gmodCacheManagerPath");
                    Directory.CreateDirectory(gmodCacheManagerPath);
                    var dirInfo = new DirectoryInfo(gmodCacheManagerPath);
                    dirInfo.Attributes |= FileAttributes.Hidden;
                    errorHandler.HandleInfo($"Created cache manager directory: {gmodCacheManagerPath}", "InitializeAsync");
                }

                if (!Directory.Exists(gmodCacheAddonsPath))
                {
                    ValidatePath(gmodCacheAddonsPath, "gmodCacheAddonsPath");
                    Directory.CreateDirectory(gmodCacheAddonsPath);
                    errorHandler.HandleInfo($"Created cache addons directory: {gmodCacheAddonsPath}", "InitializeAsync");
                }
            }
            catch (Exception ex)
            {
                errorHandler.HandleError(ex, "Failed to create cache directories", ErrorSeverity.Error);
                gmodCacheManagerPath = null;
                gmodCacheAddonsPath = null;
            }
        }

        internal Task ValidateSystemIntegrityHardAsync()
        {
            return ValidateSystemIntegrityAsync();
        }

        internal Task CleanupUnsubscribedAddonsHardAsync()
        {
            return CleanupUnsubscribedAddonsAsync();
        }

        private async Task EnsureAllAddonsInSubscribeAssetAsync()
        {
            var snapshot = GetWorkshopSnapshotFromCache();
            SubscriptionObservationResult observation;
            SmartAssetReconciliationResult? smartReconciliation = null;

            await assetStatesGate.WaitAsync();
            try
            {
                using var tx = BeginConfigurationTransaction();
                try
                {
                    var subscribeAsset = configuration.Assets.FirstOrDefault(a => a.Id == SubscribeSystemAssetId);
                    if (subscribeAsset == null)
                    {
                        subscribeAsset = new Asset("Subscribe Asset", true)
                        {
                            Id = SubscribeSystemAssetId
                        };
                        configuration.Assets.Insert(0, subscribeAsset);
                    }

                    var needsSave =
                        subscribeAsset.Name != "Subscribe Asset" ||
                        !subscribeAsset.IsSystem ||
                        !subscribeAsset.ContainsAllAddons() ||
                        subscribeAsset.Addons.Count != 1 ||
                        subscribeAsset.AddonStates.Count > 0;

                    subscribeAsset.Name = "Subscribe Asset";
                    subscribeAsset.IsSystem = true;
                    subscribeAsset.IsFavorite = false;
                    subscribeAsset.SetAllAddons();
                    subscribeAsset.AddonStates.Clear();

                    observation = ObserveSubscriptions(configuration, snapshot);
                    needsSave |= observation.Changed;

                    if (snapshot.IsAuthoritative &&
                        configuration.Assets.Any(asset => asset.IsSmart))
                    {
                        needsSave |= RefreshClassificationMetadataForIds(
                            snapshot.SubscribedIds);
                        smartReconciliation = smartAssetReconciliationService.Reconcile(
                            configuration,
                            snapshot.SubscribedIds);
                        needsSave |= smartReconciliation.ConfigurationChanged;
                    }

                    if (needsSave)
                    {
                        await SaveConfigurationFromTransactionAsync(tx);
                    }

                    PublishPendingDownloadCount(observation.PendingDownloadCount);
                }
                catch
                {
                    RollbackConfigurationTransaction(tx, nameof(EnsureAllAddonsInSubscribeAssetAsync));
                    throw;
                }
            }
            finally
            {
                assetStatesGate.Release();
            }

            await ApplyMembershipChangesAsync(
                snapshot,
                "EnsureAllAddonsInSubscribeAsset",
                smartReconciliation,
                observation);
        }

        public async Task<bool> RefreshGmodDisabledAddonsFromRuntimeAsync()
        {
            GmodDisabledAddonReconciliationResult? result;
            await _runtimeReconcileGate.WaitAsync();
            try
            {
                if (recoverTrialOnRefresh)
                    await TryRecoverInterruptedTrialAsync();

                result = await TryReconcileGmodDisabledAddonsFromRuntimeAsync(
                    "RefreshGmodDisabledAddonsFromRuntime");
            }
            finally
            {
                _runtimeReconcileGate.Release();
            }

            if (!string.IsNullOrWhiteSpace(result?.DeferredRecoveryOperationId))
            {
                await TryQueueRecoveredRuntimeApplyAsync(
                    "RefreshGmodDisabledAddonsFromRuntime",
                    result.DeferredRecoveryOperationId);
            }

            return result?.MembershipChanged ?? false;
        }

        internal async Task<RuntimeApplyAttemptResult?> ApplyPendingRuntimeStatesAsync(
            Guid generation, long? deferredGeneration)
        {
            StateMatchResult? matchResult = null;
            RuntimeApplyAttemptResult? attemptResult = null;
            string? deferredRecoveryOperationId = null;

            while (true)
            {
                // Always invoke external CaptureRuntimeApplyGenerationProvider strictly outside L1/L2.
                if (IsApplyMarkerGenerationRetired(generation) ||
                    CaptureRuntimeApplyGenerationProvider?.Invoke() != generation ||
                    IsGmodCurrentlyRunning())
                    return null;

                var fullApplySequenceBeforeWait = Volatile.Read(ref _completedFullApplySequence);
                var recheckOutsideGate = false;

                await _runtimeReconcileGate.WaitAsync();
                try
                {
                    // An explicit full apply can finish while this retry is waiting.
                    // Never let a retired generation write again after that success,
                    // and never call the external capture provider while holding L2.
                    if (IsApplyMarkerGenerationRetired(generation) || IsGmodCurrentlyRunning())
                        return null;

                    if (Volatile.Read(ref _completedFullApplySequence) != fullApplySequenceBeforeWait)
                    {
                        recheckOutsideGate = true;
                    }
                    else
                    {
                        await SaveConfigurationImmediatelyAsync();
                        if (IsApplyMarkerGenerationRetired(generation) || IsGmodCurrentlyRunning())
                            return null;

                        matchResult = await UpdateAddonStatesCoreAsync(
                            logEvents: true, parentOperationId: null, progress: null,
                            observeExternalChanges: true, allowConflictSupersede: false,
                            runtimeApplyAlreadyQueued: true);
                        deferredRecoveryOperationId = matchResult.DeferredRecoveryOperationId;
                        if (matchResult.Succeeded && matchResult.AppliedFullConfiguration)
                        {
                            RecordCompletedFullApplyLocked(generation, matchResult.RecoveredMarkerGeneration);
                        }
                        // A failed enqueue can leave both an older marker and a durable
                        // fallback. Retire only the generations captured before this retry.
                        if (matchResult.FailureCode == RuntimeAttributionConflictFailureCode && deferredGeneration.HasValue)
                        {
                            // Keep the conflict latched until both copies of this exact request are retired.
                            ClearDeferredRuntimeApply(deferredGeneration.Value, "CancelConflictedApply");
                            if (CaptureDeferredRuntimeApplyGeneration() == deferredGeneration)
                                throw new IOException("Could not persist cancellation of the conflicting deferred apply.");
                        }
                        attemptResult = new RuntimeApplyAttemptResult(matchResult.Succeeded, matchResult.FailureCode,
                            matchResult.AttributionConflictOperationId);
                    }
                }
                finally
                {
                    _runtimeReconcileGate.Release();
                }

                if (!recheckOutsideGate)
                    break;
            }

            if (!string.IsNullOrWhiteSpace(deferredRecoveryOperationId))
            {
                await TryQueueRecoveredRuntimeApplyAsync(
                    "ApplyPendingRuntimeStates",
                    deferredRecoveryOperationId);
            }

            if (matchResult != null)
            {
                CompletePendingRuntimeApply((generation, deferredGeneration), matchResult);
            }

            return attemptResult;
        }

        private async Task<GmodDisabledAddonReconciliationResult?> TryReconcileGmodDisabledAddonsFromRuntimeAsync(
            string operationName,
            ISet<string>? authoritativeSubscribedIds = null,
            bool runtimeApplyAlreadyQueued = false) =>
            (await ReconcileRuntimeWithResultAsync(
                operationName, authoritativeSubscribedIds, runtimeApplyAlreadyQueued)).Observation;

        private async Task<(GmodDisabledAddonReconciliationResult? Observation, string? FailureCode)>
            ReconcileRuntimeWithResultAsync(
                string operationName,
                ISet<string>? authoritativeSubscribedIds,
                bool runtimeApplyAlreadyQueued)
        {
            // Keep the last real observation until the temporary overlay is gone.
            if (HasActiveTrial)
                return (null, "addon_trial_active");

            var workshopSnapshot = GetWorkshopSnapshotFromCache();
            PublishPendingDownloadCount(
                workshopSnapshot.SubscribedIds
                    .Except(workshopSnapshot.InstalledIds, StringComparer.Ordinal)
                    .Count());

            var subscribedIds = authoritativeSubscribedIds;
            if (subscribedIds == null && workshopSnapshot.IsAuthoritative)
            {
                subscribedIds = new HashSet<string>(
                    workshopSnapshot.SubscribedIds,
                    StringComparer.Ordinal);
            }
            if (subscribedIds == null)
            {
                errorHandler.HandleWarning(
                    "Steam Workshop subscription state is not authoritative; GMod-side addon changes were not synchronized.",
                    operationName);
                return (null, "subscription_state_unavailable");
            }

            if (gmodAddonStateStore == null)
            {
                errorHandler.HandleWarning(
                    "Garry's Mod settings path is unavailable; GMod-side addon changes were not synchronized.",
                    operationName);
                return (null, "runtime_write_failed");
            }

            AddonMountSnapshot runtimeSnapshot;
            try
            {
                runtimeSnapshot = gmodAddonStateStore.ReadSnapshot();
            }
            catch (Exception ex)
            {
                errorHandler.HandleWarning(
                    $"Failed to read addonnomount.txt for GMod-side synchronization: {ex.Message}",
                    operationName);
                return (null, "runtime_write_failed");
            }

            if (!runtimeSnapshot.IsValidFormat)
            {
                errorHandler.HandleWarning(
                    "addonnomount.txt is malformed; GMod-side addon changes and attribution baselines were left unchanged.",
                    operationName);
                return (null, "runtime_state_invalid");
            }

            var committedAssets = GetCommittedAssetsSnapshotForRuntime();
            var migrationDesiredStates = configuration.GmodAttributionMigrationPending
                ? BuildExpectedStatesForAssets(
                    committedAssets
                        .Where(asset => !GmodDisabledAddonReconciliationService
                            .IsProtectedSystemAsset(asset.Id))
                        .ToList(),
                    subscribedIds)
                : null;
            RuntimeObservationRollback observationRollback;
            GmodDisabledAddonReconciliationResult result;
            lock (_saveLock)
            {
                observationRollback = CaptureRuntimeObservationRollbackLocked(configuration);
                var allowInitialSeed = !configuration.InitialRuntimeImportCompleted;
                result = gmodDisabledAddonReconciliationService.ReconcileValidObservation(
                    configuration,
                    subscribedIds,
                    runtimeSnapshot.DisabledIds,
                    runtimeSnapshot.ObservedAtUtc,
                    allowInitialSeed,
                    gmodAddonStateStore.NoMountFilePath,
                    migrationDesiredStates);
            }

            if (!result.Changed)
            {
                return (result, null);
            }

            try
            {
                await SaveConfigurationImmediatelyAsync();
            }
            catch
            {
                lock (_saveLock)
                {
                    RestoreRuntimeObservationRollbackLocked(configuration, observationRollback);
                }
                throw;
            }

            if (result.PendingRecovery == PendingGamRuntimeWriteRecovery.NotApplied)
            {
                if (runtimeApplyAlreadyQueued)
                {
                    var previousPending = configuration.PendingGamRuntimeWrite;
                    lock (_saveLock)
                    {
                        configuration.PendingGamRuntimeWrite = null;
                    }
                    try
                    {
                        await SaveConfigurationImmediatelyAsync();
                    }
                    catch
                    {
                        lock (_saveLock)
                        {
                            configuration.PendingGamRuntimeWrite = previousPending;
                        }
                        throw;
                    }
                    recoveredRuntimeApplyOperationId = null;
                }
                else
                {
                    // Stage recovery queueing so external queue callbacks execute strictly
                    // outside L1/L2 locks after _runtimeReconcileGate is released.
                    result.DeferredRecoveryOperationId = configuration.PendingGamRuntimeWrite?.OperationId;
                }
            }

            if (result.PendingRecovery == PendingGamRuntimeWriteRecovery.Conflicted)
            {
                SafeLogWarning(
                    "A pending GAM runtime write conflicted with the current GMod state. Current GMod changes were preserved and no automatic overwrite was performed.",
                    operationName);
            }

            return (result, null);
        }

        private async Task<Guid?> TryQueueRecoveredRuntimeApplyAsync(
            string operationName,
            string? expectedOperationId = null)
        {
            if (!AllowsAutomaticRuntimeApply())
                return null;

            PendingGamRuntimeWrite? pendingIntent;
            string pendingOperationId;
            lock (_saveLock)
            {
                pendingIntent = configuration.PendingGamRuntimeWrite;
                if (pendingIntent == null ||
                    pendingIntent.ConflictDetected ||
                    string.IsNullOrWhiteSpace(pendingIntent.OperationId) ||
                    (!string.IsNullOrWhiteSpace(expectedOperationId) &&
                     !string.Equals(pendingIntent.OperationId, expectedOperationId, StringComparison.Ordinal)))
                {
                    return null;
                }

                pendingOperationId = pendingIntent.OperationId;
                if (!_inFlightRecoveryOperationIds.Add(pendingOperationId))
                {
                    return null;
                }
            }

            Guid? staleGenerationToClear = null;
            try
            {
                var queue = QueueRuntimeApplyProvider;
                var trackedQueue = QueueRuntimeApplyTrackedProvider;
                if (queue == null && trackedQueue == null)
                {
                    lock (_saveLock)
                    {
                        if (string.Equals(configuration.PendingGamRuntimeWrite?.OperationId, pendingOperationId, StringComparison.Ordinal))
                        {
                            recoveredRuntimeApplyOperationId = pendingOperationId;
                        }
                    }
                    return null;
                }

                Guid? queuedGeneration = null;
                try
                {
                    if (trackedQueue != null)
                    {
                        queuedGeneration = trackedQueue.Invoke(RuntimeStateStorePath);
                    }
                    else
                    {
                        queue!.Invoke();
                    }
                }
                catch (Exception ex)
                {
                    lock (_saveLock)
                    {
                        if (string.Equals(configuration.PendingGamRuntimeWrite?.OperationId, pendingOperationId, StringComparison.Ordinal))
                        {
                            recoveredRuntimeApplyOperationId = pendingOperationId;
                        }
                    }
                    SafeLogWarning(
                        $"Failed to durably queue recovered runtime apply: {ex.Message}",
                        operationName);
                    return null;
                }

                await _runtimeReconcileGate.WaitAsync();
                try
                {
                    PendingGamRuntimeWrite? liveIntent;
                    lock (_saveLock)
                    {
                        liveIntent = configuration.PendingGamRuntimeWrite;
                        if (liveIntent == null ||
                            liveIntent.ConflictDetected ||
                            !string.Equals(liveIntent.OperationId, pendingOperationId, StringComparison.Ordinal))
                        {
                            if (string.Equals(recoveredRuntimeApplyOperationId, pendingOperationId, StringComparison.Ordinal))
                            {
                                recoveredRuntimeApplyOperationId = null;
                            }
                            staleGenerationToClear = queuedGeneration;
                            return null;
                        }
                        configuration.PendingGamRuntimeWrite = null;
                    }

                    try
                    {
                        await SaveConfigurationImmediatelyAsync();
                        lock (_saveLock)
                        {
                            if (string.Equals(recoveredRuntimeApplyOperationId, pendingOperationId, StringComparison.Ordinal))
                            {
                                recoveredRuntimeApplyOperationId = null;
                            }
                        }
                        return queuedGeneration;
                    }
                    catch (Exception ex)
                    {
                        lock (_saveLock)
                        {
                            if (configuration.PendingGamRuntimeWrite == null)
                            {
                                configuration.PendingGamRuntimeWrite = liveIntent;
                            }
                            if (string.Equals(configuration.PendingGamRuntimeWrite?.OperationId, liveIntent.OperationId, StringComparison.Ordinal))
                            {
                                recoveredRuntimeApplyOperationId = liveIntent.OperationId;
                            }
                        }
                        SafeLogWarning(
                            $"Failed to durably clear recovered runtime write after queueing: {ex.Message}",
                            operationName);
                        return null;
                    }
                }
                finally
                {
                    _runtimeReconcileGate.Release();
                }
            }
            finally
            {
                lock (_saveLock)
                {
                    _inFlightRecoveryOperationIds.Remove(pendingOperationId);
                }

                if (staleGenerationToClear.HasValue)
                {
                    try
                    {
                        ClearRuntimeApplyIfGenerationProvider?.Invoke(staleGenerationToClear.Value);
                    }
                    catch (Exception ex)
                    {
                        SafeLogWarning(
                            $"Failed to clear stale recovered runtime apply marker: {ex.Message}",
                            operationName);
                    }
                }
            }
        }

        private async Task ApplyMembershipChangesAsync(
            SteamWorkshopSnapshot snapshot,
            string operationName,
            SmartAssetReconciliationResult? smartChanges = null,
            SubscriptionObservationResult? observation = null,
            IReadOnlyList<Asset>? removedAssets = null)
        {
            if (!snapshot.IsAuthoritative || observation?.IsAuthoritative == false)
            {
                return;
            }

            var subscribedIds = new HashSet<string>(
                snapshot.SubscribedIds.Where(IsWorkshopNumericId),
                StringComparer.Ordinal);
            if (smartChanges?.MembershipChanged != true &&
                removedAssets == null &&
                configuration.PathState.PendingMembershipApply == null &&
                (observation == null || GetPendingNewSubscriptionIds(subscribedIds).Count == 0))
            {
                return;
            }

            // Evaluate external queue providers strictly outside L1/L2.
            if (HasActiveTrial || !AllowsAutomaticRuntimeApply())
            {
                return;
            }
            var runtimeApplyAlreadyQueued = CaptureRuntimeApplyGenerationProvider?.Invoke() != null;

            var shouldQueueDeferredApply = false;
            string? deferredRecoveryOperationId = null;
            await _runtimeReconcileGate.WaitAsync();
            try
            {
                do
                {
                    // Neither a scoped write nor a new queue entry may adopt another install.
                    bool deferredTargetsOtherInstall;
                    lock (_saveLock)
                    {
                        deferredTargetsOtherInstall =
                            configuration.PendingRuntimeApplyRequired &&
                            !PendingChangeManager.TargetsInstall(
                                configuration.PendingRuntimeApplyStateStorePath,
                                RuntimeStateStorePath);
                    }
                    if (HasActiveTrial || deferredTargetsOtherInstall)
                        break;

                    // Compare both configurations against the same GMod-side
                    // observation. An interrupted write cannot be superseded here.
                    var priorObservation = string.Equals(configuration.LastObservedGmodStateStorePath,
                        RuntimeStateStorePath, StringComparison.OrdinalIgnoreCase)
                        ? configuration.LastObservedGmodAddonStates : null;
                    var reconciliation =
                        await TryReconcileGmodDisabledAddonsFromRuntimeAsync(
                            operationName + ".ReconcileGmodState",
                            subscribedIds,
                            runtimeApplyAlreadyQueued);
                    deferredRecoveryOperationId = reconciliation?.DeferredRecoveryOperationId;
                    if (configuration.PendingGamRuntimeWrite != null ||
                        reconciliation?.PendingRecovery is PendingGamRuntimeWriteRecovery.NotApplied
                            or PendingGamRuntimeWriteRecovery.Conflicted)
                    {
                        await SetMembershipRetryAsync(null);
                        break;
                    }

                    var changedTargets = GetChangedMembershipTargets(
                        subscribedIds, smartChanges, removedAssets);
                    MergeUnappliedMembershipTargets(subscribedIds, changedTargets, priorObservation, out var hasFreshChanges);
                    if (changedTargets.Count == 0)
                        await SetMembershipRetryAsync(null);

                    if (reconciliation == null)
                    {
                        // Never write without a valid observation. A running game
                        // still needs its normal exit-time reconcile for a confirmed
                        // desired change, provided no unresolved journal exists.
                        if (hasFreshChanges && IsGmodCurrentlyRunning())
                        {
                            shouldQueueDeferredApply = true;
                        }
                        else if (changedTargets.Count > 0)
                        {
                            await SetMembershipRetryAsync(changedTargets);
                        }
                        break;
                    }

                    var pendingIds = new HashSet<string>(changedTargets.Keys, StringComparer.Ordinal);
                    if (observation != null)
                    {
                        // A new subscription needs an initial application even when
                        // its Smart membership is neutral. Apply overlapping IDs once.
                        var newIds = GetPendingNewSubscriptionIds(subscribedIds);
                        hasFreshChanges |= observation.NewlySubscribedIds.Any(newIds.Contains);
                        pendingIds.UnionWith(newIds);
                    }
                    if (pendingIds.Count == 0)
                    {
                        break;
                    }

                    if (IsGmodCurrentlyRunning())
                    {
                        if (hasFreshChanges)
                            shouldQueueDeferredApply = true;
                        else
                            await SetMembershipRetryAsync(changedTargets);
                        break;
                    }

                    if (changedTargets.Count > 0)
                    {
                        // Persist the scoped retry before attempting the replace. Successful
                        // writes retire just their own IDs in RecordSuccessfulGamWrite.
                        await SetMembershipRetryAsync(changedTargets);
                        var scopedResult = await UpdateAddonStatesCoreAsync(
                            logEvents: true,
                            parentOperationId: null,
                            progress: null,
                            observeExternalChanges: false,
                            allowConflictSupersede: false,
                            runtimeScope: pendingIds,
                            allowDeferral: hasFreshChanges);
                        if (!scopedResult.Succeeded &&
                            scopedResult.FailureCode == "gmod_running_deferred" &&
                            hasFreshChanges)
                        {
                            shouldQueueDeferredApply = true;
                        }
                        break;
                    }

                    if (await ApplyNewSubscriptionStatesAsync(pendingIds, allowDeferral: hasFreshChanges).ConfigureAwait(false))
                    {
                        // Persist the metadata cache after the durable runtime journal.
                        await SaveConfigurationImmediatelyAsync();
                        break;
                    }

                    if (hasFreshChanges && IsGmodCurrentlyRunning())
                    {
                        shouldQueueDeferredApply = true;
                    }

                    // The destination saved with the subscription owns the retry.
                    // A failed file replacement never authorizes a full-profile apply.
                }
                while (false);
            }
            finally
            {
                _runtimeReconcileGate.Release();
            }

            if (!string.IsNullOrWhiteSpace(deferredRecoveryOperationId))
            {
                await TryQueueRecoveredRuntimeApplyAsync(
                    operationName + ".ReconcileGmodState",
                    deferredRecoveryOperationId);
            }

            if (shouldQueueDeferredApply)
            {
                QueueRuntimeApplyOrRemember(operationName);
            }
        }

        private async Task<bool> ApplyNewSubscriptionStatesAsync(ISet<string> pendingIds, bool allowDeferral)
        {
            var targetStates = BuildExpectedStatesForAssets(
                GetCommittedAssetsSnapshotForRuntime(),
                pendingIds);
            var (succeeded, _, _) = await ApplyAddonStateStoreBulkAsync(
                targetStates,
                allowConflictSupersede: false,
                allowDeferral,
                scoped: true).ConfigureAwait(false);
            if (!succeeded)
            {
                return false;
            }

            foreach (var target in targetStates)
            {
                if (configuration.AddonMetadata.TryGetValue(target.Key, out var metadata))
                {
                    metadata.IsEnabled = target.Value;
                }
            }
            return true;
        }

        private HashSet<string> GetPendingNewSubscriptionIds(ISet<string> subscribedIds)
        {
            var pending = configuration.PathState.PendingNewSubscriptionPaths;
            return pending == null
                ? new HashSet<string>(StringComparer.Ordinal)
                : pending.Where(pair => subscribedIds.Contains(pair.Key) &&
                        PendingChangeManager.TargetsInstall(pair.Value, RuntimeStateStorePath))
                    .Select(pair => pair.Key).ToHashSet(StringComparer.Ordinal);
        }

        internal async Task<bool> FinalizeRuntimeAttributionConflictAsync(
            string? expectedOperationId)
        {
            await _runtimeReconcileGate.WaitAsync();
            try
            {
                return await FinalizeRuntimeAttributionConflictCoreAsync(
                    expectedOperationId);
            }
            finally
            {
                _runtimeReconcileGate.Release();
            }
        }

        internal void TryFinalizeOrphanedRuntimeAttributionConflict(
            bool noPendingMarkerDurablyConfirmed)
        {
            if (!noPendingMarkerDurablyConfirmed)
            {
                return;
            }

            _runtimeReconcileGate.Wait();
            try
            {
                var pending = configuration.PendingGamRuntimeWrite;
                if (pending?.ConflictDetected != true)
                {
                    return;
                }

                FinalizeRuntimeAttributionConflictSynchronouslyCore(
                    pending.OperationId);
            }
            finally
            {
                _runtimeReconcileGate.Release();
            }
        }

        private async Task<bool> FinalizeRuntimeAttributionConflictCoreAsync(
            string? expectedOperationId)
        {
            var pending = configuration.PendingGamRuntimeWrite;
            if (pending?.ConflictDetected != true ||
                string.IsNullOrWhiteSpace(expectedOperationId) ||
                !string.Equals(
                    pending.OperationId,
                    expectedOperationId,
                    StringComparison.Ordinal))
            {
                return false;
            }

            lock (_saveLock)
            {
                configuration.PendingGamRuntimeWrite = null;
            }
            try
            {
                await SaveConfigurationImmediatelyAsync();
                return true;
            }
            catch
            {
                lock (_saveLock)
                {
                    configuration.PendingGamRuntimeWrite = pending;
                }
                throw;
            }
        }

        private bool FinalizeRuntimeAttributionConflictSynchronouslyCore(
            string? expectedOperationId)
        {
            var pending = configuration.PendingGamRuntimeWrite;
            if (pending?.ConflictDetected != true ||
                string.IsNullOrWhiteSpace(expectedOperationId) ||
                !string.Equals(
                    pending.OperationId,
                    expectedOperationId,
                    StringComparison.Ordinal))
            {
                return false;
            }

            lock (_saveLock)
            {
                configuration.PendingGamRuntimeWrite = null;
            }
            try
            {
                SaveConfigurationImmediatelySynchronously();
                return true;
            }
            catch
            {
                lock (_saveLock)
                {
                    configuration.PendingGamRuntimeWrite = pending;
                }
                throw;
            }
        }


        public int SaveDebounceMilliseconds
        {
            get => _saveDebounceMilliseconds;
            set
            {
                if (value < 100) value = 100; // 最小100ms
                if (value > 10000) value = 10000; // 最大10秒
                _saveDebounceMilliseconds = value;
            }
        }

        public Configuration GetConfiguration()
        {
            return configuration;
        }

        public bool IsLocalAddonId(string addonId)
        {
            if (string.IsNullOrWhiteSpace(addonId))
            {
                return false;
            }

            if (configuration?.AddonMetadata != null &&
                configuration.AddonMetadata.TryGetValue(addonId, out var addon))
            {
                return addon.IsLocal;
            }

            return addonId.StartsWith("local_", StringComparison.OrdinalIgnoreCase);
        }

        public Dictionary<string, WorkshopAddon> GetAllAddons()
        {
            return configuration.AddonMetadata;
        }


        public string? GmodInstallPath => gmodRootPath;
        public string GetWorkshopPath() => workshopPath;
        public string GetManagerPath() => managerPath;
        
        public SteamWorkshopService GetSteamWorkshopService() => steamWorkshopService;
        
        public IIconResolver GetWorkshopIconResolver()
        {
            return workshopIconResolver;
        }
        
        public string GetThumbnailCachePath()
        {
            var path = Path.Combine(managerPath, "thumbnails");
            ValidatePath(path, "thumbnailCachePath");
            if (!Directory.Exists(path))
            {
                Directory.CreateDirectory(path);
            }
            return path;
        }
        

        public void Dispose()
        {
            if (_sessionLogged != 0)
            {
                LogExperimentEvent("SessionEnd", eventScope: "system", result: "success");
            }

            lock (_saveLock)
            {
                _saveDebounceTimer.Change(Timeout.Infinite, Timeout.Infinite);
                _saveRequested = false;
            }

            if (_initializationCompleted)
            {
                try
                {
                    // Always enqueue one final snapshot. The save gate places it after
                    // any debounce callback that already cleared _saveRequested but is
                    // still serializing or waiting to write.
                    var saveTask = Task.Run(() => SaveConfigurationInternalAsync());
                    if (!saveTask.Wait(DisposeSaveFlushTimeout))
                    {
                        errorHandler.HandleWarning(
                            $"Timed out while flushing configuration during dispose after {DisposeSaveFlushTimeout.TotalSeconds:0} seconds.",
                            "Dispose");
                    }
                }
                catch (Exception ex)
                {
                    errorHandler.HandleError(ex, "Dispose", ErrorSeverity.Warning);
                }
            }

            _saveDebounceTimer?.Dispose();
            _workshopScanGate.Dispose();
        }
        
    }
}
