using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using GmodAddonManager.UI.Services;
using GmodAddonManager.UI.ViewModels;

namespace GmodAddonManager.UI.Views;

public partial class MainWindow : Window, IDisposable
{
    private static readonly TimeSpan PaneCloseVisibilityDelay =
        TimeSpan.FromMilliseconds(120);

    private TextBox? _searchTextBox;
    private readonly CancellationTokenSource _startupCancellation = new();
    private readonly KeyboardNavigationMode _assetPaneOpenTabNavigationMode;
    private IDisposable? _assetPaneHideTimer;
    private int _activationRefreshGeneration;
    private int _resourcesDisposed;
    private int _startupStarted;
    private bool _isClosed;
    private bool _windowPointerHandlerAttached;
    private ResponsiveLayoutKind? _responsiveLayoutKind;
    
    public MainWindow()
    {
        InitializeComponent();
        _assetPaneOpenTabNavigationMode =
            KeyboardNavigation.GetTabNavigation(AssetPaneContent);
        Activated += OnWindowActivated;
        Deactivated += OnAddonDragWindowDeactivated;
        AddHandler(KeyDownEvent, OnAddonDragKeyDown, RoutingStrategies.Tunnel);
        _addonDragTimer.Tick += OnAddonDragTick;
        SizeChanged += OnWindowSizeChanged;
    }

