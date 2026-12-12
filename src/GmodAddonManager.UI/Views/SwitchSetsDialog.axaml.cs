using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using GmodAddonManager.Core.Models;
using GmodAddonManager.Core.Services;
using GmodAddonManager.UI.Services;

namespace GmodAddonManager.UI.Views;

public sealed class SwitchSetRow
{
    public SwitchSet Set { get; }
    public string Name => Set.Name;
    public string Changes { get; }

    internal SwitchSetRow(SwitchSet set, AddonManager manager)
    {
        Set = set;
        var diff = manager.GetSwitchSetChanges(set);
        Changes = L.Format("SwitchSets.Changes", diff.Enabled, diff.Disabled, diff.Excluded);
        if (diff.NewAssets > 0 || diff.RemovedAssets > 0)
        {
            Changes += " " + L.Format("SwitchSets.Missing", diff.NewAssets, diff.RemovedAssets);
        }
    }
}

public partial class SwitchSetsDialog : Window
{
    private readonly AddonManager? manager;
    private SwitchSet? renaming;
    private SwitchSet? deleting;
    private bool busy;
    private bool closeRequested;
    private SwitchSet? applying;
    private GamImportRuntimeImpact? approval;
    public bool ApplyAttempted { get; private set; }

    public SwitchSetsDialog()
    {
        InitializeComponent();
        Closing += (_, args) => args.Cancel = busy;
    }

    public SwitchSetsDialog(AddonManager manager) : this()
    {
        this.manager = manager;
        Reload();
    }

    private void Reload()
    {
        Rows.ItemsSource = manager!.GetConfiguration().SwitchSets.Select(set => new SwitchSetRow(set, manager)).ToList();
        ValidateName();
    }

    private void ValidateName()
    {
        if (SaveButton == null || manager == null) return;
        var name = SetName.Text?.Trim();
        var duplicate = manager.GetConfiguration().SwitchSets.Any(set => set.Id != renaming?.Id &&
            string.Equals(set.Name, name, StringComparison.OrdinalIgnoreCase));
        SaveButton.IsEnabled = !string.IsNullOrEmpty(name) && !duplicate && name != renaming?.Name;
        Feedback.Text = duplicate ? L.Get("SwitchSets.Duplicate") : string.Empty;
    }

    private void OnNameChanged(object? sender, TextChangedEventArgs args) => ValidateName();

    private void SetRenameTarget(SwitchSet? set)
    {
        renaming = set;
        SaveButton.Content = L.Get(set == null ? "SwitchSets.Save" : "SwitchSets.SaveName");
        CancelRename.IsVisible = set != null;
        SetName.Text = set?.Name ?? string.Empty;
        ValidateName();
    }

    private void OnRename(object? sender, RoutedEventArgs args)
    {
        if (sender is Button { DataContext: SwitchSetRow row })
        {
            SetRenameTarget(row.Set);
            SetName.Focus();
            SetName.SelectAll();
        }
    }

    private void OnCancelRename(object? sender, RoutedEventArgs args) => SetRenameTarget(null);

    private void OnSave(object? sender, RoutedEventArgs args)
    {
        if (manager == null || !SaveButton.IsEnabled) return;
        var name = SetName.Text!.Trim();
        RunInteraction(async () =>
        {
            if (renaming == null) await manager.SaveSwitchSetAsync(name);
            else await manager.RenameSwitchSetAsync(renaming.Id, name);
            SetRenameTarget(null);
            Reload();
        });
    }

    private void OnApply(object? sender, RoutedEventArgs args)
    {
        if (manager == null || sender is not Button { DataContext: SwitchSetRow row }) return;
        RunInteraction(() => RequestApplyAsync(row.Set));
    }

    private async Task RequestApplyAsync(SwitchSet set)
    {
        if (manager == null) return;
        var diff = manager.GetSwitchSetChanges(set);
        var impact = manager.PreviewSwitchSetRuntime(set.Id);
        if (diff.Enabled + diff.Disabled + diff.Excluded > 0 ||
            (impact.IsKnown && impact.Changes.Count == 0))
        {
            await ApplyAsync(set, impact);
            return;
        }

        if (!impact.IsKnown || !manager.CanReapplySwitchSetNow)
        {
            Feedback.Text = L.Get(!impact.IsKnown ? "SwitchSets.UnknownRuntime" : "SwitchSets.CloseGame");
            return;
        }
        applying = set;
        approval = impact;
        Rows.IsEnabled = Editor.IsVisible = false;
        ApplyPrompt.IsVisible = true;
        ApplyMessage.Text = L.Format("SwitchSets.RuntimeOnly", impact.Changes.Values.Count(value => value),
            impact.Changes.Values.Count(value => !value));
    }

    private void OnCancelApply(object? sender, RoutedEventArgs args) => ResetApply();

    private void ResetApply()
    {
        applying = null;
        approval = null;
        Rows.IsEnabled = Editor.IsVisible = true;
        ApplyPrompt.IsVisible = false;
    }

    private void OnConfirmApply(object? sender, RoutedEventArgs args)
    {
        if (applying != null && approval != null) RunInteraction(() => ApplyAsync(applying, approval));
    }

    private async Task ApplyAsync(SwitchSet target, GamImportRuntimeImpact expected)
    {
        ApplyAttempted = true;
        if (!await manager!.TryApplySwitchSetAsync(target.Id, expected))
        {
            ResetApply();
            Reload();
            Feedback.Text = L.Get("Bulk.Changed");
            return;
        }
        closeRequested = true;
    }

    private void SetDeleteTarget(SwitchSet? set)
    {
        deleting = set;
        Rows.IsEnabled = set == null;
        Editor.IsVisible = set == null;
        DeletePrompt.IsVisible = set != null;
        DeleteMessage.Text = set == null ? string.Empty : L.Format("SwitchSets.ConfirmDelete", set.Name);
    }

    private void OnRequestDelete(object? sender, RoutedEventArgs args)
    {
        if (sender is Button { DataContext: SwitchSetRow row }) SetDeleteTarget(row.Set);
    }

    private void OnCancelDelete(object? sender, RoutedEventArgs args) => SetDeleteTarget(null);

    private void OnDelete(object? sender, RoutedEventArgs args)
    {
        var target = deleting;
        if (manager == null || target == null) return;
        RunInteraction(async () =>
        {
            await manager.DeleteSwitchSetAsync(target.Id);
            SetDeleteTarget(null);
            if (renaming?.Id == target.Id) SetRenameTarget(null);
            Reload();
        });
    }

    private async void RunInteraction(Func<Task> operation)
    {
        if (busy) return;
        try
        {
            busy = true;
            try
            {
                IsEnabled = false;
                await operation();
            }
            finally
            {
                busy = false;
                IsEnabled = true;
            }

            if (closeRequested) Close();
        }
        catch (Exception ex)
        {
            SafeFileLogger.TryLogException("SwitchSetsDialog", ex);
            Feedback.Text = L.Get("SwitchSets.Failed");
        }
    }

    private void OnClose(object? sender, RoutedEventArgs args) => Close();
}
