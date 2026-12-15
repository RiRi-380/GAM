using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using GmodAddonManager.Core.Models;
using GmodAddonManager.Core.Services;
using GmodAddonManager.UI.Models;
using GmodAddonManager.UI.Services;
using GmodAddonManager.UI.ViewModels;
using ReactiveUI;
using Xunit;

namespace GmodAddonManager.UI.Tests;

public sealed class Wave2RegressionUiTests : IDisposable
{
    private static readonly byte[] RedPngBytes = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGP4z8AAAAMBAQDJ/pLvAAAAAElFTkSuQmCC");
    private static readonly byte[] BluePngBytes = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGNgYPgPAAEDAQAIicLsAAAAAElFTkSuQmCC");

    private readonly string rootPath = Path.Combine(
        Path.GetTempPath(),
        "GAM_Wave2Ui_" + Guid.NewGuid().ToString("N"));

    [AvaloniaFact]
    public async Task StatusBarAddonStatisticsUpdatesLiveWhenAssetStateOrLanguageChanges()
    {
        var previousLanguage = LocalizationManager.Instance.CurrentLanguage;
        var previousList = ViewModelLocator.AssetListViewModel;
        var previousGrid = ViewModelLocator.AddonGridViewModel;
        try
        {
            LocalizationManager.Instance.ChangeLanguage("en-US");
            using var manager = await CreateManagerAsync("100", "200");
            using var watcher = new GmodProcessWatcher();
            var pending = new PendingChangeManager(manager, manager.GetManagerPath());
            using var main = new MainWindowViewModel(
                manager,
                watcher,
                pending,
                initialSettings: new AppSettings { CollapseGmodDisabledAddons = true });

            await main.InitializeAsync();
            Assert.Contains("2 enabled", main.AddonStatistics, StringComparison.Ordinal);
            Assert.Contains("0 disabled", main.AddonStatistics, StringComparison.Ordinal);

            // Toggle Subscribe asset directly via its command without calling RefreshAddonsAsync.
            var subscribeAsset = Assert.Single(
                main.AssetListViewModel.Assets,
                asset => asset.Id == SystemAssetDefinitions.SubscribeId);
            await ExecuteAsync(subscribeAsset.SetDisabledCommand);

            Assert.Contains("0 enabled", main.AddonStatistics, StringComparison.Ordinal);
            Assert.Contains("2 disabled", main.AddonStatistics, StringComparison.Ordinal);

            // Switching language updates AddonStatistics immediately without a manual refresh.
            LocalizationManager.Instance.ChangeLanguage("ja-JP");
            Assert.Contains("有効 0", main.AddonStatistics, StringComparison.Ordinal);
            Assert.Contains("無効 2", main.AddonStatistics, StringComparison.Ordinal);
        }
        finally
        {
            LocalizationManager.Instance.ChangeLanguage(previousLanguage);
            ViewModelLocator.AssetListViewModel = previousList;
            ViewModelLocator.AddonGridViewModel = previousGrid;
        }
    }

