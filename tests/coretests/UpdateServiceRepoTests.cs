using LoopDPI.Core;
using Xunit;

namespace LoopDPI.Core.Tests;

public class UpdateServiceRepoTests
{
    [Theory]
    [InlineData("owner/repo", "owner/repo")]
    [InlineData("  owner/repo  ", "owner/repo")]
    [InlineData("owner/repo.git", "owner/repo")]
    [InlineData("Owner/Repo.GIT", "Owner/Repo")]
    [InlineData("https://github.com/owner/repo", "owner/repo")]
    [InlineData("https://github.com/owner/repo/", "owner/repo")]
    [InlineData("https://www.github.com/owner/repo.git", "owner/repo")]
    [InlineData("http://github.com/owner/repo.git/", "owner/repo")]
    [InlineData("HTTPS://GITHUB.COM/Owner/Repo", "Owner/Repo")]
    [InlineData("my-org/my.repo_1", "my-org/my.repo_1")]
    [InlineData("a/b", "a/b")]
    public void NormalizeUpdateRepo_AcceptsOwnerRepoAndGitHubUrls(string input, string expected)
    {
        Assert.Equal(expected, UpdateService.NormalizeUpdateRepo(input));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("owner")]
    [InlineData("/repo")]
    [InlineData("owner/")]
    [InlineData("owner/repo/extra")]
    [InlineData("owner//repo")]
    [InlineData("https://gitlab.com/owner/repo")]
    [InlineData("https://github.com.evil.com/owner/repo")]
    [InlineData("git@github.com:owner/repo.git")]
    [InlineData("owner/repo name")]
    [InlineData("owner/name with space")]
    [InlineData("-owner/repo")]
    [InlineData(".owner/repo")]
    [InlineData("owner/.")]
    [InlineData("owner/..")]
    [InlineData("owner/repo?tab=readme")]
    [InlineData("https://github.com/owner")]
    public void NormalizeUpdateRepo_RejectsInvalidInput(string? input)
    {
        Assert.Equal("", UpdateService.NormalizeUpdateRepo(input));
    }

    [Fact]
    public void ResolveUpdateRepo_EnvBeatsSettingAndDefault()
    {
        Assert.Equal("env-org/env-repo",
            UpdateService.ResolveUpdateRepo("Loopayeh/pkg-sender", "setting-org/setting-repo", "env-org/env-repo"));
        Assert.Equal("env-org/env-repo",
            UpdateService.ResolveUpdateRepo("Loopayeh/pkg-sender", "setting-org/setting-repo",
                "https://github.com/env-org/env-repo.git"));
    }

    [Fact]
    public void ResolveUpdateRepo_InvalidEnvFallsBackToSetting()
    {
        Assert.Equal("setting-org/setting-repo",
            UpdateService.ResolveUpdateRepo("Loopayeh/pkg-sender", "setting-org/setting-repo", "not a repo"));
        Assert.Equal("setting-org/setting-repo",
            UpdateService.ResolveUpdateRepo("Loopayeh/pkg-sender", "setting-org/setting-repo", ""));
        Assert.Equal("setting-org/setting-repo",
            UpdateService.ResolveUpdateRepo("Loopayeh/pkg-sender", "setting-org/setting-repo", null));
    }

    [Fact]
    public void ResolveUpdateRepo_InvalidSettingFallsBackToDefault()
    {
        Assert.Equal("Loopayeh/pkg-sender",
            UpdateService.ResolveUpdateRepo("Loopayeh/pkg-sender", "bad", "also bad"));
        Assert.Equal("Loopayeh/pkg-sender",
            UpdateService.ResolveUpdateRepo("Loopayeh/pkg-sender", "", null));
        Assert.Equal("Loopayeh/pkg-sender",
            UpdateService.ResolveUpdateRepo("Loopayeh/pkg-sender", null, null));
    }

    [Fact]
    public void ResolveUpdateRepo_SettingNormalizedWhenNoValidEnv()
    {
        Assert.Equal("setting-org/setting-repo",
            UpdateService.ResolveUpdateRepo("Loopayeh/pkg-sender",
                "https://www.github.com/setting-org/setting-repo.git/", "??"));
    }
}
