using System.Reflection;
using System.Security.Cryptography;
using Org.BouncyCastle.Crypto.Digests;

namespace Demonware.Core.Crypto;

public static class DwCrypto
{
    /// <summary>Tiger IV for Auth3 — BouncyCastle Tiger = libtomcrypt (s1-mod).</summary>
    public static byte[] TigerIv(uint seed) => Tiger(BitConverter.GetBytes(seed));

    /// <summary>Tiger-192 — utils::cryptography::tiger::compute</summary>
    public static byte[] Tiger(byte[] data)
    {
        var digest = new TigerDigest();
        digest.BlockUpdate(data);
        var output = new byte[digest.GetDigestSize()];
        digest.DoFinal(output, 0);
        return output;
    }

    public static byte[] RandomBytes(int length)
    {
        var buf = new byte[length];
        RandomNumberGenerator.Fill(buf);
        for (var i = 0; i < buf.Length; i++)
            if (buf[i] == 0) buf[i] = 0x13;
        return buf;
    }

    public static byte[] TripleDesDecrypt(byte[] iv24, byte[] key24, byte[] data)
    {
        if (key24.Length != 24) throw new ArgumentException("key");
        if (iv24.Length < 8) throw new ArgumentException("iv");
        using var des = TripleDES.Create();
        des.Padding = PaddingMode.None;
        des.Mode = CipherMode.CBC;
        var output = new byte[data.Length];
        try
        {
            using var transform = CreateTransform(des, key24, iv24, encrypt: false);
            using var input = new MemoryStream(data);
            using var crypto = new CryptoStream(input, transform, CryptoStreamMode.Read);
            _ = crypto.Read(output, 0, output.Length);
        }
        catch { }
        return output;
    }

    public static byte[] TripleDesEncrypt(byte[] iv24, byte[] key24, byte[] data)
    {
        if (key24.Length != 24) throw new ArgumentException("key");
        if (iv24.Length < 8) throw new ArgumentException("iv");
        // libtomcrypt des3::encrypt — same length, no PKCS padding
        var aligned = data;
        var pad = (8 - (data.Length & 7)) & 7;
        if (pad != 0)
        {
            aligned = new byte[data.Length + pad];
            Buffer.BlockCopy(data, 0, aligned, 0, data.Length);
        }

        using var des = TripleDES.Create();
        des.Padding = PaddingMode.None;
        des.Mode = CipherMode.CBC;
        using var output = new MemoryStream(aligned.Length);
        using (var crypto = new CryptoStream(output, CreateTransform(des, key24, iv24, encrypt: true), CryptoStreamMode.Write))
        {
            crypto.Write(aligned, 0, aligned.Length);
            crypto.FlushFinalBlock();
        }
        return output.ToArray();
    }

    private static byte[] TruncateIv(byte[] iv)
    {
        if (iv.Length == 8) return iv;
        var truncated = new byte[8];
        Buffer.BlockCopy(iv, 0, truncated, 0, 8);
        return truncated;
    }

    private static ICryptoTransform CreateTransform(SymmetricAlgorithm des, byte[] key, byte[] iv, bool encrypt)
    {
        var iv8 = TruncateIv(iv);
        try
        {
            return encrypt ? des.CreateEncryptor(key, iv8) : des.CreateDecryptor(key, iv8);
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException)
        {
            var mi = des.GetType().GetMethod("_NewEncryptor", BindingFlags.NonPublic | BindingFlags.Instance)
                     ?? throw new CryptographicException("TripleDES weak-key bypass unavailable", ex);
            return (ICryptoTransform)mi.Invoke(des, [key, des.Mode, iv8, des.FeedbackSize, encrypt ? 0 : 1])!;
        }
    }
}