    [AvaloniaFact]
    public async Task AssetItemViewModel_StaleImageLoadDoesNotOverwriteNewerOrClearedImage_AndSkipsRedundantDecodes()
    {
        using var manager = await CreateManagerAsync("100");
        var asset = await manager.CreateAssetAsync("ImageRaceAsset");
        var imageDir = Path.Combine(manager.GetManagerPath(), "asset-images");
        Directory.CreateDirectory(imageDir);
        var pathA = Path.Combine(imageDir, "a.png");
        var pathB = Path.Combine(imageDir, "b.png");
        await File.WriteAllBytesAsync(pathA, RedPngBytes);
        await File.WriteAllBytesAsync(pathB, BluePngBytes);

        using var watcher = new GmodProcessWatcher();
        var pending = new PendingChangeManager(manager, manager.GetManagerPath());
        using var viewModel = new AssetItemViewModel(asset, manager, pending, watcher);
        await viewModel.PendingImageLoadTask;

        // 1. Slow decode A superseded by fast decode B -> B stays, stale A bitmap is disposed.
        var decodeAGate = new TaskCompletionSource<Bitmap?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var decodeCount = 0;
        var staleBitmapA = new Bitmap(new MemoryStream(RedPngBytes));
        var freshBitmapB = new Bitmap(new MemoryStream(BluePngBytes));
        viewModel.ImageBitmapLoaderOverride = path =>
        {
            decodeCount++;
            if (string.Equals(path, pathA, StringComparison.OrdinalIgnoreCase))
            {
                return decodeAGate.Task;
            }
            return Task.FromResult<Bitmap?>(freshBitmapB);
        };

        asset.ImagePath = Path.Combine("asset-images", "a.png");
        viewModel.RefreshFromModel(asset);
        var loadATask = viewModel.PendingImageLoadTask;

        asset.ImagePath = Path.Combine("asset-images", "b.png");
        viewModel.RefreshFromModel(asset);
        await viewModel.PendingImageLoadTask;
        Assert.Same(freshBitmapB, viewModel.AssetImageBitmap);

        // Now resolve stale decode A after B has already committed.
        decodeAGate.SetResult(staleBitmapA);
        await loadATask;
        await Dispatcher.UIThread.InvokeAsync(() => { });

        Assert.Same(freshBitmapB, viewModel.AssetImageBitmap);
        var freshSaveException = Record.Exception(() =>
        {
            using var probeFresh = new MemoryStream();
            freshBitmapB.Save(probeFresh);
        });
        Assert.Null(freshSaveException);
        Assert.ThrowsAny<Exception>(() =>
        {
            using var probeStale = new MemoryStream();
            staleBitmapA.Save(probeStale);
        });

        // 2. Repeated state/name refreshes with unchanged image must NOT re-decode.
        var decodeCountBeforeStateUpdates = decodeCount;
        for (var i = 0; i < 10; i++)
        {
            asset.Name = $"Renamed {i}";
            asset.State = i % 2 == 0 ? AddonState.Disabled : AddonState.Enabled;
            viewModel.RefreshFromModel(asset);
            await viewModel.PendingImageLoadTask;
        }
        Assert.Equal(decodeCountBeforeStateUpdates, decodeCount);
        Assert.Same(freshBitmapB, viewModel.AssetImageBitmap);

        // 3. B already loaded -> A starts pending -> request returns to B before A finishes:
        //    A's generation must be invalidated so late completion of A never overwrites B.
        var pendingAGate = new TaskCompletionSource<Bitmap?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stalePendingA = new Bitmap(new MemoryStream(RedPngBytes));
        viewModel.ImageBitmapLoaderOverride = _ => pendingAGate.Task;

        asset.ImagePath = Path.Combine("asset-images", "a.png");
        viewModel.RefreshFromModel(asset);
        var inFlightATask = viewModel.PendingImageLoadTask;

        // Requesting the same in-flight key again must preserve the active PendingImageLoadTask.
        viewModel.RefreshFromModel(asset);
        Assert.Same(inFlightATask, viewModel.PendingImageLoadTask);
        Assert.False(viewModel.PendingImageLoadTask.IsCompleted);

        // Return to already-loaded B before A's decode completes.
        asset.ImagePath = Path.Combine("asset-images", "b.png");
        viewModel.RefreshFromModel(asset);
        Assert.Same(freshBitmapB, viewModel.AssetImageBitmap);

        // Late completion of invalidated decode must be discarded and disposed.
        pendingAGate.SetResult(stalePendingA);
        await inFlightATask;
        await Dispatcher.UIThread.InvokeAsync(() => { });
        Assert.Same(freshBitmapB, viewModel.AssetImageBitmap);
        Assert.ThrowsAny<Exception>(() =>
        {
            using var probe = new MemoryStream();
            stalePendingA.Save(probe);
        });

        // 4. Stale failure after image removal must NOT clobber or throw.
        var failAGate = new TaskCompletionSource<Bitmap?>(TaskCreationOptions.RunContinuationsAsynchronously);
        viewModel.ImageBitmapLoaderOverride = _ => failAGate.Task;
        asset.ImagePath = Path.Combine("asset-images", "a.png");
        viewModel.RefreshFromModel(asset);
        var failingTask = viewModel.PendingImageLoadTask;

        asset.ImagePath = null;
        viewModel.RefreshFromModel(asset);
        await viewModel.PendingImageLoadTask;
        Assert.Null(viewModel.AssetImageBitmap);

        failAGate.SetException(new IOException("Simulated stale decode failure"));
        await failingTask;
        await Dispatcher.UIThread.InvokeAsync(() => { });
        Assert.Null(viewModel.AssetImageBitmap);

        // 5. Empty (no image) -> pending decode -> revert to Empty before decode finishes:
        //    late completion must be discarded and AssetImageBitmap stays null.
        var emptyRevertGate = new TaskCompletionSource<Bitmap?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var staleAfterEmpty = new Bitmap(new MemoryStream(RedPngBytes));
        viewModel.ImageBitmapLoaderOverride = _ => emptyRevertGate.Task;
        asset.ImagePath = Path.Combine("asset-images", "a.png");
        viewModel.RefreshFromModel(asset);
        var emptyRaceTask = viewModel.PendingImageLoadTask;

        asset.ImagePath = null;
        viewModel.RefreshFromModel(asset);
        Assert.Null(viewModel.AssetImageBitmap);

        emptyRevertGate.SetResult(staleAfterEmpty);
        await emptyRaceTask;
        await Dispatcher.UIThread.InvokeAsync(() => { });
        Assert.Null(viewModel.AssetImageBitmap);
        Assert.ThrowsAny<Exception>(() =>
        {
            using var probe = new MemoryStream();
            staleAfterEmpty.Save(probe);
        });

        // 6. Editing the image file in place (timestamp/length change) DOES trigger a fresh decode.
        var updatedBitmap = new Bitmap(new MemoryStream(RedPngBytes));
        var editedDecodeCount = 0;
        viewModel.ImageBitmapLoaderOverride = _ =>
        {
            editedDecodeCount++;
            return Task.FromResult<Bitmap?>(updatedBitmap);
        };
        asset.ImagePath = Path.Combine("asset-images", "b.png");
        viewModel.RefreshFromModel(asset);
        await viewModel.PendingImageLoadTask;
        Assert.Equal(1, editedDecodeCount);
        Assert.Same(updatedBitmap, viewModel.AssetImageBitmap);

        // Touch file timestamp to simulate editing image at the same path.
        var replacementBitmap = new Bitmap(new MemoryStream(BluePngBytes));
        viewModel.ImageBitmapLoaderOverride = _ =>
        {
            editedDecodeCount++;
            return Task.FromResult<Bitmap?>(replacementBitmap);
        };
        File.SetLastWriteTimeUtc(pathB, File.GetLastWriteTimeUtc(pathB).AddSeconds(5));
        viewModel.RefreshFromModel(asset);
        await viewModel.PendingImageLoadTask;
        Assert.Equal(2, editedDecodeCount);
        Assert.Same(replacementBitmap, viewModel.AssetImageBitmap);
    }

