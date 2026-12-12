using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using GmodAddonManager.Core.Models;
using GmodAddonManager.Core.Services;
using GmodAddonManager.UI.Services;

namespace GmodAddonManager.UI.Views;

public partial class AddonTrialsDialog : Window
{
    private readonly AddonManager? manager;
    private readonly DispatcherTimer gameStatus = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly List<bool> answers = [];
    private AddonEnvironment? original;
    private AddonBisection? trial;
    private string[] enabledIds = [];
    private string[] candidates = [];
    private IReadOnlyList<string> recoveryIds = [];
    private bool busy;
    private bool restoring;
    private bool recoveryOnly;
    private bool deferRecovery;

    public AddonTrialsDialog()
    {
        InitializeComponent();
        Closing += OnClosingTrial;
        Closed += (_, _) => gameStatus.Stop();
        gameStatus.Tick += (_, _) => UpdateGameState();
    }

    public AddonTrialsDialog(AddonManager manager) : this()
    {
        this.manager = manager;
        Opened += (_, _) =>
        {
            gameStatus.Start();
            Run(async () =>
            {
                if (!manager.HasActiveTrial)
                {
                    original = await Task.Run(manager.ReadAddonEnvironment);
                    enabledIds = original.Enabled.Keys.ToArray();
                    candidates = original.Items.Values.Where(item => item.Enabled && item.Installed)
                        .Select(item => item.Id).ToArray();
                }
                else recoveryOnly = true;
                await RenderAsync();
            });
        };
    }

    private async Task RenderAsync()
    {
        var inProgress = trial is { Finished: false } && !recoveryOnly;
        var complete = trial?.Finished == true && !recoveryOnly;
        var preview = trial == null && !recoveryOnly;
        Start.IsVisible = preview && candidates.Length > 1;
        Reproduced.IsVisible = Resolved.IsVisible = inProgress;
        BackStep.IsVisible = !recoveryOnly && answers.Count > 0;
        Stop.Content = L.Get(manager!.HasActiveTrial ? "Trials.Restore" : "Dialog.Close");
        Defer.IsVisible = Keep.IsVisible = recoveryOnly;
        Caveat.IsVisible = !recoveryOnly;
        KeepPrompt.IsVisible = false;
        CopyIds.IsVisible = false;
        if (recoveryOnly)
        {
            Heading.Text = L.Get("Trials.Recovery");
            Instruction.Text = L.Get("Trials.RecoveryHint");
            await ShowRecoveryAsync();
        }
        else if (preview)
        {
            Heading.Text = L.Get("Trials.Title");
            Instruction.Text = L.Get("Trials.Intro");
            Scope.Text = candidates.Length > 1
                ? L.Format("Trials.Candidates", candidates.Length, candidates.Length / 2)
                : L.Get("Trials.TooFew");
            ShowIds(candidates);
        }
        else if (complete)
        {
            Heading.Text = L.Get("Trials.Finished");
            Instruction.Text = L.Get("Trials.Restored");
            Scope.Text = L.Get("Trials.Suspect");
            ShowIds(trial!.Candidates);
        }
        else
        {
            Heading.Text = L.Format("Trials.Step", trial!.Step, trial.Candidates.Count);
            Instruction.Text = L.Get("Trials.Test");
            Scope.Text = L.Format("Trials.Disabled", trial.DisabledForTrial.Count);
            ShowIds(trial.DisabledForTrial);
        }
        Stop.Classes.Set("accent", recoveryOnly && recoveryIds.Count > 0);
        UpdateGameState();
    }

    private async Task ShowRecoveryAsync()
    {
        try
        {
            recoveryIds = manager!.GetTrialRecoveryIds();
        }
        catch (Exception ex)
        {
            SafeFileLogger.TryLogException("ReadTrialRecovery", ex);
            recoveryIds = [];
        }
        if (recoveryIds.Count == 0)
        {
            Scope.Text = L.Get("Trials.RecoveryUnknown");
            Addons.ItemsSource = null;
            return;
        }

        Scope.Text = L.Format("Trials.RecoveryCount", recoveryIds.Count);
        CopyIds.Content = L.Get("Trials.CopyIds");
        CopyIds.IsVisible = true;
        try
        {
            var titles = await Task.Run(() => manager!.GetTrialRecoveryTitles(recoveryIds, original));
            Addons.ItemsSource = recoveryIds.Select(id =>
                titles.TryGetValue(id, out var title) ? $"{id}    ·    {title}" : id).ToArray();
        }
        catch (Exception ex)
        {
            SafeFileLogger.TryLogException("ReadTrialRecoveryTitles", ex);
            Addons.ItemsSource = recoveryIds;
        }
    }

