using GmodAddonManager.Core.Models;
using GmodAddonManager.Core.Services;

namespace GmodAddonManager.Core.Tests;

public sealed partial class AddonManagerWorkflowTests
{
    [Fact]
    public async Task EnvironmentRestorePreservesLaterAndUnknownIdsAndDoesNotRewriteAssets()
    {
        using var manager = await CreateInitializedManager();
        var store = new GmodAddonStateStore(gmodRootPath);
        WorkshopManifestTestData.Write(rootPath, "100", "200", "300", "400");
        store.WriteDisabledIds(["100", "300", "999"]);
        await manager.RefreshGmodDisabledAddonsFromRuntimeAsync();
        var actual = manager.ReadAddonEnvironment();
        // Missing downloads only matter for previously enabled addons. A removed
        // subscription that was already off must not enter the resubscribe list.
        var plan = new EnvironmentRestore(actual, ["100", "500"], ["200", "600"]);
        Assert.Equal(["500"], plan.Missing);
        Assert.Equal(["300", "400"], plan.Added.Order());
        var system = manager.GetConfiguration().Assets.Single(a => a.Id == SystemAssetDefinitions.GmodDisabledId);
        var before = system.Addons.ToList();
        AddonEnvironment? backup = null;
        Assert.True(await manager.TryRestoreEnvironmentAsync(plan, e => backup = e));
        Assert.Equal(["200", "400"], backup!.Enabled.Keys.Order());
        Assert.Equal(["200", "300", "999"], store.GetDisabledIds().Order());
        await manager.RefreshGmodDisabledAddonsFromRuntimeAsync();
        Assert.Equal(before, system.Addons);
        Assert.Null(manager.GetConfiguration().PendingGamRuntimeWrite);
        Assert.False(await manager.TryRestoreEnvironmentAsync(plan, _ => Assert.Fail("stale preview")));
    }

    [Theory]
    [InlineData("pending")]
    [InlineData("running")]
    [InlineData("subscription")]
    [InlineData("runtime")]
    [InlineData("after-backup")]
    [InlineData("backup-failed")]
    public async Task EnvironmentRestoreRequiresTheReviewedStateAndADurableBackup(string situation)
    {
        using var manager = await CreateInitializedManager();
        var pending = new PendingChangeManager(manager, manager.GetManagerPath());
        var plan = new EnvironmentRestore(manager.ReadAddonEnvironment(), [], ["100"]);
        var store = new GmodAddonStateStore(gmodRootPath);
        if (situation == "pending") pending.QueueApplyStates();
        if (situation == "running") manager.GmodRunningProvider = () => true;
        if (situation == "subscription") WorkshopManifestTestData.Write(rootPath, "100", "200", "300");
        if (situation == "runtime") store.WriteDisabledIds(["200", "999"]);
        var before = File.ReadAllBytes(noMountPath);
        int backups = 0;
        void Backup(AddonEnvironment current)
        {
            backups++;
            if (situation == "backup-failed") throw new IOException("storage failure");
            if (situation == "after-backup") manager.GmodRunningProvider = () => true;
        }
        if (situation == "backup-failed")
            await Assert.ThrowsAsync<IOException>(() => manager.TryRestoreEnvironmentAsync(plan, Backup));
        else
            Assert.False(await manager.TryRestoreEnvironmentAsync(plan, Backup));
        Assert.Equal(situation is "backup-failed" or "after-backup" ? 1 : 0, backups);
        Assert.Equal(before, File.ReadAllBytes(noMountPath));
        Assert.Equal(situation == "pending", pending.HasPendingChanges());
    }

    [Fact]
    public async Task AllOffIncludesAnAddonReenabledFromHistoryWhenSourcesWereAlreadyOff()
    {
        using var manager = await CreateInitializedManager();
        await manager.SetAllOffAsync();
        var plan = new EnvironmentRestore(manager.ReadAddonEnvironment(), ["100"], ["200"]);
        Assert.True(await manager.TryRestoreEnvironmentAsync(plan, _ => { }));
        Assert.True(manager.ReadAddonEnvironment().Items["100"].Enabled);
        var preview = manager.PreviewAllOff();
        Assert.Equal(0, preview.Assets);
        Assert.Equal(1, preview.Off);
        Assert.True(await manager.TrySetAllOffAsync(preview));
        Assert.False(manager.ReadAddonEnvironment().Items["100"].Enabled);
    }

    [Fact]
    public async Task EnvironmentRestoreInterruptedBeforeWriteNeverQueuesAnAssetReapply()
    {
        using var manager = await CreateInitializedManager();
        var pending = new PendingChangeManager(manager, manager.GetManagerPath());
        var config = manager.GetConfiguration();
        config.PendingGamRuntimeWrite = new PendingGamRuntimeWrite
        {
            OperationId = Guid.NewGuid().ToString("N"),
            StateStorePath = noMountPath,
            TargetStates = new() { ["100"] = false },
            PreviousStates = new() { ["100"] = true },
            IsOneTimeApply = true
        };
        await manager.SaveConfigurationImmediatelyAsync();
        var before = File.ReadAllBytes(noMountPath);
        await manager.RefreshGmodDisabledAddonsFromRuntimeAsync();
        Assert.Null(config.PendingGamRuntimeWrite);
        Assert.False(pending.HasPendingChanges());
        Assert.Equal(before, File.ReadAllBytes(noMountPath));
    }
}