    [AvaloniaFact]
    public async Task AssetGroupItemViewModel_StaleImageLoadDoesNotOverwriteNewerImage_AndSkipsRedundantDecodes()
    {
        using var manager = await CreateManagerAsync("100");
        var group = await manager.CreateAssetGroupAsync("ImageRaceGroup", Array.Empty<string>());
        var imageDir = Path.Combine(manager.GetManagerPath(), "asset-images");
        Directory.CreateDirectory(imageDir);
        var pathA = Path.Combine(imageDir, "group-a.png");
        var pathB = Path.Combine(imageDir, "group-b.png");
        await File.WriteAllBytesAsync(pathA, RedPngBytes);
        await File.WriteAllBytesAsync(pathB, BluePngBytes);

        using var viewModel = new AssetGroupItemViewModel(group, manager);
        await viewModel.PendingImageLoadTask;

        var decodeAGate = new TaskCompletionSource<Bitmap?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var decodeCount = 0;
        var staleBitmapA = new Bitmap(new MemoryStream(RedPngBytes));
        var freshBitmapB = new Bitmap(new MemoryStream(BluePngBytes));
        viewModel.ImageBitmapLoaderOverride = path =>
        {
            decodeCount++;
            if (string.Equals(path, pathA, StringComparison.OrdinalIgnoreCase))
            {
                return decodeAGate.Task;
            }
            return Task.FromResult<Bitmap?>(freshBitmapB);
        };

        group.ImagePath = Path.Combine("asset-images", "group-a.png");
        viewModel.RefreshFromModel(group);
        var loadATask = viewModel.PendingImageLoadTask;

        group.ImagePath = Path.Combine("asset-images", "group-b.png");
        viewModel.RefreshFromModel(group);
        await viewModel.PendingImageLoadTask;
        Assert.Same(freshBitmapB, viewModel.AssetImageBitmap);

        decodeAGate.SetResult(staleBitmapA);
        await loadATask;
        await Dispatcher.UIThread.InvokeAsync(() => { });

        Assert.Same(freshBitmapB, viewModel.AssetImageBitmap);
        Assert.ThrowsAny<Exception>(() =>
        {
            using var probe = new MemoryStream();
            staleBitmapA.Save(probe);
        });

        var countAfterCommit = decodeCount;
        for (var i = 0; i < 10; i++)
        {
            group.Memo = $"memo-{i}";
            viewModel.RefreshFromModel(group);
            await viewModel.PendingImageLoadTask;
        }
        Assert.Equal(countAfterCommit, decodeCount);

        // Already-loaded B -> pending A -> return to B before A completes -> A discarded & disposed.
        var revertGate = new TaskCompletionSource<Bitmap?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var staleRevertA = new Bitmap(new MemoryStream(RedPngBytes));
        viewModel.ImageBitmapLoaderOverride = _ => revertGate.Task;

        group.ImagePath = Path.Combine("asset-images", "group-a.png");
        viewModel.RefreshFromModel(group);
        var revertTask = viewModel.PendingImageLoadTask;
        viewModel.RefreshFromModel(group);
        Assert.Same(revertTask, viewModel.PendingImageLoadTask);
        Assert.False(viewModel.PendingImageLoadTask.IsCompleted);

        group.ImagePath = Path.Combine("asset-images", "group-b.png");
        viewModel.RefreshFromModel(group);
        Assert.Same(freshBitmapB, viewModel.AssetImageBitmap);

        revertGate.SetResult(staleRevertA);
        await revertTask;
        await Dispatcher.UIThread.InvokeAsync(() => { });
        Assert.Same(freshBitmapB, viewModel.AssetImageBitmap);
        Assert.ThrowsAny<Exception>(() =>
        {
            using var probe = new MemoryStream();
            staleRevertA.Save(probe);
        });
    }

