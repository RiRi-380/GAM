using System.Globalization;
using GmodAddonManager.Core.Services;

namespace GmodAddonManager.Core.Tests;

public sealed class AddonBisectionTests
{
    [Fact]
    public void TrialsUseDistinctNumericIdsRegardlessOfInputOrder()
    {
        var input = new[] { "10", "2", "1", "10", "02", "100" };
        var search = new AddonBisection(input);
        var reversed = new AddonBisection(input.Reverse());
        input[0] = "99";

        Assert.Equal(new[] { "1", "2", "10", "100" }, search.Candidates);
        Assert.Equal(new[] { "1", "2" }, search.DisabledForTrial);
        Assert.Equal(search.Candidates, reversed.Candidates);
        Assert.Equal(search.DisabledForTrial, reversed.DisabledForTrial);
    }

    [Fact]
    public void OddCountTrialsDisableOnlyTheCurrentHalfFromTheOriginalConfiguration()
    {
        var search = new AddonBisection(["1", "2", "3", "4", "5", "6", "7"]);
        Assert.Equal(1, search.Step);
        Assert.Equal(new[] { "1", "2", "3" }, search.DisabledForTrial);

        search.Answer(reproduced: true);
        Assert.Equal(2, search.Step);
        Assert.Equal(new[] { "4", "5", "6", "7" }, search.Candidates);
        Assert.Equal(new[] { "4", "5" }, search.DisabledForTrial);

        search.Answer(reproduced: false);
        Assert.Equal(3, search.Step);
        Assert.Equal(new[] { "4", "5" }, search.Candidates);
        Assert.Equal("4", Assert.Single(search.DisabledForTrial));

        search.Answer(reproduced: true);
        Assert.True(search.Finished);
        Assert.Equal("5", Assert.Single(search.Candidates));
        Assert.Empty(search.DisabledForTrial);
    }

    [Fact]
    public void BackRestoresPreviousTrialsAndAllowsChangingAnAnswer()
    {
        var search = new AddonBisection(["1", "2", "3"]);
        Assert.False(search.Back());
        search.Answer(reproduced: true);
        search.Answer(reproduced: false);
        Assert.Equal("2", Assert.Single(search.Candidates));
        Assert.Throws<InvalidOperationException>(() => search.Answer(reproduced: true));

        Assert.True(search.Back());
        Assert.False(search.Finished);
        Assert.Equal(2, search.Step);
        Assert.Equal(new[] { "2", "3" }, search.Candidates);
        Assert.Equal("2", Assert.Single(search.DisabledForTrial));
        search.Answer(reproduced: true);
        Assert.Equal("3", Assert.Single(search.Candidates));

        Assert.True(search.Back());
        Assert.True(search.Back());
        Assert.False(search.Back());
        Assert.Equal(1, search.Step);
        Assert.Equal(new[] { "1", "2", "3" }, search.Candidates);
        Assert.Equal("1", Assert.Single(search.DisabledForTrial));
        search.Answer(reproduced: false);
        Assert.Equal("1", Assert.Single(search.Candidates));
    }

    [Fact]
    public void EverySingleCauseAmong1024IdsIsFoundInTenAnswers()
    {
        var ids = Enumerable.Range(1, 1024).Select(i => i.ToString(CultureInfo.InvariantCulture)).ToArray();
        var search = new AddonBisection(ids);
        foreach (var cause in ids)
        {
            for (var trial = 0; trial < 10; trial++)
            {
                Assert.Equal(512 >> trial, search.DisabledForTrial.Count);
                search.Answer(reproduced: !search.DisabledForTrial.Contains(cause));
            }

            Assert.True(search.Finished);
            Assert.Equal(cause, Assert.Single(search.Candidates));
            Assert.Empty(search.DisabledForTrial);
            for (var trial = 0; trial < 10; trial++)
            {
                Assert.True(search.Back());
            }
        }
    }

    [Fact]
    public void OneDistinctIdStartsFinished()
    {
        const string maximum = "18446744073709551615";
        var search = new AddonBisection([maximum, maximum]);
        Assert.True(search.Finished);
        Assert.Equal(1, search.Step);
        Assert.Equal(maximum, Assert.Single(search.Candidates));
        Assert.Empty(search.DisabledForTrial);
        Assert.False(search.Back());
        Assert.Throws<InvalidOperationException>(() => search.Answer(reproduced: false));
    }

    [Fact]
    public void RequiresANonEmptyCollection()
    {
        Assert.Throws<ArgumentNullException>(() => new AddonBisection(null!));
        Assert.Throws<ArgumentException>(() => new AddonBisection([]));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("000")]
    [InlineData("-1")]
    [InlineData("+1")]
    [InlineData(" 1")]
    [InlineData("1 ")]
    [InlineData("1\0")]
    [InlineData("１２")]
    [InlineData("local")]
    [InlineData("18446744073709551616")]
    public void RejectsInvalidIdsEvenWhenMixedWithValidIds(string? invalid)
    {
        Assert.Throws<ArgumentException>(() => new AddonBisection(["1", invalid!]));
    }
}
