using TransferAssistant.Core;

namespace TransferAssistant.UnitTests;

public sealed class TransferIdentityTests
{
    [Fact]
    public void KeyDigestIsUppercaseSha256OfUtf8Key()
    {
        Assert.Equal(
            "BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD",
            TransferIdentity.KeyDigest("abc"));
    }

    [Fact]
    public void KeyDigestPreservesCaseAndWhitespace()
    {
        Assert.NotEqual(TransferIdentity.KeyDigest("key"), TransferIdentity.KeyDigest("Key"));
        Assert.NotEqual(TransferIdentity.KeyDigest("key"), TransferIdentity.KeyDigest("key "));
        Assert.NotEqual(TransferIdentity.KeyDigest("key"), TransferIdentity.KeyDigest(" key"));
    }

    [Fact]
    public void RoomIdIsDeterministicAndDifferentFromDigest()
    {
        var first = TransferIdentity.RoomId("shared-key");
        var second = TransferIdentity.RoomId("shared-key");

        Assert.Equal(first, second);
        Assert.NotEqual(TransferIdentity.KeyDigest("shared-key"), first);
        Assert.Equal(64, first.Length);
    }

    [Fact]
    public void GenerateKeyReturns32RandomBytesAsHex()
    {
        var first = TransferIdentity.GenerateKey();
        var second = TransferIdentity.GenerateKey();

        Assert.Equal(64, first.Length);
        Assert.True(first.All(Uri.IsHexDigit));
        Assert.NotEqual(first, second);
    }
}