    [AvaloniaFact]
    public async Task MainWindowViewModel_AllOffInEmptyGroupKeepsNullSelectionWithoutResurrectingHiddenAsset()
    {
        var previousLanguage = LocalizationManager.Instance.CurrentLanguage;
        var previousList = ViewModelLocator.AssetListViewModel;
        var previousGrid = ViewModelLocator.AddonGridViewModel;
        try
        {
            LocalizationManager.Instance.ChangeLanguage("en-US");
            using var manager = await CreateManagerAsync("100", "200");
            var emptyGroup = await manager.CreateAssetGroupAsync("Empty Group", Array.Empty<string>());
            using var watcher = new GmodProcessWatcher();
            var pending = new PendingChangeManager(manager, manager.GetManagerPath());
            var dialogs = new ConfirmingDialogService();
            using var main = new MainWindowViewModel(
                manager,
                watcher,
                pending,
                undoDialogs: dialogs,
                initialSettings: new AppSettings { CollapseGmodDisabledAddons = true });

            await main.InitializeAsync();
            // Browse the left pane into the empty group while the grid still displays Subscribe,
            // simulating an out-of-container CurrentAsset before AllOff runs.
            Assert.NotNull(main.AddonGridViewModel.CurrentAsset);
            Assert.Equal(SystemAssetDefinitions.SubscribeId, main.AddonGridViewModel.CurrentAsset!.Id);
            main.AssetListViewModel.BrowseAddonDropDestinations(emptyGroup.Id);
            Assert.Equal(emptyGroup.Id, main.AssetListViewModel.CurrentGroupId);
            Assert.NotNull(main.AddonGridViewModel.CurrentAsset);

            await ExecuteAsync(main.AllOffCommand);

            Assert.Null(main.AssetListViewModel.SelectedAsset);
            Assert.Null(main.AddonGridViewModel.CurrentAsset);
            Assert.Contains("0 enabled", main.AddonStatistics, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            LocalizationManager.Instance.ChangeLanguage(previousLanguage);
            ViewModelLocator.AssetListViewModel = previousList;
            ViewModelLocator.AddonGridViewModel = previousGrid;
        }
    }

    [Fact]
    public async Task AssetListViewModel_RefreshAssetStatesRebuildsOnContainerMoveAndChildGroupSwap()
    {
        using var manager = await CreateManagerAsync("100");
        await manager.SetMaxNestedGroupDepthAsync(2);
        var assetA = await manager.CreateAssetAsync("Asset A");
        var assetB = await manager.CreateAssetAsync("Asset B");
        var groupA = await manager.CreateAssetGroupAsync("Group A", [assetA.Id]);
        var groupB = await manager.CreateAssetGroupAsync("Group B", [assetB.Id]);
        var child1 = await manager.CreateAssetGroupAsync("Child 1", groupA.Id, null, null);
        var child2 = await manager.CreateAssetGroupAsync("Child 2", groupB.Id, null, null);

        using var watcher = new GmodProcessWatcher();
        var pending = new PendingChangeManager(manager, manager.GetManagerPath());
        using var assetList = new AssetListViewModel(
            manager,
            pending,
            watcher,
            new AppSettings { CollapseGmodDisabledAddons = true });
        assetList.LoadAssets();
        assetList.NavigateToGroup(groupA.Id);

        Assert.Contains(assetList.Entries, entry => entry.IsAsset && entry.Id == assetA.Id);
        Assert.Contains(assetList.Entries, entry => entry.IsGroup && entry.Id == child1.Id);
        Assert.Equal(assetA.Id, assetList.SelectedAsset?.Id);

        // Move assetA from Group A to Group B without changing total asset count or IDs.
        await manager.MoveAssetToGroupAsync(assetA.Id, groupB.Id);
        assetList.RefreshAssetStates();

        Assert.DoesNotContain(assetList.Entries, entry => entry.IsAsset && entry.Id == assetA.Id);
        Assert.Null(assetList.SelectedAsset);
        Assert.False(assetList.HasDirectAssetInCurrentGroup);

        // Swap child groups so visible group count in Group A stays 1, but the child ID changes.
        await manager.MoveAssetGroupAsync(child1.Id, groupB.Id);
        await manager.MoveAssetGroupAsync(child2.Id, groupA.Id);
        assetList.RefreshAssetStates();

        var visibleGroup = Assert.Single(assetList.Entries, entry => entry.IsGroup);
        Assert.Equal(child2.Id, visibleGroup.Id);
    }

    [Fact]
    public async Task AssetListViewModel_DisposeBlocksSubsequentLoadAndNavigation()
    {
        using var manager = await CreateManagerAsync("100");
        var group = await manager.CreateAssetGroupAsync("Disposable Group", Array.Empty<string>());
        using var watcher = new GmodProcessWatcher();
        var pending = new PendingChangeManager(manager, manager.GetManagerPath());

        var assetList = new AssetListViewModel(
            manager,
            pending,
            watcher,
            new AppSettings { CollapseGmodDisabledAddons = true });
        assetList.LoadAssets();
        Assert.NotEmpty(assetList.Assets);
        Assert.NotEmpty(assetList.Entries);

        assetList.Dispose();
        Assert.Empty(assetList.Assets);
        Assert.Empty(assetList.Entries);

        // Post-dispose entrypoints must remain strict no-ops.
        assetList.LoadAssets();
        assetList.RefreshAssetStates();
        assetList.RefreshGmodDisabledAsset();
        assetList.NavigateToGroup(group.Id);
        assetList.Dispose();

        Assert.Empty(assetList.Assets);
        Assert.Empty(assetList.Entries);
    }

    [Fact]
    public async Task AddonItemViewModel_NotesStayIsolatedInManagerPath_AndMatchesFilterUsesOrdinalIgnoreCase()
    {
        using var manager = await CreateManagerAsync("999000111");
        var addonModel = new WorkshopAddon
        {
            Id = "999000111",
            Title = "Industrial Crane Pack",
            Author = "Tester",
            Description = "Heavy LIFTING tools",
            FolderPath = string.Empty,
            NeedsTitleUpdate = false
        };

        using (var vm = new AddonItemViewModel(addonModel, manager))
        {
            vm.Notes = "Isolated wave2 note";
            await ExecuteAsync(vm.SaveNotesCommand);

            var expectedNotesFile = Path.Combine(manager.GetManagerPath(), "notes", "999000111.txt");
            Assert.True(File.Exists(expectedNotesFile));
            Assert.Equal("Isolated wave2 note", await File.ReadAllTextAsync(expectedNotesFile));

            // Culture-insensitive OrdinalIgnoreCase matching (including Turkish I/i edge case).
            var previousCulture = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = new CultureInfo("tr-TR");
                Assert.True(vm.MatchesFilter("industrial"));
                Assert.True(vm.MatchesFilter("LIFTING"));
                Assert.True(vm.MatchesFilter("lifting"));
                Assert.True(vm.MatchesFilter("999000111"));
                Assert.False(vm.MatchesFilter("nonexistent-token"));
            }
            finally
            {
                CultureInfo.CurrentCulture = previousCulture;
            }
        }

        // Fresh AddonItemViewModel reloads saved note from manager path during LoadDetails
        // and raises localized file-metadata properties on language change.
        var previousLanguage = LocalizationManager.Instance.CurrentLanguage;
        try
        {
            using var reloadedVm = new AddonItemViewModel(addonModel, manager);
            await reloadedVm.LoadDetailsBackgroundAsync();
            Assert.Equal("Isolated wave2 note", reloadedVm.Notes);

            var changedProperties = new HashSet<string>(StringComparer.Ordinal);
            reloadedVm.PropertyChanged += (_, args) =>
            {
                if (!string.IsNullOrEmpty(args.PropertyName))
                {
                    changedProperties.Add(args.PropertyName);
                }
            };

            var nextLanguage = previousLanguage.StartsWith("ja", StringComparison.OrdinalIgnoreCase)
                ? "en-US"
                : "ja-JP";
            LocalizationManager.Instance.ChangeLanguage(nextLanguage);

            Assert.Contains(nameof(AddonItemViewModel.FileSizeText), changedProperties);
            Assert.Contains(nameof(AddonItemViewModel.LastModifiedText), changedProperties);
            Assert.Contains(nameof(AddonItemViewModel.IsGmaFileText), changedProperties);
        }
        finally
        {
            LocalizationManager.Instance.ChangeLanguage(previousLanguage);
        }
    }

