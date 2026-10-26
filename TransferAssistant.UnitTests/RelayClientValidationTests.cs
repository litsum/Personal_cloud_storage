using TransferAssistant.Core;

namespace TransferAssistant.UnitTests;

public sealed class RelayClientValidationTests
{
    private const string Key = "unit-test-key";
    private const string Device = "unit-test-device";

    [Theory]
    [InlineData("ftp://127.0.0.1/file")]
    [InlineData("file:///C:/temp")]
    [InlineData("not-a-url")]
    [InlineData("")]
    [InlineData("http://example.com:5077")]
    [InlineData("http://8.8.8.8:5077")]
    public void RejectsUnsupportedOrUnsafeBaseAddresses(string url)
    {
        Assert.Throws<ArgumentException>(() => new RelayClient(url, Key, Device));
    }

    [Theory]
    [InlineData("http://127.0.0.1:5077/?x=1")]
    [InlineData("http://localhost:5077/#fragment")]
    [InlineData("https://example.com:5077/?x=1")]
    public void RejectsQueryAndFragment(string url)
    {
        Assert.Throws<ArgumentException>(() => new RelayClient(url, Key, Device));
    }

    [Theory]
    [InlineData("http://127.0.0.1:5077")]
    [InlineData("http://localhost:5077")]
    [InlineData("http://192.168.1.20:5077")]
    [InlineData("http://10.0.0.5:5077")]
    [InlineData("http://172.16.4.5:5077")]
    [InlineData("https://118.25.43.55:5077")]
    [InlineData("  http://127.0.0.1:5077  ")]
    public void AcceptsLoopbackPrivateAndHttpsAddresses(string url)
    {
        using var client = new RelayClient(url, Key, Device);
        Assert.Equal(Device, client.DeviceId);
    }

    [Fact]
    public void RejectsMalformedCertificateFingerprint()
    {
        Assert.Throws<ArgumentException>(() =>
            new RelayClient("https://127.0.0.1:5077", Key, Device, certificateSha256: "not-a-fingerprint"));
    }
}
