using GmodAddonManager.Core.Models;
using GmodAddonManager.Core.Services;
using GmodAddonManager.UI.Services;
using GmodAddonManager.UI.Models;
using ReactiveUI;
using System;
using System.IO;
using System.Reactive;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using System.Collections.ObjectModel;
using System.Linq;
using System.Diagnostics;
using System.Collections.Generic;
using System.Globalization;
using Avalonia.Media.Imaging;
using Avalonia.ReactiveUI;
using Avalonia.Threading;

namespace GmodAddonManager.UI.ViewModels;

public sealed record AddonAssetMembership(string AssetId, string Name, AddonState State)
{
    public string StateLabel => L.Get($"AddonState.{State}");
    public string OpenLabel => L.Format("AddonDetails.OpenAsset", Name, StateLabel);
}

public sealed class AddonItemViewModel : ViewModelBase, IDisposable
{
    private readonly WorkshopAddon addon;
    private readonly AddonManager addonManager;
    // private readonly ILogger logger; // Removed logging
    

    private bool isSelected;
    private bool isDetailsLoaded;
    private string? thumbnailPath;
    private long fileSize;
    private DateTime lastModified;
    private string? thumbnailUrl;
    private bool isThumbnailLoading = true;
    private AssetItemViewModel? currentAsset;
    private string? notes;
    private bool isNotesLoaded;
    private bool isFavorite;
    private Bitmap? thumbnailBitmap;
    private ResolvedAddonState? resolvedState;
    private bool? actualEnabled;
    private bool isRuntimeApplyPending;
    private bool isFileSizeCalculated;
    private AddonSortMode sortPresentationMode = AddonSortMode.RecentlySubscribed;
    private readonly SemaphoreSlim detailsLoadGate = new(1, 1);
    private CancellationTokenSource? thumbnailLoadCts;
    private readonly object thumbnailLoadLock = new object();
    private int thumbnailLoadGeneration;
    private string? activeThumbnailLoadUrl;
    private int activeThumbnailLoadGeneration;
    private Task<bool>? activeThumbnailLoadTask;
    private volatile bool disposed;

