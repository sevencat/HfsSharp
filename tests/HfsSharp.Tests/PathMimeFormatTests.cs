using HfsSharp.Foundation;
using Xunit;

namespace HfsSharp.Tests;

public class PathUtilTests
{
    [Fact]
    public void PathEncode_Encodes_Special_Characters()
    {
        Assert.Equal("a%20b%3Ac%26d%23e%27f%22g%25h%3Fi%5Cj", PathUtil.PathEncode("a b:c&d#e'f\"g%h?i\\j"));
        Assert.Equal("normal-file_name.txt", PathUtil.PathEncode("normal-file_name.txt"));
    }

    [Fact]
    public void PathEncode_All_Uses_EncodeUri_Semantics()
    {
        Assert.Equal("a%20b%23c/%C3%BC", PathUtil.PathEncode("a b#c/ü", all: true));
        // encodeURI keeps : and / unencoded, so only space and # change
        Assert.Equal("http://example.com/a%20b%23c", PathUtil.PathEncode("http://example.com/a b#c", all: true));
    }

    [Fact]
    public void PathDecode_Keeps_Reserved_Escapes_And_Decodes_Others()
    {
        Assert.Equal("#%2F ü", PathUtil.PathDecode("%23%2F%20%C3%BC"));
        Assert.Equal("plain", PathUtil.PathDecode("plain"));
        Assert.Equal("a#b", PathUtil.PathDecode("a%23b"));
    }

    [Fact]
    public void PathDecodeSegments_Does_Not_Turn_Encoded_Slashes_Into_Separators()
    {
        Assert.Equal("a%2Fb/c#d", PathUtil.PathDecodeSegments("a%2Fb/c%23d"));
        Assert.Equal("ABC/X", PathUtil.PathDecodeSegments("abc/x", s => s.ToUpperInvariant()));
    }

    [Fact]
    public void Vfs_Path_Helpers()
    {
        Assert.Equal("/a/b/", PathUtil.NormalizeVfsPath("/a//b"));
        Assert.Equal("", PathUtil.NormalizeVfsPath(""));
        Assert.Equal("a/b", PathUtil.Join("a", "b"));
        Assert.Equal("a/b", PathUtil.Join("a/", "b"));
        Assert.Equal("a/b", PathUtil.Join("a/", "/b"));
        Assert.Equal("/b", PathUtil.Join("", "/b"));
        Assert.Equal("/x/", PathUtil.EnforceFinal("/", "/x"));
        Assert.Equal("/x/", PathUtil.EnforceFinal("/", "/x/"));
        Assert.Equal("/x", PathUtil.RemoveFinal("/", "/x/"));
        Assert.Equal("/x", PathUtil.EnforceStarting("/", "x"));
        Assert.Equal("x", PathUtil.RemoveStarting("/", "/x"));
        Assert.True(PathUtil.HasFinalSlash("dir/"));
        Assert.Equal("a-bc", PathUtil.StrInsert("abc", 1, "-"));
        Assert.Equal(("k", "v"), PathUtil.SplitAt("=", "k=v"));
        Assert.Equal("v", PathUtil.StringAfter("=", "k=v"));
        Assert.Equal("k", PathUtil.StringBefore("=", "k=v"));
    }

    [Fact]
    public void Ip_Helpers()
    {
        Assert.Equal("127.0.0.1", PathUtil.NormalizeIp("::ffff:127.0.0.1"));
        Assert.Equal("127.0.0.1", PathUtil.NormalizeIp("127.0.0.1"));
        Assert.Equal("::1", PathUtil.NormalizeIp("[::1]"));
        Assert.Equal("not-an-ip", PathUtil.NormalizeIp("not-an-ip"));
        Assert.True(PathUtil.IsIpLocalHost("::1"));
        Assert.True(PathUtil.IsIpLocalHost("127.0.0.1"));
        Assert.True(PathUtil.IsIpLocalHost("::ffff:127.0.0.1"));
        Assert.False(PathUtil.IsIpLocalHost("10.0.0.1"));
        Assert.True(PathUtil.IsIpLan("192.168.1.5"));
        Assert.True(PathUtil.IsIpLan("10.1.2.3"));
        Assert.True(PathUtil.IsIpLan("172.16.0.1"));
        Assert.True(PathUtil.IsIpLan("fe80::1"));
        Assert.False(PathUtil.IsIpLan("8.8.8.8"));
        Assert.Equal("localhost", PathUtil.NormalizeHost("localhost:8080"));
        Assert.Equal("::1", PathUtil.NormalizeHost("[::1]:8080"));
        Assert.Equal("[::1]", PathUtil.IpForUrl("::1"));
        Assert.Equal("127.0.0.1", PathUtil.IpForUrl("127.0.0.1"));
    }

    [Fact]
    public void ToAsciiEquivalent_Removes_NonAscii_And_QuestionMarks()
    {
        Assert.Equal("abc.txt", PathUtil.ToAsciiEquivalent("abc?.txt"));
        Assert.Equal("file.txt", PathUtil.ToAsciiEquivalent("file中文.txt"));
    }
}

public class GlobAndNetMatcherTests
{
    [Fact]
    public void GlobMatcher_Supports_Wildcards_Alternatives_And_Negation()
    {
        Assert.True(GlobMatcher.Cached("*.jpg").IsMatch("Photo.JPG"));
        Assert.False(GlobMatcher.Cached("*.jpg").IsMatch("photo.png"));
        Assert.True(GlobMatcher.Cached("a|b").IsMatch("b"));
        Assert.False(GlobMatcher.Cached("a|b").IsMatch("c"));
        Assert.True(GlobMatcher.Cached("!*.txt").IsMatch("file.jpg"));
        Assert.False(GlobMatcher.Cached("!*.txt").IsMatch("file.txt"));
        Assert.True(GlobMatcher.Cached("file[0-9].txt").IsMatch("file3.txt"));
        Assert.False(GlobMatcher.Cached("file[0-9].txt").IsMatch("filex.txt"));
        Assert.False(GlobMatcher.Cached("").IsMatch("anything"));
    }

