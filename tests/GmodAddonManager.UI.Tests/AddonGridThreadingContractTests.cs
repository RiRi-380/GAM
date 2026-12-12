using System.Runtime.CompilerServices;

namespace GmodAddonManager.UI.Tests;

public sealed class AddonGridThreadingContractTests
{
    [Fact]
    public void ScrollObservationDoesNotAccessAvaloniaStateAfterBackgroundThrottle()
    {
        var source = ReadRepositoryFile(
            "src",
            "GmodAddonManager.UI",
            "Views",
            "AddonGridView.axaml.cs");

        Assert.DoesNotContain(".Throttle(", source, StringComparison.Ordinal);
        Assert.DoesNotContain("OnScrollChanged", source, StringComparison.Ordinal);
        Assert.Contains("Dispatcher.UIThread.InvokeAsync", source, StringComparison.Ordinal);
    }

    [Fact]
    public void SearchBoxBindsDirectlyToTheSingleDebouncedUiFilter()
    {
        var window = ReadRepositoryFile("src", "GmodAddonManager.UI", "Views", "MainWindow.axaml");
        Assert.Contains("Text=\"{Binding AddonGridViewModel.FilterText, Mode=TwoWay}\"", window);
        var grid = ReadRepositoryFile("src", "GmodAddonManager.UI", "ViewModels", "AddonGridViewModel.cs");
        var start = grid.IndexOf("this.WhenAnyValue(x => x.FilterText)", StringComparison.Ordinal);
        var end = grid.IndexOf(".Subscribe(", start, StringComparison.Ordinal);
        var chain = grid[start..end];
        Assert.Equal(2, chain.Split(".Throttle(", StringSplitOptions.None).Length);
        Assert.True(chain.IndexOf(".ObserveOn(RxApp.MainThreadScheduler)", StringComparison.Ordinal) >
                    chain.IndexOf(".Throttle(", StringComparison.Ordinal));
    }

    private static string ReadRepositoryFile(
        string segment,
        string segment2,
        string segment3,
        string segment4,
        [CallerFilePath] string sourceFilePath = "")
    {
        var segments = new[] { segment, segment2, segment3, segment4 };
        var directory = new FileInfo(sourceFilePath).Directory;

        while (directory is not null)
        {
            var candidate =
                Path.Combine(new[] { directory.FullName }.Concat(segments).ToArray());
            if (File.Exists(candidate))
            {
                return File.ReadAllText(candidate);
            }

            directory = directory.Parent;
        }

        throw new FileNotFoundException(
            $"Could not find repository file: {Path.Combine(segments)}",
            Path.Combine(segments));
    }
}
