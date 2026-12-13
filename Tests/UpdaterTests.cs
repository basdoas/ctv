using Xunit;
using Ctv;

namespace ctv.Tests;

public class UpdaterTests
{
    [Fact]
    public void ParseTag_ValidTags_NormalizesThreeParts()
    {
        Assert.Equal(new Version(0, 9, 0), Updater.ParseTag("v0.9.0"));
        Assert.Equal(new Version(1, 2, 3), Updater.ParseTag("1.2.3-beta+abc"));
    }

    [Fact]
    public void ParseTag_Invalid_ReturnsNull()
    {
        Assert.Null(Updater.ParseTag("garbage"));
        Assert.Null(Updater.ParseTag(""));
    }

    [Fact]
    public void IsNewer_ComparesCorrectly()
    {
        Assert.True(Updater.IsNewer(new Version(0, 9, 0), new Version(0, 8, 0)));
        Assert.False(Updater.IsNewer(new Version(0, 8, 0), new Version(0, 8, 0)));
        Assert.False(Updater.IsNewer(new Version(0, 7, 0), new Version(0, 8, 0)));
    }

    [Fact]
    public void ExpectedHash_ParsesStandardAndAsteriskFormats()
    {
        Assert.Equal("abc123", Updater.ExpectedHash("abc123  ctv-linux-x64.tar.gz\ndef  other\n", "ctv-linux-x64.tar.gz"));
        Assert.Equal("abc", Updater.ExpectedHash("ABC *ctv-linux-x64.tar.gz\n", "ctv-linux-x64.tar.gz"));
        Assert.Null(Updater.ExpectedHash("def  other\n", "ctv-linux-x64.tar.gz"));
    }

    [Fact]
    public void CurrentVersion_MatchesCsproj()
    {
        Assert.Equal(new Version(0, 10, 0), Updater.CurrentVersion);
    }
}
