using Xunit;

namespace HfsSharp.Tests;

public class ProgramTests
{
    [Fact]
    public void Version_MatchesHfsReference()
    {
        Assert.Equal("3.4.3", HfsInfo.Version);
    }

    [Fact]
    public void WebUi_Gzip_Resources_Are_Embedded()
    {
        var assembly = typeof(HfsInfo).Assembly;
        foreach (var name in new[]
                 {
                     "HfsSharp.WebUI.admin.index.html.gz",
                     "HfsSharp.WebUI.frontend.index.html.gz",
                 })
        {
            Assert.Contains(name, assembly.GetManifestResourceNames());
            using var stream = assembly.GetManifestResourceStream(name);
            Assert.NotNull(stream);
            Assert.True(stream!.Length > 0);
        }
    }
}
