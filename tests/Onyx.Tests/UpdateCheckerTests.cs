using Onyx.Core.Updates;

namespace Onyx.Tests;

public class UpdateCheckerTests
{
    private static string Release(string tag, bool draft = false, bool prerelease = false, params string[] assets) =>
        $$"""
        {
          "tag_name": "{{tag}}",
          "draft": {{(draft ? "true" : "false")}},
          "prerelease": {{(prerelease ? "true" : "false")}},
          "html_url": "https://evil.example/release",
          "assets": [{{string.Join(",", assets.Select(a => $$"""{"name":"{{a}}","browser_download_url":"https://evil.example/{{a}}"}"""))}}]
        }
        """;

    private static readonly string[] BothAssets = ["Onyx-0.5.0-win-x64.zip", "Onyx-0.5.0-win-x64-lite.zip"];

    [Fact]
    public void NewerRelease_FullBuild_LinksToFullArchive()
    {
        var info = UpdateChecker.Parse(Release("v0.5.0", assets: BothAssets), new Version(0, 4, 0, 0), lite: false);
        Assert.NotNull(info);
        Assert.Equal(new Version(0, 5, 0), info!.Version);
        Assert.Equal("https://github.com/Ango1eiro/Onyx/releases/download/v0.5.0/Onyx-0.5.0-win-x64.zip", info.DownloadUrl);
        Assert.Equal("https://github.com/Ango1eiro/Onyx/releases/tag/v0.5.0", info.ReleaseUrl);
    }

    [Fact]
    public void NewerRelease_LiteBuild_LinksToLiteArchive()
    {
        var info = UpdateChecker.Parse(Release("v0.5.0", assets: BothAssets), new Version(0, 4, 0), lite: true);
        Assert.Equal("https://github.com/Ango1eiro/Onyx/releases/download/v0.5.0/Onyx-0.5.0-win-x64-lite.zip", info!.DownloadUrl);
    }

    [Fact]
    public void LinksNeverComeFromResponse()
    {
        var info = UpdateChecker.Parse(Release("v0.5.0", assets: BothAssets), new Version(0, 4, 0), lite: false);
        Assert.DoesNotContain("evil", info!.DownloadUrl);
        Assert.DoesNotContain("evil", info.ReleaseUrl);
    }

    [Fact]
    public void MissingAsset_FallsBackToReleasePage()
    {
        var info = UpdateChecker.Parse(Release("v0.5.0", assets: "Onyx-0.5.0-win-x64.zip"), new Version(0, 4, 0), lite: true);
        Assert.Equal(info!.ReleaseUrl, info.DownloadUrl);
    }

    [Theory]
    [InlineData("v0.4.0")]
    [InlineData("v0.3.9")]
    [InlineData("v0.1.0")]
    public void SameOrOlder_NoUpdate(string tag) =>
        Assert.Null(UpdateChecker.Parse(Release(tag, assets: BothAssets), new Version(0, 4, 0, 0), lite: false));

    [Fact]
    public void ComparesNumerically() =>
        Assert.NotNull(UpdateChecker.Parse(Release("v0.10.0"), new Version(0, 9, 0), lite: false));

    [Fact]
    public void DraftOrPrerelease_NoUpdate()
    {
        Assert.Null(UpdateChecker.Parse(Release("v9.0.0", draft: true), new Version(0, 4, 0), lite: false));
        Assert.Null(UpdateChecker.Parse(Release("v9.0.0", prerelease: true), new Version(0, 4, 0), lite: false));
    }

    [Theory]
    [InlineData("0.5.0")]
    [InlineData("v0.5")]
    [InlineData("v0.5.0-beta")]
    [InlineData("v0.5.0/../../x")]
    [InlineData("v999999.0.0")]
    [InlineData("")]
    public void UnexpectedTag_NoUpdate(string tag) =>
        Assert.Null(UpdateChecker.Parse(Release(tag), new Version(0, 4, 0), lite: false));

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"tag_name": 5}""")]
    [InlineData("""{"message": "API rate limit exceeded"}""")]
    public void BadResponse_NoUpdate(string json) =>
        Assert.Null(UpdateChecker.Parse(json, new Version(0, 4, 0), lite: false));
}
