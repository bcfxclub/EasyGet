using System.Buffers.Binary;
using System.Security.Cryptography;

namespace EasyGet.Services;

/// <summary>提供 HLS 的序列号 IV 和 AES-128 CBC 解密。</summary>
internal static class HlsSegmentCrypto
{
    internal static byte[] CreateInitializationVector(long sequence)
    {
        var iv = new byte[16];
        BinaryPrimitives.WriteUInt64BigEndian(iv.AsSpan(8), checked((ulong)sequence));
        return iv;
    }

    internal static byte[] DecryptAes128(byte[] encryptedBytes, byte[] key, byte[] initializationVector)
    {
        ArgumentNullException.ThrowIfNull(encryptedBytes);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(initializationVector);
        if (key.Length != 16 || initializationVector.Length != 16)
            throw new CryptographicException("AES-128 密钥或 IV 长度无效。");
        if (encryptedBytes.Length == 0 || encryptedBytes.Length % 16 != 0)
            throw new CryptographicException("AES-128 分片长度不是 16 字节的整数倍。");

        using var aes = CreateAes(key, initializationVector);
        using var decryptor = aes.CreateDecryptor();
        return decryptor.TransformFinalBlock(encryptedBytes, 0, encryptedBytes.Length);
    }

    internal static Aes CreateAes(byte[] key, byte[] initializationVector)
    {
        var aes = Aes.Create();
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        aes.Key = key;
        aes.IV = initializationVector;
        return aes;
    }
}
