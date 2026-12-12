using GmodAddonManager.Core.Models;
using GmodAddonManager.Core.Services;

namespace GmodAddonManager.Core.Tests;

public sealed partial class AddonManagerWorkflowTests
{
    [Fact]
    public async Task EnvironmentUsesCurrentMountFileAndSubscriptionsWithoutApplyingOrSaving()
    {
        using var manager = await CreateInitializedManager();
        var store = new GmodAddonStateStore(gmodRootPath);
        store.WriteDisabledIds(["200", "999"]);
        var config = manager.GetConfiguration();
        AddKnownAddon(manager, "100");
        var date = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        config.AddonMetadata["100"].WorkshopUpdatedAtUtc = date;
        await manager.SaveConfigurationImmediatelyAsync();
        var profile = Path.Combine(appDataPath, "config.json");
        var before = File.ReadAllBytes(profile);
        var runtime = File.ReadAllBytes(noMountPath);
        var environment = manager.ReadAddonEnvironment();
        Assert.Equal(1, environment.MismatchCount);
        Assert.Equal(["100"], environment.Enabled.Keys);
        Assert.Equal(date, environment.Enabled["100"]);
        Assert.All(environment.Compare(environment.Enabled), d => Assert.Equal(EnvironmentDifference.Same, d.Difference));
        var other = new Dictionary<string, DateTime?> { ["200"] = null, ["300"] = null };
        var diff = environment.Compare(other).ToDictionary(d => d.Id, d => d.Difference);
        Assert.Equal(EnvironmentDifference.Disabled, diff["200"]);
        Assert.Equal(EnvironmentDifference.Extra, diff["100"]);
        Assert.Equal(EnvironmentDifference.NotSubscribed, diff["300"]);
        Assert.Equal(runtime, File.ReadAllBytes(noMountPath));
        Assert.Equal(before, File.ReadAllBytes(profile));
        File.WriteAllText(noMountPath, "malformed");
        Assert.Throws<InvalidDataException>(() => manager.ReadAddonEnvironment());
        File.Move(workshopManifestPath, workshopManifestPath + ".offline");
        Assert.Throws<InvalidOperationException>(() => manager.ReadAddonEnvironment());
    }

    [Fact]
    public async Task EnvironmentTreatsZeroTimestampsAsUnknownAndUsesValidMetadata()
    {
        using var manager = await CreateInitializedManager();
        AddKnownAddon(manager, "100");
        AddKnownAddon(manager, "200");
        var date = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        manager.GetConfiguration().AddonMetadata["100"].WorkshopUpdatedAtUtc = date;
        manager.GetConfiguration().AddonMetadata["200"].WorkshopUpdatedAtUtc = DateTime.UnixEpoch;
        File.WriteAllText(workshopManifestPath, """
            "AppWorkshop" {
                "WorkshopItemDetails" {
                    "100" { "timeupdated" "0" "subscribedby" "101" }
                    "200" { "timeupdated" "0" "subscribedby" "101" }
                }
                "WorkshopItemsInstalled" { "100" { "size" "1" } "200" { "size" "1" } }
            }
            """);
        var environment = manager.ReadAddonEnvironment();
        Assert.Equal(date, environment.Enabled["100"]);
        Assert.Null(environment.Enabled["200"]);
        Assert.Contains(environment.Compare(environment.Enabled),
            d => d.Id == "200" && d.Difference == EnvironmentDifference.DateUnknown);
    }

    [Fact]
    public async Task EnvironmentSeparatesNewSubscriptionUpdateUnknownAndPendingDownload()
    {
        using var manager = await CreateInitializedManager();
        AddKnownAddon(manager, "100");
        var date = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        manager.GetConfiguration().AddonMetadata["100"].WorkshopUpdatedAtUtc = date;
        File.WriteAllText(workshopManifestPath, """
            "AppWorkshop"
            {
                "WorkshopItemDetails"
                {
                    "100" { "subscribedby" "101" }
                    "200" { "subscribedby" "101" }
                    "300" { "subscribedby" "101" }
                }
                "WorkshopItemsInstalled"
                {
                    "100" { "size" "1" }
                    "200" { "size" "1" }
                }
            }
            """);
        var reference = new Dictionary<string, DateTime?> { ["100"] = date.AddDays(-1), ["200"] = date, ["300"] = null };
        var diff = manager.ReadAddonEnvironment().Compare(reference).ToDictionary(d => d.Id, d => d.Difference);
        Assert.Equal(EnvironmentDifference.Updated, diff["100"]);
        Assert.Equal(EnvironmentDifference.DateUnknown, diff["200"]);
        Assert.Equal(EnvironmentDifference.DownloadPending, diff["300"]);
    }
}