    [Fact]
    public void NetMatcher_Matches_Ips_Cidr_Ranges_And_Negation()
    {
        var local = NetMatcher.Cached("127.0.0.1|::1");
        Assert.True(local("127.0.0.1"));
        Assert.True(local("::1"));
        Assert.False(local("10.0.0.1"));

        var localhostName = NetMatcher.Cached("localhost");
        Assert.True(localhostName("127.0.0.1"));
        Assert.True(localhostName("::1"));

        var lan = NetMatcher.Cached("192.168.0.0/16|10.0.0.0/8");
        Assert.True(lan("192.168.5.6"));
        Assert.True(lan("10.20.30.40"));
        Assert.False(lan("172.16.0.1"));
        Assert.False(lan("not-an-ip"));

        var range = NetMatcher.Cached("10.0.0.1-10.0.0.5");
        Assert.True(range("10.0.0.3"));
        Assert.False(range("10.0.0.9"));

        var negated = NetMatcher.Cached("!10.0.0.0/8");
        Assert.False(negated("10.1.2.3"));
        Assert.True(negated("192.168.1.1"));

        var wildcard = NetMatcher.Cached("192.168.*");
        Assert.True(wildcard("192.168.1.100"));
        Assert.False(wildcard("192.169.1.1"));

        var empty = NetMatcher.Cached("", emptyMaskReturns: true);
        Assert.True(empty("1.2.3.4"));
        Assert.False(NetMatcher.Cached("")("1.2.3.4"));

        Assert.Throws<ArgumentException>(() => NetMatcher.Compile("bad mask!"));
    }
}

public class MimeAndFormatTests
{
    [Fact]
    public void MimeTypes_Lookup_And_Overrides()
    {
        Assert.Equal("text/html", MimeTypes.Lookup("index.html"));
        Assert.Equal("image/jpeg", MimeTypes.Lookup("photo.jpg"));
        Assert.Equal("text/css", MimeTypes.Lookup("style.css"));
        Assert.Equal("", MimeTypes.Lookup("file.unknown-ext-xyz"));

        var config = new MimeConfig(new Dictionary<string, string>
        {
            ["*.jpg"] = "image/x-custom",
            ["x.txt"] = "auto",
            ["*.svg"] = "image/x-svg",
        });
        Assert.Equal("image/x-custom", MimeTypes.Resolve("/tmp/PIC.JPG", config: config));
        Assert.Equal("text/plain", MimeTypes.Resolve("/tmp/x.txt", config: config));
        Assert.Equal("image/x-svg", MimeTypes.Resolve("a.svg", config: config));
        Assert.Equal("image/png", MimeTypes.Resolve("a.png", config: config));
        Assert.Equal("text/plain", MimeTypes.Resolve("a.jpg", explicitMime: "text/plain", config: config));
    }

    [Fact]
    public void ActiveContent_Detection()
    {
        Assert.True(MimeTypes.IsActiveContentMime("text/html"));
        Assert.True(MimeTypes.IsActiveContentMime("text/html; charset=utf-8"));
        Assert.True(MimeTypes.IsActiveContentMime("application/xhtml+xml"));
        Assert.True(MimeTypes.IsActiveContentMime("image/svg+xml"));
        Assert.True(MimeTypes.IsActiveContentMime("application/xml"));
        Assert.False(MimeTypes.IsActiveContentMime("image/png"));
        Assert.False(MimeTypes.IsActiveContentMime("text/plain"));
        Assert.False(MimeTypes.IsActiveContentMime(""));
    }

    [Fact]
    public void FormatBytes_And_Speed()
    {
        Assert.Equal("1.5 KB", FormatUtil.FormatBytes(1536));
        Assert.Equal("2 KB", FormatUtil.FormatBytes(2048));
        Assert.Equal("1 KB", FormatUtil.FormatBytes(1000, "B", 1000));
        Assert.Equal("0 B", FormatUtil.FormatBytes(0));
        Assert.Equal("", FormatUtil.FormatBytes(-1));
        Assert.Equal("", FormatUtil.FormatBytes(double.NaN));
        Assert.Equal("1.50 KB", FormatUtil.FormatBytes(1536, "B", null, 2));
        Assert.Equal("121 KB", FormatUtil.FormatBytes(123456));
        Assert.Equal("2 KB/s", FormatUtil.FormatSpeed(2048));
        Assert.Equal("1.5 KiB", FormatUtil.FormatBytes(1536, "iB"));
    }

    [Fact]
    public void Timestamp_And_EscapeHtml()
    {
        var dt = new DateTime(2026, 12, 21, 8, 5, 9);
        Assert.Equal("2026-12-21", FormatUtil.FormatDate(dt));
        Assert.Equal("08:05:09", FormatUtil.FormatTime(dt));
        Assert.Equal("08:05", FormatUtil.FormatTime(dt, includeSeconds: false));
        Assert.Equal("2026-12-21 08:05:09", FormatUtil.FormatTimestamp(dt));
        Assert.Equal("a&#0034;b&#0060;c&#0062;", FormatUtil.EscapeHtml("a\"b<c>"));
        Assert.Equal("50.0%", FormatUtil.FormatPerc(0.5));
        Assert.Equal(12.3, FormatUtil.RoundSpeed(12.345));
        Assert.Equal(0.04, FormatUtil.RoundSpeed(0.04));
    }
}
