using System.Text;
using CommonFury.Compression;
using Xunit;

namespace CommonFury.Tests;

public sealed class Lz4Tests
{
    [Fact]
    public void DecodesLiteralsMatchesAndOverlaps()
    {
        // "abcd", then 8 bytes from 4 back, then 6 bytes from 1 back, then "end!!".
        byte[] block = [0x44, .. "abcd"u8, 4, 0, 0x02, 1, 0, 0x50, .. "end!!"u8];
        const string expected = "abcdabcdabcddddddd" + "end!!";
        Assert.Equal(expected, Encoding.ASCII.GetString(Lz4.DecompressExact(block, expected.Length)));
    }

    [Fact]
    public void DecodesExtendedLengths()
    {
        byte[] literals = [.. Enumerable.Range(0, 300).Select(value => (byte)(value * 7))];
        // 300 = 15 + 255 + 30 literals, then a match of 4 + 15 + 255 + 0 from 300 back, then one literal.
        byte[] block = [0xFF, 255, 30, .. literals, 0x2C, 0x01, 255, 0, 0x10, 9];
        byte[] decoded = Lz4.DecompressExact(block, 300 + 274 + 1);
        Assert.Equal([.. literals, .. literals[..274], 9], decoded);
    }

    [Fact]
    public void DecodesEmptyOutput() => Assert.Empty(Lz4.DecompressExact([0], 0));

    [Theory]
    [InlineData(new byte[] { }, 0)] // no token
    [InlineData(new byte[] { 0x50, 1, 2 }, 5)] // literals cut short
    [InlineData(new byte[] { 0xF0, 255 }, 270)] // length cut short
    [InlineData(new byte[] { 0x10, 1, 1 }, 5)] // offset cut short
    [InlineData(new byte[] { 0x10, 1, 0, 0, 0 }, 5)] // zero offset
    [InlineData(new byte[] { 0x10, 1, 2, 0, 0 }, 5)] // match before the output
    [InlineData(new byte[] { 0x10, 1, 1, 0, 0 }, 4)] // match past the end
    [InlineData(new byte[] { 0x20, 1, 2 }, 1)] // literals past the end
    [InlineData(new byte[] { 0x20, 1, 2 }, 3)] // output shorter than declared
    [InlineData(new byte[] { 0x10, 1 }, int.MaxValue)] // impossible size
    public void RejectsMalformedBlocks(byte[] block, int length) =>
        Assert.Throws<InvalidDataException>(() => Lz4.DecompressExact(block, length));
}
