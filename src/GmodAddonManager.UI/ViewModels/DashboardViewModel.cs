using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Reactive;
using System.Security.Cryptography;
using ReactiveUI;
using GmodAddonManager.Core.Models;
using GmodAddonManager.Core.Services;
using GmodAddonManager.UI.Services;

namespace GmodAddonManager.UI.ViewModels
{
    public class DashboardViewModel : ViewModelBase
    {
        private readonly AddonManager _addonManager;
        
        private int _totalAddons;
        private int _enabledAddons;
        private int _disabledAddons;
        private string _actualStateSummary = "";
        private string _pendingChangesText = "";
        private bool _hasPendingChanges;
        private string _totalSize = "0 B";
        private string _currentTip = "";
        private string? _lastUndoActionId;
        private int _lastRecentCount = -1;
        private string? _lastRecentLanguage;
        
        public DashboardViewModel(AddonManager addonManager)
        {
            _addonManager = addonManager;
            
            // コマンドの初期化
            CheckNewAddonsCommand = ReactiveCommand.Create(() =>
            {
                var mainViewModel = ViewModelLocator.MainWindowViewModel;
                if (mainViewModel?.RefreshCommand != null)
                {
                    mainViewModel.RefreshCommand.Execute().Subscribe(
                        _ => { },
                        ex => SafeFileLogger.TryLogException("DashboardViewModel.CheckNewAddonsCommand", ex));
                }
            });
            
            Refresh();
            ShowRandomTip();
        }
        
        public string Version => $"v{GetType().Assembly.GetName().Version?.ToString(3) ?? "1.0.0"}";
        
        public int TotalAddons
        {
            get => _totalAddons;
            private set => SetAndRaise(ref _totalAddons, value);
        }
        
        public int EnabledAddons
        {
            get => _enabledAddons;
            private set => SetAndRaise(ref _enabledAddons, value);
        }
        
        public int DisabledAddons
        {
            get => _disabledAddons;
            private set => SetAndRaise(ref _disabledAddons, value);
        }

        public string ActualStateSummary
        {
            get => _actualStateSummary;
            private set => SetAndRaise(ref _actualStateSummary, value);
        }

        public string PendingChangesText
        {
            get => _pendingChangesText;
            private set => SetAndRaise(ref _pendingChangesText, value);
        }

        public bool HasPendingChanges
        {
            get => _hasPendingChanges;
            private set => SetAndRaise(ref _hasPendingChanges, value);
        }
        
        public string TotalSize
        {
            get => _totalSize;
            private set => SetAndRaise(ref _totalSize, value);
        }
        
        public string CurrentTip
        {
            get => _currentTip;
            private set => SetAndRaise(ref _currentTip, value);
        }
        
        public ObservableCollection<RecentActivityItem> RecentActivities { get; } = new();
        
        public bool HasRecentActivity => RecentActivities.Count > 0;
        
        public ReactiveCommand<Unit, Unit> CheckNewAddonsCommand { get; }

        public void Refresh()
        {
            UpdateStatistics();
            RefreshRecentActivitiesIfChanged();
        }

        internal void Refresh(
            IReadOnlyDictionary<string, ResolvedAddonState> resolvedStates,
            IReadOnlyDictionary<string, bool> actualStates)
        {
            UpdateStatisticsCore(resolvedStates, actualStates);
            RefreshRecentActivitiesIfChanged();
        }

        public void RefreshRecentActivitiesIfChanged()
        {
            try
            {
                var undoManager = _addonManager.GetUndoManager();
                var recent = undoManager.GetHistory(5);
                var topId = recent.FirstOrDefault()?.Id;
                var currentLanguage = LocalizationManager.Instance.CurrentLanguage;
                if (recent.Count == _lastRecentCount &&
                    string.Equals(topId, _lastUndoActionId, StringComparison.Ordinal) &&
                    string.Equals(currentLanguage, _lastRecentLanguage, StringComparison.Ordinal))
                {
                    return;
                }

                ApplyRecentActivities(recent, currentLanguage);
            }
            catch (Exception ex)
            {
                SafeFileLogger.TryLogException("DashboardViewModel.RefreshRecentActivitiesIfChanged", ex);
            }
        }
        
