using System.Text;
using HfsSharp.Http;
using Xunit;

namespace HfsSharp.Tests;

public class Win32FileAttributesTests
{
    [Fact]
    public void Win32_Attributes_Roundtrip_And_Replace_Settable_Flags()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hfs-win32-attrs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "attr.txt");
        File.WriteAllText(path, "x");
        try
        {
            Win32FileAttributes.Set(path, ["Hidden", "ReadOnly", "System"]);
            var flags = File.GetAttributes(path);
            Assert.True(flags.HasFlag(FileAttributes.Hidden));
            Assert.True(flags.HasFlag(FileAttributes.ReadOnly));
            Assert.True(flags.HasFlag(FileAttributes.System));

            var names = Win32FileAttributes.Get(path);
            Assert.Contains("Hidden", names);
            Assert.Contains("ReadOnly", names);
            Assert.Contains("System", names);

            Win32FileAttributes.Set(path, ["Archive"]);
            Assert.True(File.GetAttributes(path).HasFlag(FileAttributes.Archive));

            Win32FileAttributes.Set(path, ["Hidden"]);
            flags = File.GetAttributes(path);
            Assert.True(flags.HasFlag(FileAttributes.Hidden));
            Assert.False(flags.HasFlag(FileAttributes.Archive));
            Assert.False(flags.HasFlag(FileAttributes.ReadOnly));

            Win32FileAttributes.Set(path, ["Normal"]);
            flags = File.GetAttributes(path);
            Assert.False(flags.HasFlag(FileAttributes.Hidden));
            Assert.False(flags.HasFlag(FileAttributes.Archive));
        }
        finally
        {
            if (File.Exists(path))
                File.SetAttributes(path, FileAttributes.Normal);
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Win32_Attributes_Reject_NonSettable_Names()
    {
        Assert.True(Win32FileAttributes.IsSettable("Hidden"));
        Assert.True(Win32FileAttributes.IsSettable("Normal"));
        Assert.False(Win32FileAttributes.IsSettable("Directory"));
        Assert.False(Win32FileAttributes.IsSettable("ReparsePoint"));
        Assert.False(Win32FileAttributes.IsSettable("Bogus"));
    }

    [Theory]
    [InlineData("utf8")]
    [InlineData("unicode")]
    [InlineData("unknown-codepage")]
    public void DescriptIon_Chinese_Comment_Roundtrips_Aot_Safely(string encodingName)
    {
        var dir = Path.Combine(Path.GetTempPath(), "hfs-ion-encoding-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var source = Path.Combine(dir, "note.txt");
        File.WriteAllText(source, "x");
        try
        {
            var encoding = DescriptIon.ResolveEncoding(encodingName);
            if (encodingName == "unicode")
                Assert.Equal(Encoding.Unicode, encoding);
            else
                Assert.IsType<UTF8Encoding>(encoding);

            DescriptIon.Set(source, "中文注释", encoding);
            Assert.Equal("中文注释", DescriptIon.Get(source, encoding));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
