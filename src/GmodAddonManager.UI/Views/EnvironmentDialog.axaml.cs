using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using GmodAddonManager.Core.Models;
using GmodAddonManager.Core.Services;
using GmodAddonManager.UI.Services;

namespace GmodAddonManager.UI.Views;

public sealed record EnvironmentRow(string Id, EnvironmentDifference? Kind, string Label, string Name, string Detail);

public partial class EnvironmentDialog : Window
{
    private readonly AddonManager? manager;
    private readonly EnvironmentHistory? history;
    private AddonEnvironment? current;
    private EnvironmentRecord? deleting;
    private EnvironmentRestore? restore;
    public bool RuntimeChanged { get; private set; }
    private EnvironmentRecord? external;
    private IReadOnlyList<EnvironmentRow> rows = [];
    private bool busy;
    public bool AssetCreated { get; private set; }

    public EnvironmentDialog()
    {
        InitializeComponent();
        Closing += (_, e) => e.Cancel = busy;
    }

    public EnvironmentDialog(AddonManager manager) : this()
    {
        this.manager = manager;
        history = new EnvironmentHistory(manager.GetManagerPath());
        Opened += (_, _) => RefreshRecords();
    }

    private void RefreshRecords(Guid? select = null)
    {
        Run(async () =>
        {
            var selected = select ?? (References.SelectedItem as EnvironmentRecord)?.Id;
            current = null;
            Render();
            CurrentSummary.Text = L.Get("Environment.Loading");
            ResetDelete();
            await ReloadHistoryAsync(selected);
            await RefreshCurrentAsync();
        });
    }

    private async Task RefreshCurrentAsync()
    {
        current = null;
        Render();
        current = await Task.Run(manager!.ReadAddonEnvironment);
        CurrentSummary.Text = L.Format("Environment.Summary", current.Enabled.Count, current.Items.Count,
            current.MismatchCount, current.ObservedUtc.ToLocalTime().ToString("HH:mm:ss"));
        Render();
    }

    private void OnRefresh(object? sender, RoutedEventArgs args) => RefreshRecords();

    private static FilePickerFileType FileType => new("GAM (*.gamset)") { Patterns = ["*.gamset"] };

