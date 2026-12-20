using System;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace Panoptid.Argus;

/// <summary>
/// Pseudonymizes identifiers the way Argus expects them:
/// <c>&lt;keyVersion&gt;:&lt;lowercase hex of HMAC-SHA256(secret, kind + ":" + canonical)&gt;</c>, where
/// kind is <c>phone</c>, <c>account</c> or <c>device</c>.
/// </summary>
/// <remarks>
/// An <see cref="ArgusClient"/> does this internally. Use an <see cref="EntityHasher"/> directly to
/// produce the same hashes elsewhere, for example in a data pipeline. It is safe for concurrent use.
/// </remarks>
[DebuggerDisplay("EntityHasher {_keyVersion}")]
public sealed class EntityHasher
{
    internal const string KeyVersionMessage = "HmacKeyVersion must match ^v[1-9][0-9]*$";

    private readonly string _keyVersion;

    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    private readonly byte[] _key;

    /// <summary>Creates a hasher.</summary>
    /// <param name="secret">The HMAC secret, used byte for byte.</param>
    /// <param name="keyVersion">The label of the secret: <c>v1</c>, <c>v2</c> and so on.</param>
    /// <exception cref="ArgusConfigurationException">An argument is missing or not valid.</exception>
    public EntityHasher(string secret, string keyVersion = ArgusClientOptions.DefaultHmacKeyVersion)
    {
        if (string.IsNullOrEmpty(secret))
        {
            throw new ArgusConfigurationException("HmacSecret is required.");
        }
        if (!IsKeyVersion(keyVersion))
        {
            throw new ArgusConfigurationException(KeyVersionMessage);
        }
        _key = Encoding.UTF8.GetBytes(secret);
        _keyVersion = keyVersion;
    }

    /// <summary>
    /// Hashes a phone number that is already in strict E.164 form. Use
    /// <see cref="DefaultPhoneNormalizer"/> or <see cref="IArgusClient.NormalizePhone"/> to get there.
    /// </summary>
    /// <param name="e164">The phone number, for example <c>+12025550100</c>.</param>
    /// <returns>The hash.</returns>
    public string HashPhone(string e164) => Hash("phone", Require(e164, nameof(e164)));

    /// <summary>
    /// Hashes an account identifier after trimming it and lower-casing its ASCII letters.
    /// </summary>
    /// <param name="accountId">Your user id or login.</param>
    /// <returns>The hash.</returns>
    public string HashAccount(string accountId) => Hash("account", CanonicalAccount(Require(accountId, nameof(accountId))));

    /// <summary>Hashes a device identifier after trimming it. Case is significant.</summary>
    /// <param name="deviceId">The identifier of the app installation or device.</param>
    /// <returns>The hash.</returns>
    public string HashDevice(string deviceId) => Hash("device", CanonicalDevice(Require(deviceId, nameof(deviceId))));

    /// <summary>Describes the hasher without its secret.</summary>
    /// <returns>The type and the key version.</returns>
    public override string ToString() => $"EntityHasher {{ KeyVersion = {_keyVersion} }}";

    internal static string CanonicalAccount(string accountId) => Ascii.ToLower(Ascii.Trim(accountId));

    internal static string CanonicalDevice(string deviceId) => Ascii.Trim(deviceId);

    internal static bool IsKeyVersion(string? label)
    {
        if (label is null || label.Length < 2 || label[0] != 'v' || label[1] is < '1' or > '9')
        {
            return false;
        }
        for (var i = 2; i < label.Length; i++)
        {
            if (!Ascii.IsDigit(label[i]))
            {
                return false;
            }
        }
        return true;
    }

    private static string Require(string value, string name) => value ?? throw new ArgumentNullException(name);

    private string Hash(string kind, string canonical)
    {
        var message = Encoding.UTF8.GetBytes(kind + ":" + canonical);
#if NET8_0_OR_GREATER
        var digest = HMACSHA256.HashData(_key, message);
#else
        byte[] digest;
        using (var hmac = new HMACSHA256(_key))
        {
            digest = hmac.ComputeHash(message);
        }
#endif
        return _keyVersion + ":" + Hex.Encode(digest);
    }
}
