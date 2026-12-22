using System.Text;
using HfsSharp.Foundation;
using Xunit;

namespace HfsSharp.Tests;

public class XxHash32Tests
{
    [Theory]
    [InlineData("", "2cc5d05")]
    [InlineData("a", "550d7456")]
    [InlineData("abc", "32d153ff")]
    [InlineData("abcd", "a3643705")]
    public void Known_Vectors_Seed_Zero(string input, string expected)
    {
        var hash = new XxHash32();
        hash.Update(Encoding.UTF8.GetBytes(input));
        Assert.Equal(expected, hash.DigestHex());
    }

    [Fact]
    public void Incremental_Update_Matches_OneShot_For_MultiBlock_Input()
    {
        var data = Encoding.UTF8.GetBytes(new string('x', 1000) + "你好世界-1234567890");
        var oneShot = new XxHash32();
        oneShot.Update(data);

        var incremental = new XxHash32();
        var position = 0;
        var chunkSizes = new[] { 1, 3, 7, 16, 5, 31, 2, 64, 9 };
        var index = 0;
        while (position < data.Length)
        {
            var size = Math.Min(chunkSizes[index++ % chunkSizes.Length], data.Length - position);
            incremental.Update(data.AsSpan(position, size));
            position += size;
        }

        Assert.Equal(oneShot.DigestHex(), incremental.DigestHex());
    }

    [Fact]
    public void Update_Stream_Matches_Span_Update()
    {
        var data = Encoding.UTF8.GetBytes(new string('z', 4096) + "tail");
        using var stream = new MemoryStream(data);
        var fromStream = new XxHash32();
        fromStream.Update(stream);

        Assert.Equal(XxHash32.HashHex(data), fromStream.DigestHex());
    }

    [Fact]
    public void Digest_Does_Not_Consume_State_And_Reset_Clears_State()
    {
        var hash = new XxHash32();
        hash.Update(Encoding.UTF8.GetBytes("hello"));
        var first = hash.DigestHex();
        Assert.Equal(first, hash.DigestHex());

        hash.Reset();
        hash.Update(Encoding.UTF8.GetBytes("hello"));
        Assert.Equal(first, hash.DigestHex());
    }

    [Fact]
    public void Hex_Is_Not_Zero_Padded_And_Seed_Changes_Result()
    {
        var zero = new XxHash32();
        zero.Update(Encoding.UTF8.GetBytes("a"));
        Assert.Equal("550d7456", zero.DigestHex());

        var seeded = new XxHash32(1);
        seeded.Update(Encoding.UTF8.GetBytes("a"));
        Assert.NotEqual("550d7456", seeded.DigestHex());
        Assert.Equal(seeded.Digest().ToString("x"), seeded.DigestHex());
    }
}