        public void UpdateStatistics()
        {
            try
            {
                var resolvedStates = _addonManager.GetResolvedAddonStates();
                var actualStates = _addonManager.CaptureState().States;
                UpdateStatisticsCore(resolvedStates, actualStates);
            }
            catch (Exception ex)
            {
                SafeFileLogger.TryLogException("DashboardViewModel.UpdateStatistics", ex);
            }
        }

        private void UpdateStatisticsCore(
            IReadOnlyDictionary<string, ResolvedAddonState> resolvedStates,
            IReadOnlyDictionary<string, bool> actualStates)
        {
            try
            {
                var config = _addonManager.GetConfiguration();
                var totalAddons = resolvedStates.Count;
                TotalAddons = totalAddons;
                EnabledAddons = resolvedStates.Values.Count(state => state.DesiredEnabled);
                DisabledAddons = totalAddons - EnabledAddons;

                var observedEnabled = 0;
                var observedDisabled = 0;
                foreach (var addonId in resolvedStates.Keys)
                {
                    if (actualStates.TryGetValue(addonId, out var isEnabled))
                    {
                        if (isEnabled)
                        {
                            observedEnabled++;
                        }
                        else
                        {
                            observedDisabled++;
                        }
                    }
                }

                var observedUnknown = totalAddons - observedEnabled - observedDisabled;
                if (totalAddons == 0)
                {
                    ActualStateSummary = L.Format("Dashboard.ActualStateCounts", 0, 0);
                }
                else if (observedUnknown == totalAddons)
                {
                    ActualStateSummary = L.Get("Common.Unknown");
                }
                else if (observedUnknown > 0)
                {
                    ActualStateSummary = L.Format(
                        "Dashboard.ActualStateCountsWithUnknown",
                        observedEnabled,
                        observedDisabled,
                        observedUnknown);
                }
                else
                {
                    ActualStateSummary = L.Format(
                        "Dashboard.ActualStateCounts",
                        observedEnabled,
                        observedDisabled);
                }

                var pendingCount = _addonManager.PendingChangeCountProvider?.Invoke() ?? 0;
                HasPendingChanges = pendingCount > 0;
                PendingChangesText = pendingCount > 0
                    ? L.Format("Status.PendingChanges", pendingCount)
                    : string.Empty;
                
                // メタデータ上の既知サイズのみを集計（同期ディスク走査は行わない）
                TotalSize = FormatTotalSizeSummary(resolvedStates.Keys, config.AddonMetadata);
            }
            catch (Exception ex)
            {
                SafeFileLogger.TryLogException("DashboardViewModel.UpdateStatistics", ex);
            }
        }

        internal static string FormatTotalSizeSummary(
            IEnumerable<string> addonIds,
            IReadOnlyDictionary<string, WorkshopAddon> addonMetadata)
        {
            var totalAddons = 0;
            long totalBytes = 0;
            var knownSizeCount = 0;
            foreach (var addonId in addonIds)
            {
                totalAddons++;
                if (addonMetadata.TryGetValue(addonId, out var metadata) &&
                    HasKnownSize(metadata))
                {
                    totalBytes += metadata.Size;
                    knownSizeCount++;
                }
            }

            if (totalAddons == 0)
            {
                return "0 B";
            }

            if (knownSizeCount == 0)
            {
                return L.Get("Common.Unknown");
            }

            if (knownSizeCount < totalAddons)
            {
                return L.Format(
                    "Dashboard.PartialTotalSize",
                    FormatFileSize(totalBytes),
                    knownSizeCount,
                    totalAddons);
            }

            return FormatFileSize(totalBytes);
        }

