using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Controls.ApplicationLifetimes;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using GmodAddonManager.UI.Services;
using GmodAddonManager.UI.Models;
using GmodAddonManager.Core.Services;
using GmodAddonManager.Core.Models;
using GmodAddonManager.UI.ViewModels;
using GmodAddonManager.UI;

namespace GmodAddonManager.UI.Views;

public partial class SettingsDialog : Window
{
    private readonly IDialogService dialogService;
    private readonly AddonManager? addonManager;
    private AppSettings? currentSettings;
    private readonly Action<AppSettings> saveSettings;
    private bool collectingDiagnostics;
    
    public event EventHandler? ResetManagerRequested;
    public event EventHandler? PathHealthRequested;
    public event EventHandler? PathRecoveryRequested;

    public bool WasSaved { get; private set; }
    public bool RetainMissingAssetReferences { get; private set; }

    public int MaxNestedGroupDepth { get; private set; } =
        Configuration.MinimumNestedGroupDepth;
    
    public SettingsDialog()
        : this(false)
    {
    }

    public SettingsDialog(bool retainMissingAssetReferences)
        : this(retainMissingAssetReferences, AppSettings.Load(), settings => settings.Save())
    {
    }

    internal SettingsDialog(bool retainMissingAssetReferences, AppSettings settings, Action<AppSettings> saveSettings)
    {
        this.saveSettings = saveSettings;
        InitializeComponent();
        dialogService = new DialogService(this);
        RetainMissingAssetReferences = retainMissingAssetReferences;
        
        LoadCurrentSettings(settings);
    }

    public SettingsDialog(AddonManager addonManager)
        : this(
            addonManager?.GetConfiguration().RetainMissingAssetReferences ??
            throw new ArgumentNullException(nameof(addonManager)))
    {
        this.addonManager = addonManager;
        LoadManagerSettings();
    }
    
    private void LoadCurrentSettings(AppSettings settings)
    {
        currentSettings = settings;
        // ログの場所を表示
        var logPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "GmodAddonManager", "logs"
        );
        LogLocationText.Text = logPath;
        var buildVersion = GetCurrentVersion();
        VersionText.Text = L.Format("Settings.CurrentVersion", buildVersion.Split('+')[0]);
        BuildVersionDetails.Text = buildVersion;
        
        // 言語設定を反映
        LanguageComboBox.SelectedIndex = currentSettings.Language == "ja-JP" ? 0 : 1;
        
        // コンソール表示設定を反映
        ShowConsoleCheckBox.IsChecked = currentSettings.ShowConsoleOnStartup;

