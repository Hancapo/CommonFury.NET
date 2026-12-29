using System.Text;
using CommonFury.Hashing;
using Xunit;

namespace CommonFury.Tests;

public sealed class MurmurHash3Tests
{
    [Theory]
    [InlineData("", 0UL)]
    [InlineData("foo", 0xE271865701F54561UL)]
    [InlineData("hello", 0xCBD8A7B341BD9B02UL)]
    [InlineData("Hello", 0x35B974FF55D4C41CUL)]
    [InlineData("0123456789abcdef", 0x4BE06D94CF4AD1A7UL)]
    [InlineData("The quick brown fox jumps over the lazy dog", 0xE34BBC7BBC071B6CUL)]
    public void LowLaneOfX64Variant(string input, ulong expected) =>
        Assert.Equal(expected, MurmurHash3.Hash64(Encoding.UTF8.GetBytes(input)));
}
