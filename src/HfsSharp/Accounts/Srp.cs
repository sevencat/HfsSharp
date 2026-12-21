using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace HfsSharp.Accounts;

/// <summary>
/// SRP-6a primitives compatible with the tssrp6a library used by HFS:
/// 2048-bit prime group from tssrp6a's PrimeGroup[2048], generator 2,
/// SHA-512 hash, salt = 128 random bytes, x = H(s || H(password)), v = g^x mod N.
/// Verifier values are stored in accounts as "salt|verifier" (decimal big integers).
/// </summary>
public static class Srp
{
    // 2048-bit prime group used by tssrp6a (PrimeGroup[2048]), so verifiers match existing HFS accounts.
    private const string TssrpN2048Decimal =
        "21766174458617435773191008891802753781907668374255538511144643224689886235383840957210909013086056401571399717235807266581649606472148410291413364152197364477180887395655483738115072677402235101762521901569820740293149529620419333266262073471054548368736039519702486226506248861060256971802984953561121442680157668000761429988222457090413873973970171927093992114751765168063614761119615476233422096442783117971236371647333871414335895773474667308967050807005509320424799678417036867928316761272274230314067548291133582479583061439577559347101961771406173684378522703483495337037655006751328447510550299250924469288819";

    public static readonly BigInteger N = BigInteger.Parse(TssrpN2048Decimal, System.Globalization.CultureInfo.InvariantCulture);
    public const int G = 2;
    public const int SaltBytes = 128; // 2 * SHA-512 output bytes (tssrp6a generateRandomSalt default)
    public static readonly int NBits = 2048;
    private const int HashBytes = 64;

    /// <summary>Minimal big-endian representation of a non-negative big int (tssrp6a bigIntToArrayBuffer).</summary>
    public static byte[] BigIntToBytes(BigInteger value)
    {
        if (value.Sign < 0)
            throw new ArgumentOutOfRangeException(nameof(value));
        if (value.IsZero)
            return [0];
        return value.ToByteArray(isUnsigned: true, isBigEndian: true);
    }

    public static BigInteger BytesToBigInt(ReadOnlySpan<byte> bytes) => new(bytes, isUnsigned: true, isBigEndian: true);

    public static byte[] PadStart(byte[] data, int targetLength)
    {
        if (data.Length >= targetLength)
            return data;
        var result = new byte[targetLength];
        Buffer.BlockCopy(data, 0, result, targetLength - data.Length, data.Length);
        return result;
    }

    public static byte[] Hash(params byte[][] arrays)
    {
        var total = 0;
        foreach (var array in arrays)
            total += array.Length;
        var combined = new byte[total];
        var offset = 0;
        foreach (var array in arrays)
        {
            Buffer.BlockCopy(array, 0, combined, offset, array.Length);
            offset += array.Length;
        }
        return SHA512.HashData(combined);
    }

    public static byte[] HashPadded(int targetLength, params byte[][] arrays)
    {
        var padded = new byte[arrays.Length][];
        for (var i = 0; i < arrays.Length; i++)
            padded[i] = PadStart(arrays[i], targetLength);
        return Hash(padded);
    }

