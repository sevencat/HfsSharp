using System.Globalization;
using System.Numerics;

namespace HfsSharp.Accounts;

/// <summary>
/// Server-side SRP-6a session compatible with tssrp6a's SRPServerSession
/// (used by HFS for loginSrp1 / loginSrp2).
/// </summary>
public sealed class SrpServerSession
{
    private readonly BigInteger _b;

    private SrpServerSession(string identifier, BigInteger salt, BigInteger verifier, BigInteger b, BigInteger bPublic)
    {
        Identifier = identifier;
        Salt = salt;
        Verifier = verifier;
        _b = b;
        B = bPublic;
    }

    public string Identifier { get; }
    public BigInteger Salt { get; }
    public BigInteger Verifier { get; }
    public BigInteger B { get; }

    public static SrpServerSession Step1(string identifier, BigInteger salt, BigInteger verifier)
    {
        var b = Srp.GeneratePrivateValue();
        var k = Srp.ComputeK();
        var bPublic = (BigInteger.ModPow(Srp.G, b, Srp.N) + verifier * k) % Srp.N;
        return new SrpServerSession(identifier, salt, verifier, b, bPublic);
    }

    public BigInteger SessionKey(BigInteger? aPublic)
    {
        if (aPublic is null)
            throw new InvalidOperationException("Client public value (A) must not be null");
        var a = aPublic.Value;
        if (a % Srp.N == 0)
            throw new InvalidOperationException("Invalid Client public value (A): " + a.ToString("x", CultureInfo.InvariantCulture));
        var u = Srp.ComputeU(a, B);
        var shared = (BigInteger.ModPow(Verifier, u, Srp.N) * a) % Srp.N;
        return BigInteger.ModPow(shared, _b, Srp.N);
    }

    public BigInteger Step2(BigInteger? aPublic, BigInteger? m1)
    {
        if (m1 is null || m1.Value.IsZero)
            throw new InvalidOperationException("Client evidence (M1) must not be null");
        var s = SessionKey(aPublic);
        var a = aPublic!.Value;
        var computedM1 = Srp.ComputeClientEvidence(a, B, s);
        if (computedM1 != m1.Value)
            throw new InvalidOperationException("Bad client credentials");
        return Srp.ComputeServerEvidence(a, m1.Value, s);
    }
}

/// <summary>Result of client step 2: client public value A, evidence M1 and session key S.</summary>
public sealed record SrpClientStep2Result(BigInteger A, BigInteger M1, BigInteger S);

/// <summary>
/// Client-side SRP-6a session compatible with tssrp6a's SRPClientSession
/// (used by HFS's srpCheck() to verify a username/password pair).
/// </summary>
public sealed class SrpClientSession
{
    private BigInteger _lastA;
    private BigInteger _lastM1;
    private BigInteger _lastS;

    private SrpClientSession(string identifier, byte[] identityHash)
    {
        Identifier = identifier;
        IdentityHash = identityHash;
    }

    public string Identifier { get; }
    public byte[] IdentityHash { get; }

    public static SrpClientSession Step1(string? userId, string? userPassword)
    {
        if (string.IsNullOrWhiteSpace(userId))
            throw new InvalidOperationException("User identity must not be null nor empty");
        if (string.IsNullOrEmpty(userPassword))
            throw new InvalidOperationException("User password must not be null");
        return new SrpClientSession(userId, Srp.ComputeIdentityHash(userPassword));
    }

    public SrpClientStep2Result Step2(BigInteger? salt, BigInteger? bPublic)
    {
        if (salt is null || salt.Value.IsZero)
            throw new InvalidOperationException("Salt (s) must not be null");
        if (bPublic is null || bPublic.Value.IsZero)
            throw new InvalidOperationException("Public server value (B) must not be null");
        var s = salt.Value;
        var b = bPublic.Value;
        var x = Srp.ComputeXFromIdentityHash(s, IdentityHash);
        var a = Srp.GeneratePrivateValue();
        var aPublic = BigInteger.ModPow(Srp.G, a, Srp.N);
        var k = Srp.ComputeK();
        var u = Srp.ComputeU(aPublic, b);
        var sessionKey = Srp.ComputeClientSessionKey(k, x, u, a, b);
        var m1 = Srp.ComputeClientEvidence(aPublic, b, sessionKey);
        _lastA = aPublic;
        _lastM1 = m1;
        _lastS = sessionKey;
        return new SrpClientStep2Result(aPublic, m1, sessionKey);
    }

    public void Step3(BigInteger? m2)
    {
        if (m2 is null || m2.Value.IsZero)
            throw new InvalidOperationException("Server evidence (M2) must not be null");
        var computed = Srp.ComputeServerEvidence(_lastA, _lastM1, _lastS);
        if (computed != m2.Value)
            throw new InvalidOperationException("Bad server credentials");
    }
}