    [AvaloniaFact]
    public async Task AddonGridViewModel_SortSettingsStayIsolatedInManagerPath_AndDisposeDuringRangeLoadIsSafe()
    {
        using var manager = await CreateManagerAsync("100", "200");
        using var watcher = new GmodProcessWatcher();
        var pending = new PendingChangeManager(manager, manager.GetManagerPath());

        using var grid = new AddonGridViewModel(manager, pending, watcher);
        grid.SelectedSortModeIndex = (int)AddonSortMode.Name;

        var expectedSortSettingsPath = Path.Combine(manager.GetManagerPath(), "addon-sort.json");
        Assert.True(File.Exists(expectedSortSettingsPath));

        await grid.LoadAddonsAsync();
        var rangeTask = grid.LoadVisibleRangeAsync(0, 10, allowRemote: false);
        grid.Dispose();
        await rangeTask;
    }

    private async Task<AddonManager> CreateManagerAsync(params string[] subscribedIds)
    {
        var instanceRoot = Path.Combine(rootPath, Guid.NewGuid().ToString("N"));
        var workshopPath = Path.Combine(instanceRoot, "steamapps", "workshop", "content", "4000");
        var appDataPath = Path.Combine(instanceRoot, "appdata");
        var gmodPath = Path.Combine(instanceRoot, "steamapps", "common", "GarrysMod");
        var manifestPath = Path.Combine(instanceRoot, "steamapps", "workshop", "appworkshop_4000.acf");
        Directory.CreateDirectory(workshopPath);
        Directory.CreateDirectory(appDataPath);
        Directory.CreateDirectory(Path.Combine(gmodPath, "garrysmod", "cfg"));

        var details = string.Join(Environment.NewLine, subscribedIds.Select(id =>
            $"    \"{id}\"\n    {{\n      \"subscribedby\" \"76561198000000000\"\n    }}"));
        var installed = string.Join(Environment.NewLine, subscribedIds.Select(id =>
            $"    \"{id}\"\n    {{\n      \"size\" \"1\"\n    }}"));
        await File.WriteAllTextAsync(
            manifestPath,
            $"\"AppWorkshop\"\n{{\n  \"WorkshopItemDetails\"\n  {{\n{details}\n  }}\n  \"WorkshopItemsInstalled\"\n  {{\n{installed}\n  }}\n}}\n");

        var manager = new AddonManager(new AddonManagerOptions
        {
            CustomWorkshopPath = workshopPath,
            CustomAppDataPath = appDataPath,
            CustomGmodInstallPath = gmodPath,
            CustomWorkshopCacheFilePaths = [manifestPath],
            DisableCacheScan = true,
            DisableMode = DisableMode.Soft,
            ScanCacheTtl = TimeSpan.Zero
        });
        await manager.InitializeAsync();
        return manager;
    }

    private static async Task ExecuteAsync(ReactiveCommand<Unit, Unit> command)
    {
        var completion = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var execution = command.Execute().Subscribe(
            _ => { },
            completion.SetException,
            () => completion.SetResult(true));
        await completion.Task;
    }

    public void Dispose()
    {
        if (Directory.Exists(rootPath))
        {
            try
            {
                Directory.Delete(rootPath, recursive: true);
            }
            catch
            {
                // Ignore transient cleanup locks in temp folder.
            }
        }
    }

    private sealed class ConfirmingDialogService : IDialogService
    {
        public Task ShowErrorAsync(string title, string message) => Task.CompletedTask;
        public Task ShowInfoAsync(string title, string message) => Task.CompletedTask;
        public Task ShowWarningAsync(string title, string message) => Task.CompletedTask;
        public Task ShowMessageAsync(string title, string message) => Task.CompletedTask;
        public Task<bool> ShowConfirmAsync(string title, string message) => Task.FromResult(true);
    }
}
