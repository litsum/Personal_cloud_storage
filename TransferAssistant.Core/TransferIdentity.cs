using System.Security.Cryptography;
using System.Text;

namespace TransferAssistant.Core;

public static class TransferIdentity
{
    public static string GenerateKey() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    public static string KeyDigest(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    public static string RoomId(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("room:" + KeyDigest(key))));
}