    private static readonly IReadOnlyDictionary<string, string> TypeKeyMap =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["gamemode"] = "AddonType.Gamemode",
            ["map"] = "AddonType.Map",
            ["weapon"] = "AddonType.Weapon",
            ["vehicle"] = "AddonType.Vehicle",
            ["npc"] = "AddonType.NPC",
            ["tool"] = "AddonType.Tool",
            ["entity"] = "AddonType.Entity",
            ["effects"] = "AddonType.Effects",
            ["model"] = "AddonType.Model",
            ["servercontent"] = "AddonType.ServerContent"
        };

    private static readonly IReadOnlyDictionary<string, string> TagKeyMap =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["build"] = "AddonTag.Build",
            ["cartoon"] = "AddonTag.Cartoon",
            ["comic"] = "AddonTag.Comic",
            ["fun"] = "AddonTag.Fun",
            ["movie"] = "AddonTag.Movie",
            ["realism"] = "AddonTag.Realism",
            ["roleplay"] = "AddonTag.Roleplay",
            ["scenic"] = "AddonTag.Scenic",
            ["water"] = "AddonTag.Water"
        };

    public AddonItemViewModel(
        WorkshopAddon addon,
        AddonManager addonManager,
        object? logger = null) // logger parameter kept for compatibility but not used
    {
        this.addon = addon;
        this.addonManager = addonManager;
        // this.logger = logger; // Removed logging

        // 基本情報の設定
        AddonId = addon.Id;
        title = ResolveDisplayTitle(addon);
        FolderPath = addon.FolderPath;
        
        RefreshFileMetadata(addon);

        // コマンドの初期化
        LoadDetailsCommand = ReactiveCommand.CreateFromTask(LoadDetailsAsync);
        OpenFolderCommand = ReactiveCommand.Create(OpenFolder);
        LoadThumbnailCommand = ReactiveCommand.CreateFromTask(LoadThumbnailAsync);
        OpenWorkshopCommand = ReactiveCommand.Create(OpenWorkshopPage);
        CopyWorkshopUrlCommand = ReactiveCommand.CreateFromTask(CopyWorkshopUrlAsync);
        SaveNotesCommand = ReactiveCommand.Create(SaveNotes);
        ToggleFavoriteCommand = ReactiveCommand.CreateFromTask(
            ToggleFavoriteAsync, outputScheduler: AvaloniaScheduler.Instance);
        
        isFavorite = addon.IsFavorite;

        LocalizationManager.Instance.PropertyChanged += OnLocalizationChanged;
    }

    public event EventHandler? SortSourceChanged;

    public string AddonId { get; }
    public string Title 
    { 
        get => title;
        private set => SetAndRaise(ref title, value);
    }
    private string title = "";

    private static string ResolveDisplayTitle(WorkshopAddon addon)
    {
        return ResolveDisplayTitle(addon.Id, addon.Title);
    }

    private static string ResolveDisplayTitle(string addonId, string? candidateTitle)
    {
        return IsConcreteTitle(candidateTitle)
            ? candidateTitle!.Trim()
            : AddonTitleHelper.BuildPlaceholderTitle(addonId);
    }

    private static bool IsConcreteTitle(string? title)
    {
        return !string.IsNullOrWhiteSpace(title) &&
               !AddonTitleHelper.IsPlaceholderTitle(title) &&
               !IsLoadingTitle(title);
    }

    private static bool IsLoadingTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return false;
        }

        var trimmed = title.Trim();
        return string.Equals(trimmed, L.Get("Common.Loading"), StringComparison.Ordinal) ||
               string.Equals(trimmed, "Loading...", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(trimmed, "読み込み中...", StringComparison.Ordinal);
    }
    
    // タイトルを外部から更新するためのメソッド
    public void UpdateTitle(string? newTitle)
    {
        var previousDisplayTitle = Title;
        var previousSortTitle = addon.Title;

        Title = ResolveDisplayTitle(AddonId, newTitle);
        if (!string.IsNullOrWhiteSpace(newTitle))
        {
            addon.Title = newTitle;
        }

        if (IsConcreteTitle(newTitle))
        {
            addon.NeedsTitleUpdate = false;
        }

        if (!string.Equals(previousDisplayTitle, Title, StringComparison.Ordinal) ||
            !string.Equals(previousSortTitle, addon.Title, StringComparison.Ordinal))
        {
            NotifySortSourceChanged();
        }
    }

    // WorkshopAddonから情報を更新するメソッド
    public void UpdateFromWorkshopAddon(WorkshopAddon workshopAddon)
    {
        var previousThumbnailUrl = addon.ThumbnailUrl;
        var sortSourceChanged =
            !string.Equals(addon.Title, workshopAddon.Title, StringComparison.Ordinal) ||
            addon.Size != workshopAddon.Size ||
            addon.LastUpdated != workshopAddon.LastUpdated ||
            addon.FirstSeenSubscribedAtUtc != workshopAddon.FirstSeenSubscribedAtUtc ||
            addon.WorkshopUpdatedAtUtc != workshopAddon.WorkshopUpdatedAtUtc;

        // タイトルの更新
        if (!string.IsNullOrEmpty(workshopAddon.Title))
        {
            Title = ResolveDisplayTitle(workshopAddon.Id, workshopAddon.Title);
            addon.Title = workshopAddon.Title;
            addon.NeedsTitleUpdate = !IsConcreteTitle(workshopAddon.Title);
        }
        
        // 内部のaddonオブジェクトを更新
        RefreshFileMetadata(workshopAddon);
        addon.LastUpdated = workshopAddon.LastUpdated;
        addon.FirstSeenSubscribedAtUtc = workshopAddon.FirstSeenSubscribedAtUtc;
        addon.WorkshopUpdatedAtUtc = workshopAddon.WorkshopUpdatedAtUtc;
        addon.IsAvailable = workshopAddon.IsAvailable;
        addon.IsDownloadPending = workshopAddon.IsDownloadPending;
        addon.IsEnabled = workshopAddon.IsEnabled;
        IsFavorite = addon.IsFavorite = workshopAddon.IsFavorite;
        addon.IsGmaFile = workshopAddon.IsGmaFile;
        addon.IsLocal = workshopAddon.IsLocal;
        addon.LocalMountPath = workshopAddon.LocalMountPath;
        addon.LocalManagedPath = workshopAddon.LocalManagedPath;
        addon.Description = workshopAddon.Description;
        addon.Author = workshopAddon.Author;
        addon.ThumbnailUrl = workshopAddon.ThumbnailUrl;
        addon.Tags = workshopAddon.Tags;
        FolderPath = workshopAddon.FolderPath;
        if (!string.IsNullOrWhiteSpace(workshopAddon.Type))
        {
            addon.Type = workshopAddon.Type;
        }
        
        // プロパティ変更通知
        this.RaisePropertyChanged(nameof(FileSizeText));
        this.RaisePropertyChanged(nameof(LastModifiedText));
        this.RaisePropertyChanged(nameof(TimeCreatedText));
        this.RaisePropertyChanged(nameof(TimeUpdatedText));
        this.RaisePropertyChanged(nameof(Tags));
        this.RaisePropertyChanged(nameof(Type));
        this.RaisePropertyChanged(nameof(TypeDisplay));
        this.RaisePropertyChanged(nameof(TagsDisplay));
        this.RaisePropertyChanged(nameof(IsAvailable));
        this.RaisePropertyChanged(nameof(IsMissing));
        this.RaisePropertyChanged(nameof(IsLocal));
        this.RaisePropertyChanged(nameof(CardOpacity));

        if (sortSourceChanged)
        {
            NotifySortSourceChanged();
        }
        
        // サムネイルURLが変更された場合は再読み込み
        if (!string.Equals(
                workshopAddon.ThumbnailUrl,
                previousThumbnailUrl,
                StringComparison.Ordinal))
        {
            ThumbnailUrl = workshopAddon.ThumbnailUrl;
            ReleaseThumbnailBitmap();
            _ = LoadThumbnailAsync();
        }
    }

    public void UpdateTagsAndType(string[]? tags, string? type)
    {
        if (tags != null && tags.Length > 0)
        {
            addon.Tags = tags;
            this.RaisePropertyChanged(nameof(Tags));
            this.RaisePropertyChanged(nameof(TagsDisplay));
        }

        if (!string.IsNullOrWhiteSpace(type))
        {
            addon.Type = type;
            this.RaisePropertyChanged(nameof(Type));
            this.RaisePropertyChanged(nameof(TypeDisplay));
        }
    }

    public string? FolderPath { get; private set; }
    
    public bool IsGmaFile => addon.IsGmaFile;
    public bool IsLocal => addon.IsLocal;
    internal WorkshopAddon SortSource => addon;

    public bool IsAvailable => addon.IsAvailable;

    public bool IsMissing =>
        !addon.IsAvailable &&
        !addon.IsDownloadPending &&
        !addon.IsLocal;

    public double CardOpacity => addon.IsLocal || addon.IsAvailable ? 1.0 : 0.55;

    public bool IsSelected
    {
        get => isSelected;
        set
        {
            SetAndRaise(ref isSelected, value);
            this.RaisePropertyChanged(nameof(BorderColor));
        }
    }

    public bool IsDetailsLoaded
    {
        get => isDetailsLoaded;
        private set => SetAndRaise(ref isDetailsLoaded, value);
    }

    public string? ThumbnailPath
    {
        get => thumbnailPath;
        private set => SetAndRaise(ref thumbnailPath, value);
    }

    public long FileSize
    {
        get => fileSize;
        private set => SetAndRaise(ref fileSize, value);
    }

    public DateTime LastModified
    {
        get => lastModified;
        private set => SetAndRaise(ref lastModified, value);
    }

    public string? ThumbnailUrl
    {
        get => thumbnailUrl;
        private set
        {
            SetAndRaise(ref thumbnailUrl, value);
        }
    }
    
    public Bitmap? ThumbnailBitmap
    {
        get => thumbnailBitmap;
        private set
        {
            if (ReferenceEquals(thumbnailBitmap, value))
            {
                return;
            }

            var previous = thumbnailBitmap;
            thumbnailBitmap = value;
            try
            {
                this.RaisePropertyChanged(nameof(ThumbnailBitmap));
            }
            finally
            {
                previous?.Dispose();
            }
        }
    }

    public bool IsThumbnailLoading
    {
        get => isThumbnailLoading;
        private set => SetAndRaise(ref isThumbnailLoading, value);
    }

    public string FileSizeText => isFileSizeCalculated ? FormatFileSize(FileSize) : L.Get("Common.Unknown");
    public string LastModifiedText => LastModified == default
        ? L.Get("Common.Unknown")
        : LastModified.ToString("yyyy/MM/dd HH:mm");

    public string SortValueText
    {
        get
        {
            if (sortPresentationMode == AddonSortMode.RecentlySubscribed)
            {
                var firstSeenUtc = AddonSortService.GetSortTimestampUtc(
                    addon,
                    AddonSortMode.RecentlySubscribed);
                return firstSeenUtc.HasValue
                    ? FormatSortTimestamp(firstSeenUtc.Value)
                    : L.Get("AddonGrid.SubscriptionTimeUnknown");
            }

            if (sortPresentationMode == AddonSortMode.WorkshopUpdated)
            {
                var updatedUtc = AddonSortService.GetSortTimestampUtc(
                    addon,
                    AddonSortMode.WorkshopUpdated);
                return updatedUtc.HasValue
                    ? FormatSortTimestamp(updatedUtc.Value)
                    : L.Get("AddonGrid.WorkshopUpdateTimeUnknown");
            }

            // The title and size are already visible elsewhere on the card.
            // Do not show an unrelated file timestamp as if it were the active key.
            return string.Empty;
        }
    }

    public void SetSortPresentationMode(AddonSortMode mode)
    {
        if (!Enum.IsDefined(mode))
        {
            throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown addon sort mode.");
        }

        if (sortPresentationMode == mode)
        {
            return;
        }

        sortPresentationMode = mode;
        this.RaisePropertyChanged(nameof(SortValueText));
    }

    public ReactiveCommand<Unit, Unit> LoadDetailsCommand { get; }
    public ReactiveCommand<Unit, Unit> OpenFolderCommand { get; }
    public ReactiveCommand<Unit, Unit> LoadThumbnailCommand { get; }
    public ReactiveCommand<Unit, Unit> OpenWorkshopCommand { get; }
    public ReactiveCommand<Unit, Unit> CopyWorkshopUrlCommand { get; }
    public ReactiveCommand<Unit, Unit> SaveNotesCommand { get; }
    public ReactiveCommand<Unit, Unit> ToggleFavoriteCommand { get; }
    
    // Workshop関連プロパティ
    public bool HasWorkshopId => !IsLocal && !string.IsNullOrEmpty(AddonId) && AddonId != "0" && ulong.TryParse(AddonId, out _);
    public string WorkshopUrl => $"https://steamcommunity.com/sharedfiles/filedetails/?id={AddonId}";
    public string? WorkshopId => HasWorkshopId ? AddonId : null;
    
    // 詳細情報プロパティ
    public string? Author => addon.Author;
    public string? Description => addon.Description;
    public string? Type => addon.Type;
    public IReadOnlyList<string>? Tags => addon.Tags;
    public string? TypeDisplay => LocalizeAddonType(Type);
    public IEnumerable<string> TagsDisplay => Tags == null
        ? Array.Empty<string>()
        : Tags.Select(LocalizeAddonTag).ToArray();
    public DateTime? TimeCreated { get; private set; }
    public DateTime? TimeUpdated { get; private set; }
    public string? TimeCreatedText => TimeCreated?.ToString("yyyy/MM/dd HH:mm");
    public string? TimeUpdatedText => TimeUpdated?.ToString("yyyy/MM/dd HH:mm");
    
    // Only the open details panel needs this projection. It must not wait for
    // the background Workshop detail request or omit the currently viewed asset.
    public IReadOnlyList<AddonAssetMembership> AssetMemberships
    {
        get
        {
            if (IsLocal) return Array.Empty<AddonAssetMembership>();

            return addonManager.GetConfiguration().Assets
                .Where(asset => asset.Id == SystemAssetDefinitions.SubscribeId
                    ? resolvedState?.IsSubscribed == true
                    : (!asset.IsSystem || asset.Id == SystemAssetDefinitions.GmodDisabledId) &&
                      asset.Addons.Contains(AddonId))
                .OrderBy(asset => asset.State == AddonState.Excluded ? 0 :
                                  asset.State == AddonState.Enabled ? 1 : 2)
                .Select(asset => new AddonAssetMembership(
                    asset.Id,
                    asset.Id == SystemAssetDefinitions.SubscribeId ? L.Get("Asset.SubscribeAsset") : asset.Name,
                    asset.State))
                .ToArray();
        }
    }
    
    // 技術情報
    public ObservableCollection<string> FileList { get; } = new();
    public ObservableCollection<FileTreeNode> FileTree { get; } = new();
    public string StateText
    {
        get => ActualStateText;
    }
    public string IsGmaFileText => IsGmaFile ? L.Get("Common.Yes") : L.Get("Common.No");
    
    // メモ
    public string? Notes
    {
        get => notes;
        set => SetAndRaise(ref notes, value);
    }
    
    // お気に入り
    public bool IsFavorite
    {
        get => isFavorite;
        private set => SetAndRaise(ref isFavorite, value);
    }
    
    // 現在のアセットを設定
    public void SetCurrentAsset(AssetItemViewModel? asset)
    {
        currentAsset = asset;

        this.RaisePropertyChanged(nameof(AssetContextNoticeText));
        this.RaisePropertyChanged(nameof(HasAssetContextNotice));
        this.RaisePropertyChanged(nameof(RuntimeStateTooltip));
    }
    
    // アドオンの状態を更新
    public void UpdateAddonState()
    {
        RefreshRuntimeState(
            addonManager.GetResolvedAddonState(AddonId),
            addonManager.GetActualAddonEnabledState(AddonId),
            false);
    }

    public void RefreshRuntimeState(
        ResolvedAddonState? state,
        bool? actualState,
        bool hasQueuedRuntimeApply)
    {
        resolvedState = IsLocal ? null : state;
        actualEnabled = IsLocal ? addon.IsEnabled : actualState;
        isRuntimeApplyPending =
            !IsLocal &&
            hasQueuedRuntimeApply &&
            state?.IsRuntimeTarget == true &&
            (!actualState.HasValue || actualState.Value != state.DesiredEnabled);

        this.RaisePropertyChanged(nameof(BorderColor));
        this.RaisePropertyChanged(nameof(IsExcludedAnywhere));
        this.RaisePropertyChanged(nameof(StateText));
        this.RaisePropertyChanged(nameof(ActualStateText));
        this.RaisePropertyChanged(nameof(ActualStateBadgeText));
        this.RaisePropertyChanged(nameof(DesiredStateText));
        this.RaisePropertyChanged(nameof(StateReasonText));
        this.RaisePropertyChanged(nameof(RuntimeStateTooltip));
        this.RaisePropertyChanged(nameof(AssetContextNoticeText));
        this.RaisePropertyChanged(nameof(HasAssetContextNotice));
        this.RaisePropertyChanged(nameof(PendingStateText));
        this.RaisePropertyChanged(nameof(ActualStateBadgeBackground));
        this.RaisePropertyChanged(nameof(CardOpacity));
        this.RaisePropertyChanged(nameof(DisplayAddonState));
        this.RaisePropertyChanged(nameof(IsDisplayOff));
        this.RaisePropertyChanged(nameof(ActualEnabled));
        this.RaisePropertyChanged(nameof(DesiredEnabled));
        this.RaisePropertyChanged(nameof(ResolvedState));
        this.RaisePropertyChanged(nameof(AssetMemberships));
        this.RaisePropertyChanged(nameof(IsRuntimeApplyPending));
    }

    private void OnLocalizationChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LocalizationManager.CurrentLanguage) || string.IsNullOrEmpty(e.PropertyName))
        {
            this.RaisePropertyChanged(nameof(StateText));
            this.RaisePropertyChanged(nameof(ActualStateText));
            this.RaisePropertyChanged(nameof(ActualStateBadgeText));
            this.RaisePropertyChanged(nameof(DesiredStateText));
            this.RaisePropertyChanged(nameof(StateReasonText));
            this.RaisePropertyChanged(nameof(AssetMemberships));
            this.RaisePropertyChanged(nameof(RuntimeStateTooltip));
            this.RaisePropertyChanged(nameof(AssetContextNoticeText));
            this.RaisePropertyChanged(nameof(HasAssetContextNotice));
            this.RaisePropertyChanged(nameof(PendingStateText));
            this.RaisePropertyChanged(nameof(TypeDisplay));
            this.RaisePropertyChanged(nameof(TagsDisplay));
            this.RaisePropertyChanged(nameof(SortValueText));
            this.RaisePropertyChanged(nameof(FileSizeText));
            this.RaisePropertyChanged(nameof(LastModifiedText));
            this.RaisePropertyChanged(nameof(IsGmaFileText));

            if (addon.NeedsTitleUpdate || AddonTitleHelper.IsPlaceholderTitle(Title) || IsLoadingTitle(Title))
            {
                Title = ResolveDisplayTitle(addon);
            }
        }
    }

    private static string LocalizeAddonType(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var normalized = NormalizeToken(value);
        if (TypeKeyMap.TryGetValue(normalized, out var key))
        {
            var localized = L.Get(key);
            return localized == key ? value : localized;
        }

        return value;
    }

    private static string LocalizeAddonTag(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var normalized = NormalizeToken(value);
        if (TagKeyMap.TryGetValue(normalized, out var key))
        {
            var localized = L.Get(key);
            return localized == key ? value : localized;
        }

        return value;
    }

    private static string NormalizeToken(string value)
    {
        var trimmed = value.Trim();
        if (trimmed.Length == 0)
        {
            return string.Empty;
        }

        var buffer = new char[trimmed.Length];
        var length = 0;
        foreach (var ch in trimmed)
        {
            if (char.IsWhiteSpace(ch) || ch == '_' || ch == '-' || ch == '/')
            {
                continue;
            }

            buffer[length++] = char.ToLowerInvariant(ch);
        }

        return length == buffer.Length
            ? new string(buffer)
            : new string(buffer, 0, length);
    }
    
    // 枠線の色を決定
    public string BorderColor
    {
        get
        {
            // 選択されている場合は青色
            if (IsSelected)
            {
                return "#4A90E2"; // アクセントカラー（青）
            }
            
            if (actualEnabled == false &&
                resolvedState?.Reason == AddonStateResolutionReason.Excluded)
            {
                return "#F44336"; // 赤
            }
            
            if (actualEnabled == false)
            {
                return "#FF9800"; // オレンジ
            }
            
            return "#303030"; // デフォルトはダークグレー
        }
    }
    
    // どこかのアセットで除外されているかチェック
    public bool IsExcludedAnywhere
    {
        get => resolvedState?.Reason == AddonStateResolutionReason.Excluded;
    }

    public ResolvedAddonState? ResolvedState => resolvedState;

    public bool? ActualEnabled => actualEnabled;

    public bool DesiredEnabled => resolvedState?.DesiredEnabled == true;

    public bool IsRuntimeApplyPending => isRuntimeApplyPending;

    public string ActualStateText => actualEnabled switch
    {
        true => LocalizeState(AddonState.Enabled),
        false => LocalizeState(AddonState.Disabled),
        _ => L.Get("Common.Unknown")
    };

    /// <summary>
    /// The card badge is deliberately explicit about its authority. It shows
    /// GMod's current mount state, not the state of the Asset currently used to
    /// filter the grid.
    /// </summary>
    public string ActualStateBadgeText =>
        L.Format("AddonGrid.GmodActualStateBadge", ActualStateText);

    public string RuntimeStateTooltip => L.Format(
        "AddonGrid.RuntimeStateTooltip",
        ActualStateText,
        DesiredStateText,
        StateReasonText);

    public string AssetContextNoticeText
    {
        get
        {
            if (IsLocal || currentAsset == null || resolvedState == null)
            {
                return string.Empty;
            }

            if (isRuntimeApplyPending)
            {
                return L.Get("AddonGrid.RuntimeStatePendingShort");
            }

            if (!currentAsset.IsSubscribeAsset &&
                currentAsset.IsDisabledState &&
                actualEnabled == true &&
                resolvedState.DesiredEnabled)
            {
                return L.Get("AddonGrid.EnabledByOtherAsset");
            }

            if (currentAsset.IsEnabledState &&
                actualEnabled == false &&
                resolvedState.Reason == AddonStateResolutionReason.Excluded)
            {
                return L.Get("AddonGrid.ExclusionOverridesAsset");
            }

            return string.Empty;
        }
    }

    public bool HasAssetContextNotice =>
        !string.IsNullOrWhiteSpace(AssetContextNoticeText);

    public string ActualStateBadgeBackground => actualEnabled switch
    {
        true => "#2E7D32",
        false when resolvedState?.Reason == AddonStateResolutionReason.Excluded => "#C62828",
        false => "#EF6C00",
        _ => "#455A64"
    };

    public string DesiredStateText
    {
        get
        {
            if (IsLocal)
            {
                return L.Get("AddonGrid.LocalManagedByGmod");
            }

            if (resolvedState == null || !resolvedState.IsRuntimeTarget)
            {
                return L.Get("Common.Unknown");
            }

            return LocalizeState(
                resolvedState.Reason == AddonStateResolutionReason.Excluded
                    ? AddonState.Excluded
                    : resolvedState.DesiredEnabled
                        ? AddonState.Enabled
                        : AddonState.Disabled);
        }
    }

    public string StateReasonText
    {
        get
        {
            if (IsLocal)
            {
                return L.Get("AddonGrid.LocalReadOnlyReason");
            }

            if (resolvedState == null)
            {
                return L.Get("Common.Unknown");
            }

            var japanese = LocalizationManager.Instance.CurrentLanguage
                .StartsWith("ja", StringComparison.OrdinalIgnoreCase);
            return resolvedState.Reason switch
            {
                AddonStateResolutionReason.NotSubscribed =>
                    japanese ? "Steamで購読されていません" : "Not subscribed on Steam",
                AddonStateResolutionReason.Excluded when
                    resolvedState.ExcludedByAssets.Any(source =>
                        source.AssetId == SystemAssetDefinitions.SubscribeId) =>
                    FormatSourceReason(
                        japanese ? "すべて除外" : "All subscribed addons excluded",
                        resolvedState.ExcludedByAssets),
                AddonStateResolutionReason.Excluded =>
                    FormatSourceReason(
                        L.Get("AddonGrid.ExclusionOverridesAsset"),
                        resolvedState.ExcludedByAssets),
                AddonStateResolutionReason.Enabled when
                    resolvedState.EnabledBySubscribe &&
                    resolvedState.EnabledByAssets.Count == 0 =>
                    japanese ? "Subscribeが有効" : "Enabled by Subscribe",
                AddonStateResolutionReason.Enabled when resolvedState.EnabledBySubscribe =>
                    FormatSourceReason(
                        japanese
                            ? "Subscribeとアセットが有効"
                            : resolvedState.EnabledByAssets.Count == 1
                                ? "Enabled by Subscribe and asset"
                                : "Enabled by Subscribe and assets",
                        resolvedState.EnabledByAssets),
                AddonStateResolutionReason.Enabled =>
                    FormatSourceReason(
                        japanese
                            ? "アセットが有効"
                            : resolvedState.EnabledByAssets.Count == 1
                                ? "Enabled by asset"
                                : "Enabled by assets",
                        resolvedState.EnabledByAssets),
                _ => japanese ? "有効な構成がありません" : "No enabled source"
            };
        }
    }

    public string PendingStateText
    {
        get
        {
            if (!isRuntimeApplyPending)
            {
                return string.Empty;
            }

            return LocalizationManager.Instance.CurrentLanguage
                .StartsWith("ja", StringComparison.OrdinalIgnoreCase)
                ? "GMod終了後に反映"
                : "Applies after GMod exits";
        }
    }

    public AddonState? DisplayAddonState => actualEnabled switch
    {
        true => AddonState.Enabled,
        false => AddonState.Disabled,
        _ => null
    };

    public bool IsDisplayOff => actualEnabled == false;

    private static string LocalizeState(AddonState state)
    {
        var stateKey = $"AddonState.{state}";
        var localized = L.Get(stateKey);
        return localized == stateKey ? state.ToString() : localized;
    }

    private static string FormatSourceReason(
        string prefix,
        IReadOnlyList<ResolvedAddonStateSource> sources)
    {
        var names = sources
            .Select(source => source.AssetName)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        return names.Length == 0
            ? prefix
            : $"{prefix}: {string.Join(", ", names)}";
    }

    public Task LoadDetailsBackgroundAsync()
    {
        return LoadDetailsAsyncInternal(false);
    }

    private Task LoadDetailsAsync()
    {
        return LoadDetailsAsyncInternal(true);
    }

    private async Task LoadDetailsAsyncInternal(bool treatAsHot)
    {
        await detailsLoadGate.WaitAsync();
        try
        {
            if (disposed || IsDetailsLoaded)
            {
                return;
            }

            if (!isNotesLoaded)
            {
                LoadNotes();
            }

            if (!isFileSizeCalculated)
            {
                CalculateFileSize();
                this.RaisePropertyChanged(nameof(FileSizeText));
            }

            // GMAファイルから詳細情報を読み込み
            if (FolderPath != null)
            {
                var details = await addonManager.ScanAddonAsync(FolderPath);
                if (disposed)
                {
                    return;
                }

                if (details != null)
                {
                    if (!string.IsNullOrWhiteSpace(details.Title))
                    {
                        UpdateTitle(details.Title);
                    }
                    addon.Author = details.Author;
                    addon.Description = details.Description;
                    addon.Type = details.Type;
                    addon.Tags = details.Tags;
                    this.RaisePropertyChanged(nameof(Type));
                    this.RaisePropertyChanged(nameof(Tags));
                    this.RaisePropertyChanged(nameof(TypeDisplay));
                    this.RaisePropertyChanged(nameof(TagsDisplay));

            // タイトルがまだWorkshop形式の場合、HybridWorkshopServiceから取得を試みる
                    var thumbnailFile = Path.Combine(FolderPath, "addon.jpg");
                    if (File.Exists(thumbnailFile))
                    {
                        ThumbnailPath = thumbnailFile;
                    }
                }
            }
            
            // logger.LogError($"Failed to load addon details for {AddonId}", ex); // Removed logging
            if (HasWorkshopId &&
                (addon.NeedsTitleUpdate || AddonTitleHelper.IsPlaceholderTitle(Title)) &&
                ViewModelLocator.HybridWorkshopService != null)
            {
                try
                {
                    var workshopDetails = await ViewModelLocator.HybridWorkshopService.GetWorkshopDetailsAsync(AddonId, treatAsHot);
                    if (disposed)
                    {
                        return;
                    }

                    if (workshopDetails != null && !string.IsNullOrWhiteSpace(workshopDetails.Title))
                    {
                        UpdateTitle(workshopDetails.Title);
                        if (!string.IsNullOrWhiteSpace(workshopDetails.Description))
                        {
                            addon.Description = workshopDetails.Description;
                        }
                        if ((addon.Tags == null || addon.Tags.Length == 0) &&
                            workshopDetails.Tags != null && workshopDetails.Tags.Length > 0)
                        {
                            addon.Tags = workshopDetails.Tags;
                            this.RaisePropertyChanged(nameof(Tags));
                            this.RaisePropertyChanged(nameof(TagsDisplay));
                        }
            // Workshop情報を取得
                    }
                }
                catch (Exception ex)
                {
                    SafeFileLogger.TryLogException($"AddonItemViewModel.LoadDetailsAsyncInternal.WorkshopTitleFetch(AddonId={AddonId})", ex);
                }
            }

            // private readonly ILogger logger; // Removed logging
            if (HasWorkshopId)
            {
                await LoadWorkshopDetailsAsync(treatAsHot);
                if (disposed)
                {
                    return;
                }
            }
            
            // private readonly ILogger logger; // Removed logging
            LoadFileTree();
            
            IsDetailsLoaded = true;
            // logger.LogDebug($"Loaded details for addon {AddonId}"); // Removed logging
        }
        catch (Exception ex)
        {
            SafeFileLogger.TryLogException($"AddonItemViewModel.LoadDetailsAsyncInternal(AddonId={AddonId})", ex);
        }
        finally
        {
            detailsLoadGate.Release();
        }
    }
    
    private async Task LoadWorkshopDetailsAsync(bool treatAsHot)
    {
        try
        {
            if (!HasWorkshopId)
            {
                return;
            }

            var workshopService = addonManager.GetSteamWorkshopService();
            var details = await workshopService.GetWorkshopDetailsAsync(AddonId, treatAsHot);
            if (disposed)
            {
                return;
            }

            if (details != null)
            {
                TimeCreated = GetWorkshopDateUtc(details.TimeCreated);
                TimeUpdated = GetWorkshopDateUtc(details.TimeUpdated);
                if (TimeUpdated is { } updatedAtUtc && addon.WorkshopUpdatedAtUtc != updatedAtUtc)
                {
                    addon.WorkshopUpdatedAtUtc = updatedAtUtc;
                    NotifySortSourceChanged();
                }
                this.RaisePropertyChanged(nameof(TimeCreated));
                this.RaisePropertyChanged(nameof(TimeUpdated));
                this.RaisePropertyChanged(nameof(TimeCreatedText));
                this.RaisePropertyChanged(nameof(TimeUpdatedText));
            }
        }
        catch (Exception ex)
        {
            SafeFileLogger.TryLogException($"AddonItemViewModel.LoadWorkshopDetailsAsync(AddonId={AddonId})", ex);
        }
    }
    
    private static DateTime? GetWorkshopDateUtc(long timestamp) =>
        timestamp > 0 && timestamp <= DateTimeOffset.MaxValue.ToUnixTimeSeconds()
            ? DateTimeOffset.FromUnixTimeSeconds(timestamp).UtcDateTime
            : null;

    private void LoadFileTree()
    {
        try
        {
            FileTree.Clear();
            
            if (Directory.Exists(FolderPath))
            {
                var dirInfo = new DirectoryInfo(FolderPath);
                var rootNode = CreateFileTreeNode(dirInfo, dirInfo.FullName.Length + 1);
                
            // ファイルツリーの取得に失敗
                foreach (var child in rootNode.Children)
                {
                    FileTree.Add(child);
                }
            }
        }
        catch (Exception ex)
        {
            SafeFileLogger.TryLogException($"AddonItemViewModel.LoadFileTree(AddonId={AddonId})", ex);
        }
    }
    
    private FileTreeNode CreateFileTreeNode(DirectoryInfo directory, int basePathLength, int depth = 0)
    {
        var node = new FileTreeNode
        {
            Name = directory.Name,
            FullPath = directory.FullName,
            IsDirectory = true
        };
        
            // アクセスエラーは無視
        if (depth >= 3)
        {
            node.Name += " ...";
            return node;
        }
        
        try
        {
            // サブディレクトリ
            foreach (var subDir in directory.GetDirectories().OrderBy(d => d.Name))
            {
                node.Children.Add(CreateFileTreeNode(subDir, basePathLength, depth + 1));
            }
            
            // ファイル（最大20ファイル）
            var allFiles = directory.GetFiles();
            var files = allFiles.OrderBy(f => f.Name).Take(20).ToList();
            foreach (var file in files)
            {
                node.Children.Add(new FileTreeNode
                {
                    Name = file.Name,
                    FullPath = file.FullName,
                    IsDirectory = false,
                    Size = file.Length
                });
            }
            
            if (allFiles.Length > 20)
            {
                node.Children.Add(new FileTreeNode
                {
                    Name = "... and more files",
                    IsDirectory = false
                });
            }
        }
        catch (UnauthorizedAccessException)
        {
            // Ignore access-denied nodes and continue building the tree.
        }
        catch (PathTooLongException)
        {
            // Ignore too-long paths in the preview tree.
        }
        catch (IOException)
        {
            // Ignore transient filesystem errors in the preview tree.
        }
        catch (Exception ex)
        {
            SafeFileLogger.TryLogException($"AddonItemViewModel.CreateFileTreeNode(AddonId={AddonId},Path={directory.FullName})", ex);
        }
        
        return node;
    }
    
    private void RefreshFileMetadata(WorkshopAddon current)
    {
        var size = current.Size;
        isFileSizeCalculated = size > 0;
        LastModified = default;
        if (!string.IsNullOrWhiteSpace(current.FolderPath))
        {
            try
            {
                var file = new FileInfo(current.FolderPath);
                if (file.Exists)
                {
                    LastModified = file.LastWriteTime;
                    if (!isFileSizeCalculated)
                    {
                        size = file.Length;
                        isFileSizeCalculated = true;
                    }
                }
                else
                {
                    var directory = new DirectoryInfo(current.FolderPath);
                    if (directory.Exists) LastModified = directory.LastWriteTime;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                SafeFileLogger.TryLogException($"AddonItemViewModel.RefreshFileMetadata(AddonId={AddonId})", ex);
            }
        }
        addon.Size = size;
        FileSize = size;
    }

    private void CalculateFileSize()
    {
        if (isFileSizeCalculated || string.IsNullOrWhiteSpace(FolderPath))
        {
            return;
        }

        try
        {
            if (File.Exists(FolderPath))
            {
                FileSize = new FileInfo(FolderPath).Length;
            }
            else if (Directory.Exists(FolderPath))
            {
                FileSize = new DirectoryInfo(FolderPath)
                    .EnumerateFiles("*", SearchOption.AllDirectories)
                    .Sum(file => file.Length);
            }
            else
            {
                return;
            }
            isFileSizeCalculated = true;
            CommitCalculatedFileSize();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SafeFileLogger.TryLogException($"AddonItemViewModel.CalculateFileSize(AddonId={AddonId})", ex);
        }
    }

    private void CommitCalculatedFileSize()
    {
        if (addon.Size == FileSize)
        {
            return;
        }

        addon.Size = FileSize;
        NotifySortSourceChanged();
    }

    private void OpenFolder()
    {
        try
        {
            if (FolderPath != null && Directory.Exists(FolderPath))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = FolderPath,
                    UseShellExecute = true
                });
            }
        }
        catch (Exception ex)
        {
            SafeFileLogger.TryLogException($"AddonItemViewModel.OpenFolder(AddonId={AddonId})", ex);
        }
    }

    private static string FormatFileSize(long bytes)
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

    private static string FormatSortTimestamp(DateTime timestampUtc)
    {
        return timestampUtc.ToLocalTime().ToString(
            "yyyy/MM/dd HH:mm:ss",
            CultureInfo.InvariantCulture);
    }

    private void NotifySortSourceChanged()
    {
        this.RaisePropertyChanged(nameof(SortValueText));
        SortSourceChanged?.Invoke(this, EventArgs.Empty);
    }

    internal Task LoadThumbnailAsync(
        bool allowRemote,
        CancellationToken cancellationToken = default)
    {
        return LoadThumbnailInternalAsync(allowRemote, cancellationToken);
    }

    private Task LoadThumbnailAsync()
    {
        return LoadThumbnailInternalAsync(
            allowRemote: true,
            CancellationToken.None);
    }

    private async Task LoadThumbnailInternalAsync(
        bool allowRemote,
        CancellationToken cancellationToken)
    {
        if (disposed)
        {
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (!IsThumbnailLoading && ThumbnailBitmap != null)
        {
            return;
        }

        IsThumbnailLoading = true;

        try
        {
            var startGeneration = Volatile.Read(ref thumbnailLoadGeneration);
            await LoadThumbnailUrlAsync(allowRemote, startGeneration, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            if (!disposed)
            {
                // A newer realized range or a recycled card owns the next load.
                IsThumbnailLoading = true;
            }
        }
    }
    
    private async Task LoadThumbnailUrlAsync(
        bool allowRemote,
        int startGeneration,
        CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!string.IsNullOrWhiteSpace(ThumbnailPath) && File.Exists(ThumbnailPath))
            {
                var applied = await SetThumbnailSourceAsync(
                    new Uri(ThumbnailPath).AbsoluteUri,
                    cancellationToken);
                if (applied)
                {
                    IsThumbnailLoading = false;
                }
                return;
            }

            // 画像なし
            if (!string.IsNullOrEmpty(FolderPath))
            {
                try
                {
                    var jpgPath = Path.Combine(FolderPath, "addon.jpg");
                    if (File.Exists(jpgPath))
                    {
                        // file://スキームで設定（gmpublisherと同じ）
                        var applied = await SetThumbnailSourceAsync(
                            new Uri(jpgPath).AbsoluteUri,
                            cancellationToken);
                        if (applied)
                        {
                            IsThumbnailLoading = false;
                        }
                        return;
                    }
                    
                    // addon.pngもチェック
                    var pngPath = Path.Combine(FolderPath, "addon.png");
                    if (File.Exists(pngPath))
                    {
                        var applied = await SetThumbnailSourceAsync(
                            new Uri(pngPath).AbsoluteUri,
                            cancellationToken);
                        if (applied)
                        {
                            IsThumbnailLoading = false;
                        }
                        return;
                    }
                }
                catch (Exception)
                {
                    // Fallback to other thumbnail sources.
                }
            }

            // private readonly ILogger logger; // Removed logging
            if (HasWorkshopId)
            {
                try
                {
                    var iconResolver = addonManager.GetWorkshopIconResolver();
                    if (iconResolver != null && ulong.TryParse(AddonId, out var workshopId))
                    {
                        var iconPath = await iconResolver.GetIconAsync(workshopId);
                        cancellationToken.ThrowIfCancellationRequested();
                        if (disposed || Volatile.Read(ref thumbnailLoadGeneration) != startGeneration)
                        {
                            return;
                        }
                        if (!string.IsNullOrWhiteSpace(iconPath) && File.Exists(iconPath))
                        {
                            var applied = await SetThumbnailSourceAsync(
                                new Uri(iconPath).AbsoluteUri,
                                cancellationToken);
                            if (applied)
                            {
                                IsThumbnailLoading = false;
                            }
                            return;
                        }
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception)
                {
                    // Fallback to remote metadata.
                }
            }

            if (!allowRemote)
            {
                if (Volatile.Read(ref thumbnailLoadGeneration) == startGeneration)
                {
                    IsThumbnailLoading = false;
                }
                return;
            }

            if (!string.IsNullOrWhiteSpace(addon.ThumbnailUrl))
            {
                var applied = await SetThumbnailSourceAsync(
                    addon.ThumbnailUrl,
                    cancellationToken);
                if (applied)
                {
                    IsThumbnailLoading = false;
                }
                return;
            }
            
            // 2. WorkshopからプレビューURLを取得（Steamworks SDK優先）
            if (HasWorkshopId)
            {
                try
                {
                    var hybridService = ViewModelLocator.HybridWorkshopService;
                    if (hybridService != null)
                    {
                        
                        var details = await hybridService.GetWorkshopDetailsAsync(AddonId);
                        cancellationToken.ThrowIfCancellationRequested();
                        if (disposed || Volatile.Read(ref thumbnailLoadGeneration) != startGeneration)
                        {
                            return;
                        }
                        if (details != null)
                        {
                            if (!string.IsNullOrEmpty(details.PreviewUrl))
                            {
                                // CDN直リンクを設定（gmpublisherと同じ）
                                var applied = await SetThumbnailSourceAsync(
                                    details.PreviewUrl,
                                    cancellationToken);
                                if (applied)
                                {
                                    IsThumbnailLoading = false;
                                }
                                return;
                            }
                        }
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception)
                {
                    // Fallback to no thumbnail.
                }
            }
            
            // 画像なし
            await SetThumbnailSourceAsync(null, cancellationToken);
            if (Volatile.Read(ref thumbnailLoadGeneration) == startGeneration)
            {
                IsThumbnailLoading = false;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            SafeFileLogger.TryLogException("AddonItemViewModel.LoadThumbnailUrlAsync", ex);
            // エラー時は画像なし
            await SetThumbnailSourceAsync(null, CancellationToken.None);
            if (Volatile.Read(ref thumbnailLoadGeneration) == startGeneration)
            {
                IsThumbnailLoading = false;
            }
        }
    }

    private async Task<bool> SetThumbnailSourceAsync(
        string? source,
        CancellationToken cancellationToken)
    {
        ThumbnailUrl = source;
        if (string.IsNullOrWhiteSpace(source))
        {
            CancelThumbnailLoad();
            return true;
        }

        return await LoadBitmapFromUrlAsync(source, cancellationToken);
    }

    public bool MatchesFilter(string filter)
    {
        if (string.IsNullOrWhiteSpace(filter)) return true;

        // タイトルが"Loading..."の場合は、元のアドオンタイトルも検索対象にする
        bool titleMatches = Title.Contains(filter, StringComparison.OrdinalIgnoreCase);
        if (!titleMatches && addon.Title != null && addon.Title != Title)
        {
            titleMatches = addon.Title.Contains(filter, StringComparison.OrdinalIgnoreCase);
        }

        return titleMatches ||
               AddonId.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
               (addon.Author?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false) ||
               (addon.Description?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false);
    }
    
    private void OpenWorkshopPage()
    {
        try
        {
            if (HasWorkshopId)
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = WorkshopUrl,
                    UseShellExecute = true
                });
            }
        }
        catch (Exception ex)
        {
            SafeFileLogger.TryLogException($"AddonItemViewModel.OpenWorkshopPage(AddonId={AddonId})", ex);
        }
    }
    
    private async Task CopyWorkshopUrlAsync()
    {
        try
        {
            if (HasWorkshopId && Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
            {
                var clipboard = desktop.MainWindow?.Clipboard;
                if (clipboard != null)
                {
                    await clipboard.SetTextAsync(WorkshopUrl);
                }
                
                var errorHandler = ViewModelLocator.ErrorHandler as UIErrorHandler;
                errorHandler?.HandleInfo(L.Get("AddonDetails.UrlCopied"), "AddonDetails");
            }
        }
        catch (Exception ex)
        {
            SafeFileLogger.TryLogException($"AddonItemViewModel.CopyWorkshopUrlAsync(AddonId={AddonId})", ex);
        }
    }
    
    
    private void LoadNotes()
    {
        if (isNotesLoaded)
        {
            return;
        }

        isNotesLoaded = true;

        try
        {
            var notesDir = Path.Combine(
                addonManager.GetManagerPath(),
                "notes"
            );
            
            if (!Directory.Exists(notesDir))
                Directory.CreateDirectory(notesDir);
            
            var notesFile = Path.Combine(notesDir, $"{AddonId}.txt");
            if (File.Exists(notesFile))
            {
                Notes = File.ReadAllText(notesFile);
            }
        }
        catch (Exception ex)
        {
            SafeFileLogger.TryLogException($"AddonItemViewModel.LoadNotes(AddonId={AddonId})", ex);
        }
    }
    
    private void SaveNotes()
    {
        try
        {
            var notesDir = Path.Combine(
                addonManager.GetManagerPath(),
                "notes"
            );
            
            if (!Directory.Exists(notesDir))
                Directory.CreateDirectory(notesDir);
            
            var notesFile = Path.Combine(notesDir, $"{AddonId}.txt");
            
            if (string.IsNullOrWhiteSpace(Notes))
            {
                if (File.Exists(notesFile))
                    File.Delete(notesFile);
            }
            else
            {
                File.WriteAllText(notesFile, Notes);
            }
            
            var errorHandler = ViewModelLocator.ErrorHandler as UIErrorHandler;
            errorHandler?.HandleInfo(L.Get("AddonDetails.NotesSaved"), "AddonDetails");
        }
        catch (Exception ex)
        {
            SafeFileLogger.TryLogException($"AddonItemViewModel.SaveNotes(AddonId={AddonId})", ex);
        }
    }
    
    private async Task ToggleFavoriteAsync()
    {
        var previousFavorite = IsFavorite;
        // Retained missing references can be copies, not the object serialized to config.json.
        addonManager.GetConfiguration().AddonMetadata.TryGetValue(AddonId, out var metadata);
        var previousSavedFavorite = metadata?.IsFavorite ?? previousFavorite;

        try
        {
            IsFavorite = !previousFavorite;
            if (metadata == null)
            {
                throw new InvalidOperationException("Cannot save a favorite without addon metadata.");
            }

            metadata.IsFavorite = addon.IsFavorite = IsFavorite;
            await addonManager.SaveConfigurationImmediatelyAsync();
        }
        catch (Exception ex)
        {
            // Persistence errors are already reported by AddonManager. Only the
            // missing-metadata failure originates here, before any save attempt.
            IsFavorite = previousFavorite;
            addon.IsFavorite = previousFavorite;
            if (metadata != null)
            {
                metadata.IsFavorite = previousSavedFavorite;
            }
            else
            {
                (ViewModelLocator.ErrorHandler as UIErrorHandler)?.HandleError(ex, "AddonItemViewModel.ToggleFavoriteAsync");
            }

            SafeFileLogger.TryLogException($"AddonItemViewModel.ToggleFavoriteAsync(AddonId={AddonId})", ex);
            return;
        }

        (ViewModelLocator.ErrorHandler as UIErrorHandler)?.HandleInfo(
            L.Get(IsFavorite ? "AddonDetails.AddedToFavorites" : "AddonDetails.RemovedFromFavorites"),
            "AddonDetails");
    }
    
    private async Task<bool> LoadBitmapFromUrlAsync(
        string url,
        CancellationToken cancellationToken)
    {
        for (var joinAttempt = 0; joinAttempt < 2; joinAttempt++)
        {
        Task<bool>? existingTask = null;
        int existingGeneration = 0;
        TaskCompletionSource<bool>? ownLoadCompletion = null;
        int loadGeneration = 0;
        CancellationTokenSource? loadCts = null;

        lock (thumbnailLoadLock)
        {
            if (disposed)
            {
                return false;
            }

            // If an identical URL decode is already in flight for the current generation,
            // join it instead of canceling and restarting the same decode.
            if (activeThumbnailLoadTask != null &&
                !activeThumbnailLoadTask.IsCompleted &&
                string.Equals(activeThumbnailLoadUrl, url, StringComparison.Ordinal) &&
                activeThumbnailLoadGeneration == Volatile.Read(ref thumbnailLoadGeneration))
            {
                existingTask = activeThumbnailLoadTask;
                existingGeneration = activeThumbnailLoadGeneration;
            }
            else
            {
                loadGeneration = Interlocked.Increment(ref thumbnailLoadGeneration);
                loadCts = new CancellationTokenSource();
                ownLoadCompletion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                activeThumbnailLoadUrl = url;
                activeThumbnailLoadGeneration = loadGeneration;
                activeThumbnailLoadTask = ownLoadCompletion.Task;
            }
        }

        if (existingTask != null)
        {
            var joinedApplied = await existingTask.WaitAsync(cancellationToken);
            if (disposed || existingGeneration != Volatile.Read(ref thumbnailLoadGeneration))
            {
                return false;
            }

            if (joinedApplied)
            {
                return true;
            }

            // The joined leader was canceled or failed without superseding the generation.
            // Retry once on this non-canceled caller so the card does not remain blank.
            if (!cancellationToken.IsCancellationRequested && joinAttempt == 0)
            {
                continue;
            }

            return false;
        }

        var previousLoad = Interlocked.Exchange(ref thumbnailLoadCts, loadCts!);
        CancelAndDispose(previousLoad);

        using var callerRegistration = cancellationToken.Register(static state =>
        {
            try
            {
                ((CancellationTokenSource)state!).Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }, loadCts);

        var loadToken = loadCts!.Token;
        var applied = false;

        try
        {
            if (disposed)
            {
                return false;
            }

            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                if (Path.IsPathRooted(url))
                {
                    uri = new Uri(Path.GetFullPath(url));
                }
                else
                {
                    return false;
                }
            }

            var bitmap = await RemoteImageLoader.LoadFromUrlAsync(uri, loadToken);
            if (bitmap != null)
            {
                if (disposed ||
                    loadGeneration != Volatile.Read(ref thumbnailLoadGeneration))
                {
                    bitmap.Dispose();
                    return false;
                }

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (disposed ||
                        loadGeneration != Volatile.Read(ref thumbnailLoadGeneration))
                    {
                        bitmap.Dispose();
                        return;
                    }

                    ThumbnailBitmap = bitmap;
                    applied = true;
                });
            }
            else
            {
                applied = !disposed && loadGeneration == Volatile.Read(ref thumbnailLoadGeneration);
            }

            return applied;
        }
        catch (OperationCanceledException) when (loadToken.IsCancellationRequested)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            return false;
        }
        catch (Exception ex)
        {
            SafeFileLogger.TryLogException($"AddonItemViewModel.LoadBitmapFromUrlAsync(AddonId={AddonId})", ex);
            return false;
        }
        finally
        {
            lock (thumbnailLoadLock)
            {
                if (activeThumbnailLoadGeneration == loadGeneration)
                {
                    activeThumbnailLoadTask = null;
                    activeThumbnailLoadUrl = null;
                    activeThumbnailLoadGeneration = 0;
                }
            }

            ownLoadCompletion?.TrySetResult(applied);

            if (ReferenceEquals(
                    Interlocked.CompareExchange(ref thumbnailLoadCts, null, loadCts),
                    loadCts))
            {
                loadCts.Dispose();
            }
        }
        }

        return false;
    }

    internal void ReleaseThumbnailBitmap()
    {
        if (disposed)
        {
            return;
        }

        // Invalidate an in-flight decode before releasing the realized card.
        // Otherwise a late completion can repopulate an off-screen item and keep
        // hundreds of full-size bitmaps alive while the user scrolls.
        lock (thumbnailLoadLock)
        {
            Interlocked.Increment(ref thumbnailLoadGeneration);
            activeThumbnailLoadTask = null;
            activeThumbnailLoadUrl = null;
            activeThumbnailLoadGeneration = 0;
        }
        CancelThumbnailLoad();
        ThumbnailBitmap = null;
        IsThumbnailLoading = true;
    }

    private void CancelThumbnailLoad()
    {
        CancelAndDispose(Interlocked.Exchange(ref thumbnailLoadCts, null));
    }

    private static void CancelAndDispose(CancellationTokenSource? source)
    {
        if (source == null)
        {
            return;
        }

        try
        {
            source.Cancel();
        }
        finally
        {
            source.Dispose();
        }
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        Interlocked.Increment(ref thumbnailLoadGeneration);
        CancelThumbnailLoad();
        LocalizationManager.Instance.PropertyChanged -= OnLocalizationChanged;
        thumbnailBitmap?.Dispose();
        thumbnailBitmap = null;
        GC.SuppressFinalize(this);
    }
}
