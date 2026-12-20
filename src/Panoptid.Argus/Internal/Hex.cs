using System;
using System.Security.Cryptography;
using System.Text;

namespace Panoptid.Argus;

/// <summary>Lower-case hexadecimal encoding.</summary>
internal static class Hex
{
    private const string Digits = "0123456789abcdef";

    public static string Encode(byte[] bytes) => Encode(bytes, bytes.Length);

    public static string Encode(byte[] bytes, int count)
    {
        var encoded = new char[count * 2];
        for (var i = 0; i < count; i++)
        {
            encoded[2 * i] = Digits[bytes[i] >> 4];
            encoded[(2 * i) + 1] = Digits[bytes[i] & 0xF];
        }
        return new string(encoded);
    }

    /// <summary>Returns the first <paramref name="count"/> bytes of the SHA-256 of a text.</summary>
    public static string Sha256(string text, int count = 32)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
#if NET8_0_OR_GREATER
        return Encode(SHA256.HashData(bytes), count);
#else
        using var sha256 = SHA256.Create();
        return Encode(sha256.ComputeHash(bytes), count);
#endif
    }

    /// <summary>Returns cryptographically random bytes.</summary>
    public static string Random(int count)
    {
#if NET8_0_OR_GREATER
        return Encode(RandomNumberGenerator.GetBytes(count));
#else
        var bytes = new byte[count];
        using var generator = RandomNumberGenerator.Create();
        generator.GetBytes(bytes);
        return Encode(bytes);
#endif
    }
}