    /// <summary>Computes the SRP verifier v = g^x mod N and a random salt (decimal strings).</summary>
    public static (string Salt, string Verifier) CreateVerifierAndSalt(string username, string password, int? saltBytes = null)
    {
        if (string.IsNullOrWhiteSpace(username))
            throw new ArgumentException("Identity (I) must not be null or empty.", nameof(username));
        if (password is null)
            throw new ArgumentException("Password (P) must not be null", nameof(password));

        var random = RandomNumberGenerator.GetBytes(saltBytes ?? SaltBytes);
        var salt = BytesToBigInt(random);
        var verifier = ComputeVerifier(ComputeX(salt, password));
        return (salt.ToString(System.Globalization.CultureInfo.InvariantCulture),
            verifier.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    public static BigInteger ComputeX(BigInteger salt, string password) =>
        ComputeXFromIdentityHash(salt, ComputeIdentityHash(password));

    /// <summary>tssrp6a computeIdentityHash: SHA-512 over the UTF-8 password.</summary>
    public static byte[] ComputeIdentityHash(string password) => Hash(Encoding.UTF8.GetBytes(password));

    /// <summary>tssrp6a computeX: H(s || identityHash).</summary>
    public static BigInteger ComputeXFromIdentityHash(BigInteger salt, byte[] identityHash) =>
        BytesToBigInt(Hash(BigIntToBytes(salt), identityHash));

    public static BigInteger ComputeVerifier(BigInteger x) => BigInteger.ModPow(G, x, N);

    /// <summary>tssrp6a computeClientSessionKey: S = (B - k*g^x)^(u*x + a) mod N (mod N on the base).</summary>
    public static BigInteger ComputeClientSessionKey(BigInteger k, BigInteger x, BigInteger u, BigInteger a, BigInteger bPublic)
    {
        var exp = u * x + a;
        var tmp = (BigInteger.ModPow(G, x, N) * k) % N;
        var baseValue = bPublic + N - tmp;
        baseValue = ((baseValue % N) + N) % N;
        return BigInteger.ModPow(baseValue, exp, N);
    }

    /// <summary>tssrp6a computeClientEvidence: H(A || B || S) (unpadded).</summary>
    public static BigInteger ComputeClientEvidence(BigInteger aPublic, BigInteger bPublic, BigInteger sessionKey) =>
        BytesToBigInt(Hash(BigIntToBytes(aPublic), BigIntToBytes(bPublic), BigIntToBytes(sessionKey)));

    /// <summary>tssrp6a computeServerEvidence: H(A || M1 || S) (unpadded).</summary>
    public static BigInteger ComputeServerEvidence(BigInteger aPublic, BigInteger m1, BigInteger sessionKey) =>
        BytesToBigInt(Hash(BigIntToBytes(aPublic), BigIntToBytes(m1), BigIntToBytes(sessionKey)));

    /// <summary>
    /// tssrp6a generatePrivateValue: random bytes % N, retried until non-zero.
    /// Uses the same 256-byte source length as tssrp6a (NBits / 8).
    /// </summary>
    public static BigInteger GeneratePrivateValue()
    {
        var length = (NBits + 7) / 8;
        while (true)
        {
            var candidate = BytesToBigInt(RandomNumberGenerator.GetBytes(length)) % N;
            if (!candidate.IsZero)
                return candidate;
        }
    }

    /// <summary>tssrp6a generateRandomSalt: random big int (default 128 bytes).</summary>
    public static BigInteger GenerateRandomSalt(int? numBytes = null) =>
        BytesToBigInt(RandomNumberGenerator.GetBytes(numBytes ?? SaltBytes));

    public static BigInteger ComputeK()
    {
        var targetLength = (NBits + 7) / 8;
        return BytesToBigInt(HashPadded(targetLength, BigIntToBytes(N), BigIntToBytes(G)));
    }

    public static BigInteger ComputeU(BigInteger aPublic, BigInteger bPublic)
    {
        var targetLength = (NBits + 7) / 8;
        return BytesToBigInt(HashPadded(targetLength, BigIntToBytes(aPublic), BigIntToBytes(bPublic)));
    }

    public static bool TryParseSrp(string? srp, out BigInteger salt, out BigInteger verifier)
    {
        salt = default;
        verifier = default;
        if (string.IsNullOrEmpty(srp))
            return false;
        var sep = srp.IndexOf('|');
        if (sep <= 0 || sep >= srp.Length - 1)
            return false;
        if (!BigInteger.TryParse(srp.AsSpan(0, sep), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out salt))
            return false;
        if (!BigInteger.TryParse(srp.AsSpan(sep + 1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out verifier))
            return false;
        return true;
    }

    public static string FormatSrpInfo(BigInteger salt, BigInteger verifier) =>
        salt.ToString(System.Globalization.CultureInfo.InvariantCulture) + "|" + verifier.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public static int HashLengthBytes => HashBytes;
}