    private void OnWindowSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        ApplyResponsiveLayout(e.NewSize.Width);
    }

    private void ApplyResponsiveLayout(double viewportWidth)
    {
        var layout = ResponsiveLayoutPolicy.Resolve(viewportWidth);
        var transitionedFromWide = _responsiveLayoutKind == ResponsiveLayoutKind.Wide;

        AssetSplitView.DisplayMode = layout.UseOverlayPanes
            ? SplitViewDisplayMode.Overlay
            : SplitViewDisplayMode.Inline;
        AssetSplitView.OpenPaneLength = layout.AssetPaneWidth;
        AssetPaneToggleButton.IsVisible = layout.UseOverlayPanes;
        var stackStatus = layout.UseOverlayPanes;
        Grid.SetRow(AddonStatisticsText, stackStatus ? 1 : 0);
        Grid.SetColumn(AddonStatisticsText, stackStatus ? 0 : 2);
        Grid.SetColumnSpan(AddonStatisticsText, stackStatus ? 3 : 1);
        AddonStatisticsText.Margin = stackStatus ? new Thickness(0, 4, 0, 2) : new Thickness(0);
        AddonStatisticsText.MaxWidth = stackStatus
            ? double.PositiveInfinity
            : Math.Max(560, Math.Round(viewportWidth * 0.58));
        AddonGridControl.ApplyResponsiveLayout(layout);
        AddonDetailsPanel.ApplyResponsiveLayout(layout);

        if (!layout.UseOverlayPanes)
        {
            AssetSplitView.IsPaneOpen = true;
        }
        else if (_responsiveLayoutKind is null || transitionedFromWide)
        {
            AssetSplitView.IsPaneOpen = false;
        }

        _responsiveLayoutKind = layout.Kind;
        AssetPaneScrim.IsVisible = layout.UseOverlayPanes && AssetSplitView.IsPaneOpen;
    }

    private void OnAssetPaneToggleClick(object? sender, RoutedEventArgs e)
    {
        AssetSplitView.IsPaneOpen = !AssetSplitView.IsPaneOpen;
        if (AssetSplitView.IsPaneOpen)
        {
            AssetPaneContent.Focus();
        }
    }

    private void OnAssetPaneScrimPressed(object? sender, PointerPressedEventArgs e)
    {
        AssetSplitView.IsPaneOpen = false;
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled)
        {
            return;
        }

        var searchBox = _searchTextBox ??= this.FindControl<TextBox>("SearchTextBox");
        var isSearchBoxFocused = searchBox != null && IsFocusWithin(searchBox);
        var isTextInputFocused = IsTextInputFocused();

        if (isTextInputFocused)
        {
            // Keep all text-editing keys inside the active input; only Escape in
            // the main search box clears the active filter text.
            if (e.Key == Key.Escape &&
                isSearchBoxFocused &&
                !string.IsNullOrEmpty(searchBox!.Text))
            {
                searchBox.Text = string.Empty;
                e.Handled = true;
            }
            return;
        }

        if (e.Key == Key.Escape)
        {
            if (AssetPaneScrim.IsVisible)
            {
                AssetSplitView.IsPaneOpen = false;
                AssetPaneToggleButton.Focus();
                e.Handled = true;
            }
            return;
        }

        if (DataContext is not MainWindowViewModel viewModel ||
            viewModel.TrialRecoveryRequired ||
            viewModel.IsBusy)
        {
            return;
        }

        if (e.Key == Key.F && e.KeyModifiers == KeyModifiers.Control)
        {
            if (searchBox is { IsEnabled: true, IsEffectivelyVisible: true })
            {
                searchBox.Focus();
                searchBox.SelectAll();
                e.Handled = true;
            }
            return;
        }

        if (e.Key == Key.Z && e.KeyModifiers == KeyModifiers.Control &&
            viewModel.CanUndo &&
            viewModel.AssetListViewModel.IsAssetMutationEnabled)
        {
            _ = ExecuteCommandSafeAsync(viewModel.UndoCommand, "MainWindow.ShortcutUndo");
            e.Handled = true;
            return;
        }

        if ((e.Key == Key.F5 && e.KeyModifiers == KeyModifiers.None ||
             e.Key == Key.R && e.KeyModifiers == KeyModifiers.Control) &&
            viewModel.AssetListViewModel.IsAssetMutationEnabled)
        {
            _ = ExecuteCommandSafeAsync(viewModel.RefreshCommand, "MainWindow.ShortcutRefresh");
            e.Handled = true;
        }
    }

    private bool IsFocusWithin(Visual ancestor)
    {
        var focused = FocusManager?.GetFocusedElement() as Visual;
        return focused != null &&
               (ReferenceEquals(focused, ancestor) || ancestor.IsVisualAncestorOf(focused));
    }

    private bool IsTextInputFocused()
    {
        var focused = FocusManager?.GetFocusedElement() as Visual;
        return focused != null &&
               (focused is TextBox || focused.FindAncestorOfType<TextBox>() != null);
    }

    private static async Task ExecuteCommandSafeAsync(
        ReactiveUI.ReactiveCommand<System.Reactive.Unit, System.Reactive.Unit> command,
        string context)
    {
        try
        {
            var tcs = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
            command.Execute().Subscribe(
                _ => { },
                ex => tcs.TrySetException(ex),
                () => tcs.TrySetResult(null));
            await tcs.Task;
        }
        catch (Exception ex)
        {
            SafeFileLogger.TryLogException(context, ex);
        }
    }

    private void OnAssetPaneOpening(object? sender, CancelRoutedEventArgs e)
    {
        if (!ReferenceEquals(e.Source, AssetSplitView))
        {
            return;
        }

        RestoreAssetPaneContent();
        AssetPaneScrim.IsVisible = IsOverlayMode(AssetSplitView.DisplayMode);
    }

    private void OnAssetPaneClosed(object? sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(e.Source, AssetSplitView))
        {
            return;
        }

        AssetPaneScrim.IsVisible = false;
        if (!IsOverlayMode(AssetSplitView.DisplayMode))
        {
            RestoreAssetPaneContent();
            return;
        }

        var returnFocusToToggle = AssetPaneContent.IsKeyboardFocusWithin;
        AssetPaneContent.IsEnabled = false;
        AssetPaneContent.IsHitTestVisible = false;
        KeyboardNavigation.SetTabNavigation(
            AssetPaneContent,
            KeyboardNavigationMode.None);

        if (returnFocusToToggle && AssetPaneToggleButton.IsVisible)
        {
            AssetPaneToggleButton.Focus();
        }

        _assetPaneHideTimer?.Dispose();
        _assetPaneHideTimer = DispatcherTimer.RunOnce(
            () =>
            {
                _assetPaneHideTimer = null;
                if (!AssetSplitView.IsPaneOpen &&
                    IsOverlayMode(AssetSplitView.DisplayMode))
                {
                    AssetPaneContent.IsVisible = false;
                    if (ReferenceEquals(AssetSplitView.Pane, AssetPaneContent))
                    {
                        AssetSplitView.Pane = null;
                    }
                }
            },
            PaneCloseVisibilityDelay,
            DispatcherPriority.Normal);
    }

    private void RestoreAssetPaneContent()
    {
        _assetPaneHideTimer?.Dispose();
        _assetPaneHideTimer = null;
        AssetPaneContent.IsVisible = true;
        AssetPaneContent.IsEnabled = true;
        AssetPaneContent.IsHitTestVisible = true;
        KeyboardNavigation.SetTabNavigation(
            AssetPaneContent,
            _assetPaneOpenTabNavigationMode);
        if (!ReferenceEquals(AssetSplitView.Pane, AssetPaneContent))
        {
            AssetSplitView.Pane = AssetPaneContent;
        }
    }

    private static bool IsOverlayMode(SplitViewDisplayMode displayMode) =>
        displayMode is SplitViewDisplayMode.Overlay or
            SplitViewDisplayMode.CompactOverlay;

    private async void OnRetryPendingChanges(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (DataContext is MainWindowViewModel model)
            {
                await model.RetryPendingChangesAsync();
            }
        }
        catch (Exception ex)
        {
            SafeFileLogger.TryLogException("MainWindow.OnRetryPendingChanges", ex);
            if (DataContext is MainWindowViewModel model)
            {
                model.StatusBarViewModel.ShowMessage(L.Get("Status.ApplyFailed"), StatusMessageType.Error);
            }
        }
    }

    private async void OnApplyDiagnostics(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button || DataContext is not MainWindowViewModel model)
        {
            return;
        }

        button.IsEnabled = false;
        try
        {
            var report = await model.CreateDiagnosticReportAsync();
            if (!_isClosed)
            {
                await new DiagnosticReportDialog(report).ShowDialog(this);
            }
        }
        catch (Exception ex)
        {
            SafeFileLogger.TryLogException("MainWindow.OnApplyDiagnostics", ex);
            if (!_isClosed)
            {
                await new DialogService().ShowErrorAsync(L.Get("Error.Title"), L.Get("Diagnostics.CollectionFailed"));
            }
        }
        finally
        {
            button.IsEnabled = true;
        }
    }

    private void OnWindowActivated(object? sender, EventArgs e)
    {
        var generation = Interlocked.Increment(ref _activationRefreshGeneration);
        if (DataContext is MainWindowViewModel viewModel)
            _ = RefreshActualStateAfterActivationAsync(generation, viewModel);
    }

    private async Task RefreshActualStateAfterActivationAsync(int generation, MainWindowViewModel viewModel)
    {
        try
        {
            // Activation can fire repeatedly while Windows is still moving focus.
            // Only the latest event performs the read-only actual-state refresh.
            await Task.Delay(150);
            if (_isClosed ||
                generation != Volatile.Read(ref _activationRefreshGeneration))
            {
                return;
            }

            if (ReferenceEquals(DataContext, viewModel))
            {
                await viewModel.RefreshActualStateFromRuntimeAsync();
            }
        }
        catch (Exception ex)
        {
            SafeFileLogger.TryLogException(
                "MainWindow.RefreshActualStateAfterActivationAsync",
                ex);
        }
    }
    
    protected override async void OnOpened(EventArgs e)
    {
        try
        {
            base.OnOpened(e);
            ApplyResponsiveLayout(Bounds.Width);

            if (Interlocked.Exchange(ref _startupStarted, 1) != 0)
            {
                return;
            }
            
            // Keep the existing window visible and responsive while the initial
            // Workshop inventory is prepared. Yielding at Render priority makes
            // sure the busy overlay gets a frame before filesystem work starts.
            if (DataContext is MainWindowViewModel viewModel)
            {
                var startupToken = _startupCancellation.Token;
                viewModel.StartStartupUpdateCheck();
                using (viewModel.BeginBusy(
                           L.Get("Busy.RefreshingAddons"),
                           L.Get("Busy.ScanningWorkshop")))
                {
                    await Dispatcher.UIThread.InvokeAsync(
                        static () => { },
                        DispatcherPriority.Render);
                    startupToken.ThrowIfCancellationRequested();
                    await viewModel.InitializeAsync(startupToken);
                }
            }
            
            // 検索ボックスの参照を取得
            _searchTextBox = this.FindControl<TextBox>("SearchTextBox");
        }
        catch (OperationCanceledException) when (_isClosed)
        {
            // Closing the window during the initial scan is an expected race.
        }
        catch (Exception ex)
        {
            SafeFileLogger.TryLogException("MainWindow.OnOpened", ex);
        }
    }
    
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _searchTextBox ??= this.FindControl<TextBox>("SearchTextBox");

        if (!_windowPointerHandlerAttached)
        {
            AddHandler(PointerPressedEvent, OnWindowPointerPressed, RoutingStrategies.Tunnel);
            _windowPointerHandlerAttached = true;
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        DetachWindowPointerHandler();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnWindowPointerPressed(object? sender, PointerPressedEventArgs args)
    {
        var searchBox = _searchTextBox ??= this.FindControl<TextBox>("SearchTextBox");
        if (searchBox == null || !searchBox.IsFocused)
        {
            return;
        }

        var source = args.Source as Visual;
        if (source != null &&
            (ReferenceEquals(source, searchBox) || searchBox.IsVisualAncestorOf(source)))
        {
            return;
        }

        var dockPanel = this.FindControl<DockPanel>("MainDockPanel");
        dockPanel?.Focus();
    }

    private void DetachWindowPointerHandler()
    {
        if (!_windowPointerHandlerAttached)
        {
            return;
        }

        RemoveHandler(PointerPressedEvent, OnWindowPointerPressed);
        _windowPointerHandlerAttached = false;
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (DataContext is MainWindowViewModel { IsUpdatingAssetMembership: true })
        {
            e.Cancel = true;
        }

        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _isClosed = true;
        Dispose();
        Interlocked.Increment(ref _activationRefreshGeneration);
        Activated -= OnWindowActivated;
        SizeChanged -= OnWindowSizeChanged;
        base.OnClosed(e);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _resourcesDisposed, 1) != 0)
        {
            return;
        }

        _startupCancellation.Cancel();
        _startupCancellation.Dispose();
        _assetPaneHideTimer?.Dispose();
        _assetPaneHideTimer = null;
        AddonGridControl.CancelAddonGesture();
        ClearAddonDrag();
        _addonDragTimer.Tick -= OnAddonDragTick;
        RemoveHandler(KeyDownEvent, OnAddonDragKeyDown);
        DetachWindowPointerHandler();
        Deactivated -= OnAddonDragWindowDeactivated;
        GC.SuppressFinalize(this);
    }
}