    private void OnExport(object? sender, RoutedEventArgs args) => Run(async () =>
    {
        await RefreshCurrentAsync();
        using var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = L.Get("Environment.Export"),
            SuggestedFileName = "GAM-enabled.gamset",
            DefaultExtension = "gamset",
            FileTypeChoices = [FileType],
            ShowOverwritePrompt = true
        });
        if (file == null) return;
        await EnvironmentExchange.WriteAsync(file.TryGetLocalPath() ?? throw new InvalidOperationException(), current!);
        Status.Text = L.Get("Environment.Exported");
    });

    private void OnCompareFile(object? sender, RoutedEventArgs args) => Run(async () =>
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = L.Get("Environment.OpenFile"), AllowMultiple = false, FileTypeFilter = [FileType]
        });
        if (files.Count == 0) return;
        using var file = files[0];
        await CompareFileAsync(file.TryGetLocalPath() ?? throw new InvalidOperationException());
    });

    internal async Task CompareFileAsync(string path)
    {
        var entries = await Task.Run(() => EnvironmentExchange.Read(path));
        await RefreshCurrentAsync();
        external = new EnvironmentRecord(Guid.Empty, System.IO.Path.GetFileName(path), default, entries);
        await ReloadHistoryAsync(external.Id);
    }

    private void OnNameChanged(object? sender, TextChangedEventArgs args) => UpdateButtons();

    private void UpdateButtons()
    {
        if (SaveRecord == null || References == null || DeleteRecord == null) return;
        SaveRecord.IsEnabled = current != null && !string.IsNullOrWhiteSpace(RecordName.Text) && deleting == null;
        DeleteRecord.IsEnabled = deleting == null && References.SelectedItem is EnvironmentRecord record &&
            record != external;
        Extract.IsEnabled = DeleteRecord.IsEnabled;
        RequestRestore.IsVisible = current != null && restore == null && deleting == null &&
            References.SelectedItem is EnvironmentRecord { Disabled: not null };
        OpenComparison.IsEnabled = ExportComparison.IsEnabled = deleting == null;
    }

    private void OnSave(object? sender, RoutedEventArgs args)
    {
        if (current == null || string.IsNullOrWhiteSpace(RecordName.Text)) return;
        var name = RecordName.Text.Trim();
        Run(async () =>
        {
            await RefreshCurrentAsync();
            var saved = await Task.Run(() => history!.Save(name, current!));
            RecordName.Clear();
            await ReloadHistoryAsync(saved.Id);
            Status.Text = L.Get("Environment.Saved");
        });
    }

    private void OnExtract(object? sender, RoutedEventArgs args)
    {
        if (References.SelectedItem is not EnvironmentRecord record || record == external) return;
        Run(async () =>
        {
            var asset = await manager!.CreateAssetFromEnvironmentAsync(record.Name, record.Enabled.Keys);
            AssetCreated = true;
            Status.Text = L.Format("Environment.Extracted", asset.Name, asset.Addons.Count);
        });
    }

    private void OnRequestRestore(object? sender, RoutedEventArgs args)
    {
        if (References.SelectedItem is not EnvironmentRecord { Disabled: not null } record) return;
        Run(async () =>
        {
            await RefreshCurrentAsync();
            var plan = new EnvironmentRestore(current!, record.Enabled.Keys, record.Disabled);
            if (plan.Changes.Count == 0)
            {
                Status.Text = L.Get("Environment.NoChange");
                return;
            }
            restore = plan;
            RestoreHeading.Text = L.Format("Environment.RestoreHeading", record.Name);
            RestoreTotals.Text = L.Format("Environment.Totals", plan.Changes.Values.Count(v => v),
                plan.Changes.Values.Count(v => !v), plan.Added.Count, plan.Missing.Count);
            RecordPanel.IsVisible = ReferencePanel.IsVisible = RefreshButton.IsVisible = false;
            RestorePrompt.IsVisible = true;
            Render();
        });
    }

    private void ResetRestore()
    {
        restore = null;
        RecordPanel.IsVisible = ReferencePanel.IsVisible = RefreshButton.IsVisible = true;
        RestorePrompt.IsVisible = false;
    }

    private void OnCancelRestore(object? sender, RoutedEventArgs args)
    {
        ResetRestore();
        Render();
    }

    private void OnConfirmRestore(object? sender, RoutedEventArgs args)
    {
        if (restore == null || References.SelectedItem is not EnvironmentRecord record) return;
        var plan = restore;
        Run(async () =>
        {
            var backupName = L.Get("Environment.Backup");
            bool applied;
            try
            {
                applied = await Task.Run(() => manager!.TryRestoreEnvironmentAsync(plan,
                    snapshot => history!.Save(backupName, snapshot)));
                RuntimeChanged |= applied;
            }
            finally
            {
                ResetRestore();
                current = null;
                Render();
                await ReloadHistoryAsync(record.Id);
                await RefreshCurrentAsync();
            }
            Status.Text = L.Get(applied ? "Environment.Restored" : "Environment.RestoreBlocked");
        });
    }

    private void OnRequestDelete(object? sender, RoutedEventArgs args)
    {
        if (References.SelectedItem is not EnvironmentRecord record || record == external) return;
        deleting = record;
        DeleteQuestion.Text = L.Format("Environment.Delete", record.Name);
        DeletePrompt.IsVisible = true;
        RecordPanel.IsVisible = false;
        References.IsEnabled = false;
        UpdateButtons();
    }

    private void ResetDelete()
    {
        deleting = null;
        DeletePrompt.IsVisible = false;
        RecordPanel.IsVisible = true;
        References.IsEnabled = true;
        UpdateButtons();
    }

    private void OnCancelDelete(object? sender, RoutedEventArgs args) => ResetDelete();

    private void OnDelete(object? sender, RoutedEventArgs args)
    {
        if (deleting == null) return;
        var target = deleting;
        Run(async () =>
        {
            await Task.Run(() => history!.Delete(target.Id));
            ResetDelete();
            await ReloadHistoryAsync(null);
        });
    }

    private async Task ReloadHistoryAsync(Guid? id)
    {
        var (items, damaged) = await Task.Run(() =>
        {
            var records = history!.List(out var count);
            return (records, count);
        });
        Notice.Text = damaged > 0 ? L.Format("Environment.Damaged", damaged) : string.Empty;
        if (external != null) items = items.Prepend(external).ToArray();
        References.ItemsSource = items;
        References.SelectedItem = items.FirstOrDefault(r => r.Id == id) ?? (items.Count > 0 ? items[0] : null);
        Render();
    }

    private void OnReferenceChanged(object? sender, SelectionChangedEventArgs args)
    {
        if (manager != null && !busy) Render();
    }

    private void Render()
    {
        UpdateButtons();
        var reference = References.SelectedItem as EnvironmentRecord;
        if (current == null)
        {
            CurrentSummary.Text = L.Get("Environment.Unavailable");
            rows = [];
        }
        else if (restore != null)
        {
            rows = restore.Changes.OrderByDescending(p => p.Value)
                .Select(p => MakeRow(p.Key, p.Value ? EnvironmentDifference.RestoreOn :
                    EnvironmentDifference.RestoreOff, reference!.Enabled.GetValueOrDefault(p.Key)))
                .Concat(restore.Added.Select(id => MakeRow(id, EnvironmentDifference.AddedLater, null)))
                .Concat(restore.Missing.Select(id => MakeRow(id, EnvironmentDifference.NotSubscribed,
                    reference!.Enabled[id])))
                .ToArray();
        }
        else if (reference == null)
        {
            rows = current.Enabled.Select(pair => MakeRow(pair.Key, null, null)).ToArray();
        }
        else
        {
            rows = current.Compare(reference.Enabled)
                .OrderBy(item => item.Difference).ThenBy(item => item.Id, StringComparer.Ordinal)
                .Select(item => MakeRow(item.Id, item.Difference, reference.Enabled.GetValueOrDefault(item.Id)))
                .ToArray();
        }

        var filters = new List<RowFilter> { new(null, L.Format("Environment.All", rows.Count)) };
        foreach (var group in rows.Where(row => row.Kind != null).GroupBy(row => row.Kind))
            filters.Add(new RowFilter(group.Key, $"{group.First().Label}  ({group.Count()})"));
        Filter.IsVisible = current != null;
        Filter.ItemsSource = filters;
        Filter.SelectedIndex = 0;
        Results.ItemsSource = rows;
        CopyMissing.Content = L.Get("GamAssetFile.CopyMissingIds");
        CopyMissing.SetIds(rows.Where(r => r.Kind == EnvironmentDifference.NotSubscribed).Select(r => r.Id).ToArray());
        Status.Text = current == null ? L.Get("Environment.CannotCompare") :
            restore != null ? L.Get("Environment.WillBackup") :
            reference == null ? L.Get("Environment.CurrentOnly") :
            L.Format("Environment.Compared", rows.Count(r => r.Kind is not (EnvironmentDifference.Same or
                EnvironmentDifference.DateUnknown)), rows.Count(r => r.Kind == EnvironmentDifference.DateUnknown));
    }

    private EnvironmentRow MakeRow(string id, EnvironmentDifference? kind, DateTime? referenceDate)
    {
        current!.Items.TryGetValue(id, out var item);
        var label = kind == null ? L.Get("Environment.Current") : L.Get("Environment." + kind);
        var name = string.IsNullOrWhiteSpace(item?.Title) ? id : item.Title;
        var detail = kind == null
            ? L.Format("Environment.OneDate", id, DateLabel(item?.WorkshopUpdatedUtc))
            : L.Format("Environment.Dates", id, DateLabel(referenceDate), DateLabel(item?.WorkshopUpdatedUtc));
        return new EnvironmentRow(id, kind, label, name, detail);
    }

    private static string DateLabel(DateTime? value) => value?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "—";

    private sealed record RowFilter(EnvironmentDifference? Kind, string Label)
    {
        public override string ToString() => Label;
    }

    private void OnFilterChanged(object? sender, SelectionChangedEventArgs args)
    {
        if (Results == null) return;
        var kind = (Filter.SelectedItem as RowFilter)?.Kind;
        Results.ItemsSource = kind == null ? rows : rows.Where(row => row.Kind == kind).ToArray();
    }

    private async void Run(Func<Task> work)
    {
        if (busy) return;
        busy = true;
        LayoutRoot.IsEnabled = false;
        try
        {
            await work();
        }
        catch (Exception ex)
        {
            SafeFileLogger.TryLogException("EnvironmentDialog", ex);
            if (current == null) Render();
            Notice.Text = L.Get("Environment.Failed");
        }
        finally
        {
            LayoutRoot.IsEnabled = true;
            busy = false;
            UpdateButtons();
        }
    }

    private void OnClose(object? sender, RoutedEventArgs args) => Close();
}
