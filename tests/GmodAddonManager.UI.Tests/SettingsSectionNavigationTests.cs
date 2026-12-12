using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using GmodAddonManager.Core.Services;
using GmodAddonManager.UI.Models;
using GmodAddonManager.UI.Services;
using GmodAddonManager.UI.Views;

namespace GmodAddonManager.UI.Tests;

public sealed class SettingsSectionNavigationTests
{
    [AvaloniaTheory]
    [InlineData("ja-JP")]
    [InlineData("en-US")]
    public async Task NavigationShowsOnePageAtTheTopAndKeepsEditsAfterResizing(string language)
    {
        var previous = LocalizationManager.Instance.CurrentLanguage;
        LocalizationManager.Instance.ChangeLanguage(language);
        var dialog = new SettingsDialog();
        dialog.Show();
        try
        {
            var list = dialog.FindControl<ListBox>("SectionList")!;
            var scroller = dialog.FindControl<ScrollViewer>("SettingsScrollViewer")!;
            var sectionNames = new[] { "General", "Experimental", "Manage", "Update" };
            var pages = sectionNames.Select(name => dialog.FindControl<StackPanel>(name + "Page")!).ToArray();
            Assert.Equal(4, list.ItemCount);
            Assert.Equal(0, list.SelectedIndex);
            var preview = dialog.FindControl<ToggleSwitch>("PreviewBulkChangesCheckBox")!;
            var original = preview.IsChecked;
            await ClickAsync(dialog, preview);
            Assert.Equal(!original, preview.IsChecked);

            foreach (var (width, height) in new[] { (700, 600), (700, 1000), (480, 480) })
            {
                dialog.Width = width;
                dialog.Height = height;
                dialog.UpdateLayout();
                for (var index = 3; index >= 0; index--)
                {
                    scroller.ScrollToEnd();
                    dialog.UpdateLayout();
                    var item = dialog.FindControl<ListBoxItem>(sectionNames[index] + "Tab")!;
                    await ClickAsync(dialog, item);
                    Assert.True(item.IsSelected);
                    Assert.Equal(index, list.SelectedIndex);
                    Assert.Same(pages[index], Assert.Single(pages, page => page.IsEffectivelyVisible));
                    Assert.Equal(0, scroller.Offset.Y);
                    Assert.InRange(pages[index].TranslatePoint(default, scroller)!.Value.Y, 0, 22);
                    Assert.True(scroller.Extent.Width <= scroller.Viewport.Width + 1);
                    foreach (var name in new[] { "CancelButton", "SaveButton" })
                    {
                        var action = dialog.FindControl<Button>(name)!;
                        var point = action.TranslatePoint(default, dialog)!.Value;
                        Assert.True(point.Y + action.Bounds.Height <= dialog.ClientSize.Height);
                        Assert.True(point.X + action.Bounds.Width <= dialog.ClientSize.Width);
                    }
                }
            }
            Assert.Equal(!original, preview.IsChecked);
            Assert.True(dialog.FindControl<ListBoxItem>("GeneralTab")!.Focus());
            dialog.KeyPressQwerty(PhysicalKey.ArrowDown, RawInputModifiers.None);
            dialog.KeyReleaseQwerty(PhysicalKey.ArrowDown, RawInputModifiers.None);
            Assert.Equal(1, list.SelectedIndex);
            Assert.True(pages[1].IsEffectivelyVisible);
            await ClickAsync(dialog, dialog.FindControl<Button>("CancelButton")!);
            Assert.False(dialog.WasSaved);
            Assert.False(dialog.IsVisible);
        }
        finally
        {
            if (dialog.IsVisible) dialog.Close();
            LocalizationManager.Instance.ChangeLanguage(previous);
        }
    }