        BackgroundTitleUpdatesCheckBox.IsChecked = currentSettings.EnableBackgroundTitleUpdates;
        BackgroundAddonPreloadCheckBox.IsChecked = currentSettings.EnableBackgroundAddonPreload;
        PreviewBulkChangesCheckBox.IsChecked = currentSettings.PreviewBulkChanges;
        ShowAssetNavigationPromptAfterTransferCheckBox.IsChecked = currentSettings.ShowAssetNavigationPromptAfterTransfer;
        LocalAddonDiscoveryExperimentalCheckBox.IsChecked =
            currentSettings.EnableLocalAddonDiscoveryExperimental;
        MemberHistoryExperimentalCheckBox.IsChecked =
            currentSettings.EnableMemberHistoryExperimental;
        RetainMissingAssetReferencesCheckBox.IsChecked = RetainMissingAssetReferences;
        
    }
    
    private void OnCancel(object? sender, RoutedEventArgs e)
    {
        Close();
    }

    private async Task<bool> TryRestartApplicationAsync()
    {
        var processPath = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName;
        if (string.IsNullOrWhiteSpace(processPath))
        {
            await dialogService.ShowErrorAsync(
                L.Get("Error.Title"),
                L.Format("Error.RestartFailed", "Executable path not found."));
            return false;
        }

        try
        {
            var startInfo = RestartHandoff.CreateRestartStartInfo(
                processPath,
                Environment.GetCommandLineArgs().Skip(1),
                Environment.ProcessId);
            var process = Process.Start(startInfo);
            if (process == null)
            {
                await dialogService.ShowErrorAsync(
                    L.Get("Error.Title"),
                    L.Format("Error.RestartFailed", L.Get("Error.Unknown")));
                return false;
            }
        }
        catch (Exception ex)
        {
            await dialogService.ShowErrorAsync(
                L.Get("Error.Title"),
                L.Format("Error.RestartFailed", ex.Message));
            return false;
        }

        if (Avalonia.Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.Shutdown();
        }
        else
        {
            Environment.Exit(0);
        }
        return true;
    }

    private async void OnSave(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (currentSettings == null) return;
            
            // 言語が変更されたかチェック
            var newLanguage = LanguageComboBox.SelectedIndex == 0 ? "ja-JP" : "en-US";
            var languageChanged = newLanguage != currentSettings.Language;

            var enableLocalAddonDiscoveryExperimental =
                LocalAddonDiscoveryExperimentalCheckBox.IsChecked ?? false;
            var localAddonDiscoveryChanged =
                enableLocalAddonDiscoveryExperimental !=
                currentSettings.EnableLocalAddonDiscoveryExperimental;

            if (!TryReadMaxNestedGroupDepth(out var maxNestedGroupDepth) ||
                !await TrySaveMaxNestedGroupDepthAsync(maxNestedGroupDepth))
            {
                return;
            }
            
            var edited = currentSettings.CopyForEdit();
            edited.Language = newLanguage;
            edited.EnableBackgroundTitleUpdates = BackgroundTitleUpdatesCheckBox.IsChecked == true;
            edited.EnableBackgroundAddonPreload = BackgroundAddonPreloadCheckBox.IsChecked == true;
            edited.PreviewBulkChanges = PreviewBulkChangesCheckBox.IsChecked == true;
            edited.ShowAssetNavigationPromptAfterTransfer = ShowAssetNavigationPromptAfterTransferCheckBox.IsChecked == true;
            edited.EnableLocalAddonDiscoveryExperimental = enableLocalAddonDiscoveryExperimental;
            edited.EnableMemberHistoryExperimental = MemberHistoryExperimentalCheckBox.IsChecked == true;
            edited.ShowConsoleOnStartup = ShowConsoleCheckBox.IsChecked == true;
            var newShowConsole = edited.ShowConsoleOnStartup;
            var showConsoleChanged = newShowConsole != currentSettings.ShowConsoleOnStartup;

            var retainMissing = RetainMissingAssetReferencesCheckBox.IsChecked == true;
            if (addonManager != null &&
                addonManager.GetConfiguration().RetainMissingAssetReferences != retainMissing)
            {
                var previous = addonManager.GetConfiguration().RetainMissingAssetReferences;
                addonManager.GetConfiguration().RetainMissingAssetReferences = retainMissing;
                try
                {
                    await addonManager.SaveConfigurationImmediatelyAsync();
                }
                catch
                {
                    addonManager.GetConfiguration().RetainMissingAssetReferences = previous;
                    throw;
                }
            }

            RetainMissingAssetReferences = retainMissing;
            saveSettings(edited);
            currentSettings = edited;

            if (languageChanged || localAddonDiscoveryChanged)
            {
                var restartNow = await dialogService.ShowConfirmAsync(
                    L.Get("Settings.LanguageRestartTitle"),
                    GetRestartMessage(languageChanged, localAddonDiscoveryChanged));
                if (restartNow)
                {
                    var restarted = await TryRestartApplicationAsync();
                    if (restarted)
                    {
                        return;
                    }
                }
            }

            if (showConsoleChanged)
            {
                var consoleMessage = newShowConsole
                    ? L.Get("Settings.ShowConsoleEnabledMessage")
                    : L.Get("Settings.ShowConsoleDisabledMessage");
                await dialogService.ShowInfoAsync(L.Get("Success.Title"), consoleMessage);
            }
            
            WasSaved = true;
            Close();
        }
        catch (Exception ex)
        {
            SafeFileLogger.TryLogException("SettingsDialog.OnSave", ex);
            await dialogService.ShowErrorAsync(
                L.Get("Error.Title"),
                L.Format("Error.SettingsDialogFailed", ex.Message));
        }
    }

    private void LoadManagerSettings()
    {
        if (addonManager == null)
        {
            return;
        }

        MaxNestedGroupDepth = addonManager.GetConfiguration().MaxNestedGroupDepth;
        MaxNestedGroupDepthNumericUpDown.Value = MaxNestedGroupDepth;
    }

    private bool TryReadMaxNestedGroupDepth(out int value)
    {
        value = Configuration.MinimumNestedGroupDepth;
        var input = MaxNestedGroupDepthNumericUpDown.Value;
        if (!input.HasValue ||
            input.Value != decimal.Truncate(input.Value) ||
            input.Value < Configuration.MinimumNestedGroupDepth ||
            input.Value > Configuration.MaximumNestedGroupDepth)
        {
            ShowMaxNestedGroupDepthError(
                L.Format(
                    "Settings.MaxNestedGroupDepthRangeError",
                    Configuration.MinimumNestedGroupDepth,
                    Configuration.MaximumNestedGroupDepth));
            return false;
        }

        value = decimal.ToInt32(input.Value);
        ClearMaxNestedGroupDepthError();
        return true;
    }

    private async Task<bool> TrySaveMaxNestedGroupDepthAsync(int value)
    {
        if (addonManager == null ||
            addonManager.GetConfiguration().MaxNestedGroupDepth == value)
        {
            MaxNestedGroupDepth = value;
            return true;
        }

        try
        {
            await addonManager.SetMaxNestedGroupDepthAsync(value);
            MaxNestedGroupDepth = value;
            ClearMaxNestedGroupDepthError();
            return true;
        }
        catch (ArgumentException ex)
        {
            ShowMaxNestedGroupDepthError(
                L.Format("Settings.MaxNestedGroupDepthSaveError", ex.Message));
            return false;
        }
        catch (InvalidOperationException ex)
        {
            ShowMaxNestedGroupDepthError(
                L.Format("Settings.MaxNestedGroupDepthSaveError", ex.Message));
            return false;
        }
    }

    private void ShowMaxNestedGroupDepthError(string message)
    {
        MaxNestedGroupDepthErrorTextBlock.Text = message;
        MaxNestedGroupDepthErrorTextBlock.IsVisible = true;
        SectionList.SelectedItem = GeneralTab;
        MaxNestedGroupDepthNumericUpDown.Focus();
        Avalonia.Threading.Dispatcher.UIThread.Post(() => MaxNestedGroupDepthErrorTextBlock.BringIntoView());
    }

    private void ClearMaxNestedGroupDepthError()
    {
        MaxNestedGroupDepthErrorTextBlock.Text = string.Empty;
        MaxNestedGroupDepthErrorTextBlock.IsVisible = false;
    }

    private static string GetRestartMessage(
        bool languageChanged,
        bool localAddonDiscoveryChanged)
    {
        if (languageChanged && localAddonDiscoveryChanged)
        {
            return L.Get("Settings.LanguageAndLocalAddonDiscoveryRestartMessage");
        }

        return languageChanged
            ? L.Get("Settings.LanguageRestartMessage")
            : L.Get("Settings.LocalAddonDiscoveryRestartMessage");
    }

    private void OnSectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (SettingsScrollViewer != null) SettingsScrollViewer.Offset = default;
    }

    // Folder tools and reset leave this dialog. Keep pending edits until the
    // user explicitly agrees to leave without saving.
    private Task<bool> CanLeaveSettingsAsync()
    {
        if (currentSettings is not { } saved) return Task.FromResult(true);
        var changed = LanguageComboBox.SelectedIndex != (saved.Language == "ja-JP" ? 0 : 1)
            || ShowConsoleCheckBox.IsChecked != saved.ShowConsoleOnStartup
            || BackgroundTitleUpdatesCheckBox.IsChecked != saved.EnableBackgroundTitleUpdates
            || BackgroundAddonPreloadCheckBox.IsChecked != saved.EnableBackgroundAddonPreload
            || PreviewBulkChangesCheckBox.IsChecked != saved.PreviewBulkChanges
            || ShowAssetNavigationPromptAfterTransferCheckBox.IsChecked != saved.ShowAssetNavigationPromptAfterTransfer
            || MemberHistoryExperimentalCheckBox.IsChecked != saved.EnableMemberHistoryExperimental
            || LocalAddonDiscoveryExperimentalCheckBox.IsChecked != saved.EnableLocalAddonDiscoveryExperimental
            || RetainMissingAssetReferencesCheckBox.IsChecked != RetainMissingAssetReferences
            || MaxNestedGroupDepthNumericUpDown.Value != MaxNestedGroupDepth;
        return changed
            ? dialogService.ShowConfirmAsync(L.Get("Settings.Unsaved"), L.Get("Settings.DiscardPrompt"))
            : Task.FromResult(true);
    }

    private async void OnDiagnosticReport(object? sender, RoutedEventArgs e)
    {
        if (collectingDiagnostics) return;
        collectingDiagnostics = true;
        DiagnosticReportButton.IsEnabled = false;
        try
        {
            var report = await DiagnosticReportService.CreateReportAsync(addonManager);
            if (IsVisible)
                await new DiagnosticReportDialog(report).ShowDialog(this);
        }
        catch (Exception)
        {
            if (IsVisible)
                await dialogService.ShowErrorAsync(L.Get("Error.Title"), L.Get("Diagnostics.CollectionFailed"));
        }
        finally
        {
            collectingDiagnostics = false;
            DiagnosticReportButton.IsEnabled = true;
        }
    }

    private async void OnOpenLogFolder(object? sender, RoutedEventArgs e)
    {
        try
        {
            var logPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "GmodAddonManager", "logs"
            );
            
            if (!Directory.Exists(logPath))
            {
                Directory.CreateDirectory(logPath);
            }
            
            Process.Start(new ProcessStartInfo
            {
                FileName = logPath,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            await dialogService.ShowErrorAsync(
                L.Get("Error.Title"),
                L.Format("Error.OpenFolderFailed", ex.Message));
        }
    }
    
    private async void OnResetManager(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (!await CanLeaveSettingsAsync()) return;
            var requested = ResetManagerRequested;
            Close();
            requested?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            await ReportActionErrorAsync(nameof(OnResetManager), ex);
        }
    }

    private async void OnPathHealth(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (!await CanLeaveSettingsAsync()) return;
            var requested = PathHealthRequested;
            Close();
            requested?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            await ReportActionErrorAsync(nameof(OnPathHealth), ex);
        }
    }

    private async void OnPathRecovery(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (!await CanLeaveSettingsAsync()) return;
            var requested = PathRecoveryRequested;
            Close();
            requested?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            await ReportActionErrorAsync(nameof(OnPathRecovery), ex);
        }
    }

    private Task ReportActionErrorAsync(string action, Exception error)
    {
        SafeFileLogger.TryLogException($"SettingsDialog.{action}", error);
        return dialogService.ShowErrorAsync(L.Get("Error.Title"), L.Format("Error.SettingsDialogFailed", error.Message));
    }

    private async void OnCheckForUpdate(object? sender, RoutedEventArgs e)
    {
        try
        {
            await CheckForUpdateAsync(service => service.CheckForUpdateAsync(forceCheck: true));
        }
        catch (Exception ex)
        {
            SafeFileLogger.TryLogException("SettingsDialog.OnCheckForUpdate", ex);
        }
    }

    internal async Task CheckForUpdateAsync(Func<UpdateService, Task<UpdateCheckResult>> check)
    {
        if (!IsVisible || !UpdateButton.IsEnabled) return;
        UpdateButton.IsEnabled = false;
        try
        {
            var updateService = CreateUpdateServiceFromUi();
            var result = await check(updateService);
            if (!IsVisible) return;

            if (result.Status == UpdateCheckStatus.UpdateAvailable && result.UpdateInfo != null)
            {
                await UpdateDialogCoordinator.TryShowAsync(this, updateService, result.UpdateInfo);
                return;
            }

            if (result.Status == UpdateCheckStatus.Error)
            {
                await dialogService.ShowErrorAsync(
                    L.Get("Error.Title"),
                    L.Format("Settings.UpdateCheckFailed", result.ErrorMessage ?? L.Get("Error.Unknown"))
                );
                return;
            }

            await dialogService.ShowInfoAsync(
                L.Get("Settings.UpdateCheckTitle"),
                L.Get("Settings.NoUpdateAvailable")
            );
        }
        catch (Exception ex)
        {
            if (!IsVisible) return;
            await dialogService.ShowErrorAsync(
                L.Get("Error.Title"),
                L.Format("Settings.UpdateCheckFailed", ex.Message)
            );
        }
        finally
        {
            UpdateButton.IsEnabled = true;
        }
    }

    private UpdateService CreateUpdateServiceFromUi()
    {
        return new UpdateService(GetCurrentVersion());
    }

    private static string GetCurrentVersion()
    {
        return Assembly.GetExecutingAssembly()
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion
            ?? Assembly.GetExecutingAssembly().GetName().Version?.ToString()
            ?? "1.0.0";
    }

}