    private async void OnCopyIds(object? sender, RoutedEventArgs args)
    {
        if (!recoveryOnly || busy || recoveryIds.Count == 0) return;
        try
        {
            if (Clipboard is null)
            {
                CopyIds.Content = L.Get("Trials.CopyFailed");
                return;
            }
            await Clipboard.SetTextAsync(string.Join(Environment.NewLine, recoveryIds));
            CopyIds.Content = L.Get("Trials.Copied");
        }
        catch (Exception ex)
        {
            SafeFileLogger.TryLogException("CopyTrialRecoveryIds", ex);
            CopyIds.Content = L.Get("Trials.CopyFailed");
        }
    }

    private void ShowIds(IEnumerable<string> ids)
    {
        Addons.ItemsSource = ids.Select(id =>
            string.IsNullOrWhiteSpace(original!.Items[id].Title) ? id : $"{original.Items[id].Title}    ·    {id}").ToArray();
    }

    private void UpdateGameState()
    {
        if (manager == null) return;
        var running = manager.TrialGameRunning;
        GameState.Text = L.Get(running ? "Trials.Running" : "Trials.Stopped");
        Start.IsEnabled = BackStep.IsEnabled = Resolved.IsEnabled = Reproduced.IsEnabled = !running;
        Stop.IsEnabled = !KeepPrompt.IsVisible && (!running || !manager.HasActiveTrial);
        Keep.IsEnabled = ConfirmKeep.IsEnabled = !running;
    }

    private void OnStart(object? sender, RoutedEventArgs args) => Transition([]);
    private void OnReproduced(object? sender, RoutedEventArgs args) => Transition([.. answers, true]);
    private void OnResolved(object? sender, RoutedEventArgs args) => Transition([.. answers, false]);
    private void OnBack(object? sender, RoutedEventArgs args) => Transition(answers.SkipLast(1).ToArray());

    private void Transition(bool[] proposed) => Run(async () =>
    {
        if (manager!.TrialGameRunning || recoveryOnly) return;
        // Do not advance the user's answers until the requested state has been written.
        var next = new AddonBisection(candidates);
        foreach (var answer in proposed) next.Answer(answer);
        // Even a final answer is invalid if the game changed the tested set.
        await manager.ApplyTrialAsync(enabledIds, next.DisabledForTrial);
        trial = next;
        answers.Clear();
        answers.AddRange(proposed);
        await RenderAsync();
    });

    private async void Run(Func<Task> operation, bool clearNotice = true)
    {
        if (busy || manager == null) return;
        LayoutRoot.IsEnabled = false;
        busy = true;
        if (clearNotice) Notice.Text = string.Empty;
        try
        {
            await operation();
        }
        catch (Exception ex)
        {
            SafeFileLogger.TryLogException("AddonTrials", ex);
            recoveryOnly = manager.HasActiveTrial;
            await RenderAsync();
            Notice.Text = L.Get(recoveryOnly ? "Trials.RestoreFailed" : "Trials.Failed");
        }
        finally
        {
            LayoutRoot.IsEnabled = true;
            busy = false;
        }
    }

    private void OnKeep(object? sender, RoutedEventArgs args)
    {
        KeepPrompt.IsVisible = true;
        Keep.IsVisible = false;
        UpdateGameState();
    }

    private void OnCancelKeep(object? sender, RoutedEventArgs args) => Run(RenderAsync, clearNotice: false);

    private void OnConfirmKeep(object? sender, RoutedEventArgs args) => Run(async () =>
    {
        if (!recoveryOnly || !KeepPrompt.IsVisible || manager!.TrialGameRunning) return;
        await manager.KeepCurrentTrialSettingsAsync();
        Dispatcher.UIThread.Post(Close);
    });

    private void OnDefer(object? sender, RoutedEventArgs args)
    {
        if (!recoveryOnly || busy) return;
        deferRecovery = true;
        Close();
    }

    private bool restoreRequested;
    private void OnStop(object? sender, RoutedEventArgs args)
    {
        restoreRequested = true;
        Close();
    }

    private void OnClosingTrial(object? sender, WindowClosingEventArgs args)
    {
        if (manager == null) return;
        args.Cancel = busy || (manager.HasActiveTrial && !deferRecovery) || restoring;
        if (!args.Cancel || busy || restoring) return;
        if (recoveryOnly && sender == this && !restoreRequested)
        {
            args.Cancel = false; // Title-bar close always defers; only the restore button can write.
            return;
        }
        restoreRequested = false;
        if (manager.TrialGameRunning)
        {
            Notice.Text = L.Get("Trials.CloseGame");
            return;
        }
        restoring = true;
        Dispatcher.UIThread.Post(() => Run(async () =>
        {
            try
            {
                await manager.RestoreTrialAsync();
                Dispatcher.UIThread.Post(Close);
            }
            finally
            {
                restoring = false;
            }
        }));
    }
}