    [AvaloniaTheory]
    [InlineData("PathRecoveryButton")]
    [InlineData("PathHealthButton")]
    [InlineData("ResetManagerButton")]
    public async Task LeavingForAnotherToolRequiresConfirmationOnlyWithUnsavedEdits(string buttonName)
    {
        var dialog = new SettingsDialog();
        var requests = 0;
        dialog.PathRecoveryRequested += (_, _) => requests++;
        dialog.PathHealthRequested += (_, _) => requests++;
        dialog.ResetManagerRequested += (_, _) => requests++;
        dialog.Show();
        try
        {
            var toggle = dialog.FindControl<ToggleSwitch>("PreviewBulkChangesCheckBox")!;
            var saved = toggle.IsChecked;
            toggle.IsChecked = !saved;
            dialog.FindControl<ListBox>("SectionList")!.SelectedIndex = 2;
            var reset = dialog.FindControl<Expander>("ResetSection")!;
            Assert.False(reset.IsExpanded);
            if (buttonName == "ResetManagerButton") reset.IsExpanded = true;
            var action = dialog.FindControl<Button>(buttonName)!;
            dialog.UpdateLayout();
            action.BringIntoView();
            dialog.UpdateLayout();
            Assert.True(action.IsEffectivelyVisible);
            action.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            var prompt = Assert.Single(dialog.OwnedWindows);
            Assert.Equal(L.Get("Settings.Unsaved"), prompt.Title);
            prompt.Close();
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { }, Avalonia.Threading.DispatcherPriority.Background);
            Assert.True(dialog.IsVisible);
            Assert.Equal(0, requests);
            Assert.Equal(!saved, toggle.IsChecked);
            toggle.IsChecked = saved;
            action.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(1, requests);
            Assert.False(dialog.IsVisible);
        }
        finally
        {
            if (dialog.IsVisible) dialog.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData("available")]
    [InlineData("current")]
    [InlineData("error")]
    [InlineData("exception")]
    public async Task LateUpdateResponseDoesNotOpenAClosedOwner(string response)
    {
        var dialog = new SettingsDialog();
        dialog.Show();
        var result = new TaskCompletionSource<UpdateCheckResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var check = dialog.CheckForUpdateAsync(_ => result.Task);
        dialog.Close();

        if (response == "exception") result.SetException(new IOException("offline"));
        else result.SetResult(response switch
        {
            "available" => UpdateCheckResult.UpdateAvailable(new UpdateInfo()),
            "current" => UpdateCheckResult.UpToDate(),
            _ => UpdateCheckResult.Error("offline")
        });

        await check.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(dialog.OwnedWindows);
    }

    [AvaloniaFact]
    public async Task FailedSaveStillRequiresConfirmationBeforeFolderTools()
    {
        var saved = new AppSettings { Language = "ja-JP" };
        var attempts = 0;
        AppSettings? persisted = null;
        var dialog = new SettingsDialog(false, saved, settings =>
        {
            if (++attempts == 1) throw new IOException("settings unavailable");
            persisted = settings;
        });
        dialog.Show();
        try
        {
            var preview = dialog.FindControl<ToggleSwitch>("PreviewBulkChangesCheckBox")!;
            preview.IsChecked = true;
            await ClickAsync(dialog, dialog.FindControl<Button>("SaveButton")!);
            var error = Assert.Single(dialog.OwnedWindows);
            error.Close();
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { }, Avalonia.Threading.DispatcherPriority.Background);
            Assert.False(dialog.WasSaved);
            Assert.True(preview.IsChecked);
            dialog.FindControl<ListBox>("SectionList")!.SelectedIndex = 2;
            await ClickAsync(dialog, dialog.FindControl<Button>("PathHealthButton")!);
            var confirm = Assert.Single(dialog.OwnedWindows);
            Assert.Equal(L.Get("Settings.Unsaved"), confirm.Title);
            confirm.Close();
            Assert.False(saved.PreviewBulkChanges);
            await ClickAsync(dialog, dialog.FindControl<Button>("SaveButton")!);
            Assert.Equal(2, attempts);
            Assert.True(persisted?.PreviewBulkChanges);
            Assert.True(dialog.WasSaved);
            Assert.False(dialog.IsVisible);
        }
        finally
        {
            if (dialog.IsVisible) dialog.Close();
        }
    }

    private static async Task ClickAsync(Window window, Control control)
    {
        // Avalonia updates hit testing after the first frame and after a resize.
        var timer = System.Diagnostics.Stopwatch.StartNew();
        Point center;
        while (true)
        {
            window.UpdateLayout();
            center = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
            var hit = window.InputHitTest(center) as Visual;
            if (hit == control || hit?.GetVisualAncestors().Contains(control) == true) break;
            Assert.True(timer.Elapsed < TimeSpan.FromSeconds(5), $"{control.Name} at {center} hit {hit}");
            await Task.Delay(20);
        }
        window.MouseDown(center, MouseButton.Left, RawInputModifiers.LeftMouseButton);
        window.MouseUp(center, MouseButton.Left);
        window.UpdateLayout();
    }
}
