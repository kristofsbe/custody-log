using CsCheck;
using CustodyLog.Core;

namespace CustodyLog.Core.Tests;

public sealed class HexTests
{
    [Fact]
    public void EncodeDecodeRoundTripsForAnyBytes() =>
        Gen
            .Byte.Array[0, 256]
            .Sample(bytes =>
            {
                var text = Hex.Encode(bytes);
                return text.Length == bytes.Length * 2
                    && !text.Any(char.IsUpper)
                    && Hex.TryDecode(text, out var decoded)
                    && decoded.AsSpan().SequenceEqual(bytes);
            });

    [Theory]
    [InlineData("a")]
    [InlineData("AB")]
    [InlineData("0g")]
    public void TryDecodeRejectsNonCanonicalText(string text) =>
        Assert.False(Hex.TryDecode(text, out _));
}