        private static bool HasKnownSize(WorkshopAddon? metadata)
        {
            if (metadata == null || metadata.Size < 0)
            {
                return false;
            }

            if (metadata.Size > 0)
            {
                return true;
            }

            return metadata.IsAvailable &&
                   !metadata.IsDownloadPending &&
                   !string.IsNullOrWhiteSpace(metadata.FolderPath);
        }
        
        private void ApplyRecentActivities(List<UndoAction> history, string language)
        {
            RecentActivities.Clear();
            _lastUndoActionId = history.FirstOrDefault()?.Id;
            _lastRecentCount = history.Count;
            _lastRecentLanguage = language;
            
            foreach (var action in history)
            {
                RecentActivities.Add(new RecentActivityItem
                {
                    Time = action.Timestamp.ToString("HH:mm"),
                    Description = GetActionDescription(action)
                });
            }
            
            this.RaisePropertyChanged(nameof(HasRecentActivity));
        }
        
        private string GetActionDescription(Core.Models.UndoAction action)
        {
            var unknown = L.Get("Common.Unknown");
            return action.Type switch
            {
                Core.Models.UndoActionType.AddonAddedToAsset => L.Format("Dashboard.Activity.AddedToAsset", action.AffectedAddonIds?.Count ?? 1, action.AssetName ?? unknown),
                Core.Models.UndoActionType.AddonRemovedFromAsset => L.Format("Dashboard.Activity.RemovedFromAsset", action.AffectedAddonIds?.Count ?? 1),
                Core.Models.UndoActionType.AssetCreated => L.Format("Dashboard.Activity.CreatedAsset", action.AssetName ?? unknown),
                Core.Models.UndoActionType.AssetDeleted => L.Format("Dashboard.Activity.DeletedAsset", action.AssetName ?? unknown),
                Core.Models.UndoActionType.AssetEnabled => L.Format("Dashboard.Activity.AssetEnabled", action.AssetName ?? unknown),
                Core.Models.UndoActionType.AssetDisabled => L.Format("Dashboard.Activity.AssetDisabled", action.AssetName ?? unknown),
                Core.Models.UndoActionType.AssetExcluded => L.Format("Dashboard.Activity.AssetExcluded", action.AssetName ?? unknown),
                Core.Models.UndoActionType.AddonStateChanged => action.AffectedAddonIds != null && action.AffectedAddonIds.Count > 1
                    ? L.Format("Dashboard.Activity.AddonStateChangedBatch", action.AffectedAddonIds.Count)
                    : L.Format("Dashboard.Activity.AddonStateChanged",
                        !string.IsNullOrWhiteSpace(action.AddonName)
                            ? action.AddonName
                            : action.AffectedAddonIds != null && action.AffectedAddonIds.Count == 1
                                ? action.AffectedAddonIds[0]
                                : unknown),
                Core.Models.UndoActionType.AssetMerged => L.Format("Dashboard.Activity.AssetMerged", action.AssetName ?? unknown),
                _ => action.Description
            };
        }
        
        private void ShowRandomTip()
        {
            var tips = new List<string>
            {
                L.Get("Dashboard.Tip1"),
                L.Get("Dashboard.Tip2"),
                L.Get("Dashboard.Tip3"),
                L.Get("Dashboard.Tip4"),
                L.Get("Dashboard.Tip5"),
                L.Get("Dashboard.Tip8")
            };
            
            CurrentTip = tips[RandomNumberGenerator.GetInt32(tips.Count)];
        }
        
        internal static string FormatFileSize(long bytes)
        {
            string[] sizes = { "B", "KB", "MB", "GB", "TB" };
            double len = bytes;
            int order = 0;
            while (len >= 1024 && order < sizes.Length - 1)
            {
                order++;
                len = len / 1024;
            }
            return $"{len:0.##} {sizes[order]}";
        }
    }
    
    public class RecentActivityItem
    {
        public string Time { get; set; } = "";
        public string Description { get; set; } = "";
    }
}
