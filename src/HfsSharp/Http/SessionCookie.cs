using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HfsSharp.Foundation;
using Microsoft.AspNetCore.Http;

namespace HfsSharp.Http;

/// <summary>ctx.state.urlLoginPage: renders the confirm page (Username != null) or the bad-credentials page.</summary>
public sealed record UrlLoginPageState(string CleanUrl, string? Username);

/// <summary>
/// CRC-32 (IEEE 802.3, reflected polynomial 0xEDB88320) matching the crc32 npm package
/// used by koa-session for session hashes. Returns a signed 32-bit integer like JS.
/// </summary>
public static class Crc32
{
    private static readonly uint[] Table = BuildTable();

    private static uint[] BuildTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var c = i;
            for (var k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[i] = c;
        }
        return table;
    }

    public static int Compute(ReadOnlySpan<byte> bytes)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in bytes)
            crc = Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return unchecked((int)~crc);
    }

    public static int Compute(string value) => Compute(Encoding.UTF8.GetBytes(value));
}

/// <summary>Cookie signing compatible with Keygrip (HMAC-SHA1, base64url without padding).</summary>
public sealed class CookieSigner
{
    public CookieSigner(IEnumerable<string> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        var list = keys.ToList();
        if (list.Count == 0)
            throw new ArgumentException("at least one signing key is required", nameof(keys));
        Keys = list;
    }

    public IReadOnlyList<string> Keys { get; }

    /// <summary>Uses the provided keys or a random 32-byte base64url key, like HFS's COOKIE_SIGN_KEYS fallback.</summary>
    public static CookieSigner FromOptions(IReadOnlyList<string>? keys)
    {
        if (keys is { Count: > 0 })
            return new CookieSigner(keys);
        var random = RandomNumberGenerator.GetBytes(32);
        var key = Convert.ToBase64String(random).Replace('+', '-').Replace('/', '_').TrimEnd('=');
        return new CookieSigner([key]);
    }

    public static string Sign(string key, string data)
    {
        var mac = HMACSHA1.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(data));
        return Convert.ToBase64String(mac).Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }

    /// <summary>Returns the index of the key matching the signature, or -1.</summary>
    public int Index(string data, string signature)
    {
        var remote = Encoding.UTF8.GetBytes(signature);
        for (var i = 0; i < Keys.Count; i++)
        {
            var expected = Encoding.UTF8.GetBytes(Sign(Keys[i], data));
            if (expected.Length == remote.Length && CryptographicOperations.FixedTimeEquals(expected, remote))
                return i;
        }
        return -1;
    }
}

/// <summary>Low-level cookie parsing/writing mirroring the cookies@0.9.1 package + HFS session cookie options.</summary>
public static class CookieCodec
{
    public const string EpochCookieDate = "Thu, 01 Jan 1970 00:00:00 GMT";

    public static string FormatHttpDate(long unixMs) =>
        DateTimeOffset.FromUnixTimeMilliseconds(unixMs).UtcDateTime.ToString("r", CultureInfo.InvariantCulture);

    /// <summary>
    /// Reads a raw cookie value from the request. Quotes are stripped like cookies@0.9.1;
    /// values are not URL-decoded.
    /// </summary>
    public static string? ReadCookie(HttpContext context, string name)
    {
        var headerValues = context.Request.Headers.Cookie;
        if (headerValues.Count == 0)
            return null;
        var header = string.Join("; ", headerValues.ToArray());
        if (header.Length == 0)
            return null;
        var pattern = new Regex("(?:^|;) *" + EscapeRegexName(name) + "=([^;]*)",
            RegexOptions.CultureInvariant);
        var match = pattern.Match(header);
        if (!match.Success)
            return null;
        var value = match.Groups[1].Value;
        if (value.Length > 0 && value[0] == '"')
            value = value.Length < 2 ? "" : value[1..^1];
        return value;
    }

    private static string EscapeRegexName(string name)
    {
        const string specials = "\\^$.*+?()[]{}|";
        var sb = new StringBuilder(name.Length + 4);
        foreach (var c in name)
        {
            if (specials.Contains(c))
                sb.Append('\\');
            sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>Node Buffer.from(value, 'base64')-compatible loose decoding.</summary>
    public static byte[] DecodeBase64Loose(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            if (c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '+' or '/')
                sb.Append(c);
            else if (c == '=')
                break;
        }
        var cleaned = sb.ToString();
        var rem = cleaned.Length % 4;
        if (rem == 1)
            cleaned = cleaned[..^1];
        else if (rem == 2)
            cleaned += "==";
        else if (rem == 3)
            cleaned += "=";
        try
        {
            return cleaned.Length == 0 ? [] : Convert.FromBase64String(cleaned);
        }
        catch (FormatException)
        {
            return [];
        }
    }

    public static bool TryDecodeStrictUtf8(byte[] bytes, out string text)
    {
        try
        {
            text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes);
            return true;
        }
        catch (DecoderFallbackException)
        {
            text = "";
            return false;
        }
    }

    /// <summary>Builds a cookie header with attributes in cookies@0.9.1 toHeader() order.</summary>
    public static string BuildHeader(string name, string value, string? path, string? expires, string? sameSite, bool secure, bool httpOnly)
    {
        var sb = new StringBuilder();
        sb.Append(name).Append('=').Append(value);
        if (!string.IsNullOrEmpty(path))
            sb.Append("; path=").Append(path);
        if (!string.IsNullOrEmpty(expires))
            sb.Append("; expires=").Append(expires);
        if (!string.IsNullOrEmpty(sameSite))
            sb.Append("; samesite=").Append(sameSite);
        if (secure)
            sb.Append("; secure");
        if (httpOnly)
            sb.Append("; httponly");
        return sb.ToString();
    }

    public static void AppendSetCookie(HttpContext context, string cookieName, string header, bool overwrite)
    {
        if (overwrite)
        {
            var existing = context.Response.Headers["Set-Cookie"];
            if (existing.Count > 0)
            {
                var prefix = cookieName + "=";
                var kept = new List<string>(existing.Count + 1);
                foreach (var item in existing)
                {
                    if (item is null || !item.StartsWith(prefix, StringComparison.Ordinal))
                        kept.Add(item!);
                }
                context.Response.Headers["Set-Cookie"] = kept.ToArray();
            }
        }
        context.Response.Headers.Append("Set-Cookie", header);
    }

    /// <summary>
    /// Signed cookie read (cookies.get with signed=true): validates .sig, clears it when invalid
    /// and re-signs it when matched by a secondary key.
    /// </summary>
    public static string? GetSigned(HttpContext context, string name, CookieSigner signer, bool secure)
    {
        var value = ReadCookie(context, name);
        if (value is null)
            return null;
        var sigName = name + ".sig";
        var remote = ReadCookie(context, sigName);
        if (string.IsNullOrEmpty(remote))
            return null;
        var data = name + "=" + value;
        var index = signer.Index(data, remote);
        if (index < 0)
        {
            var header = BuildHeader(sigName, "", "/", EpochCookieDate, null, secure, httpOnly: true);
            AppendSetCookie(context, sigName, header, overwrite: false);
            return null;
        }
        if (index > 0)
        {
            var signed = CookieSigner.Sign(signer.Keys[0], data);
            var header = BuildHeader(sigName, signed, "/", null, null, secure, httpOnly: true);
            AppendSetCookie(context, sigName, header, overwrite: false);
        }
        return value;
    }

    /// <summary>Writes a koa-session cookie pair (main + .sig) with path '/', SameSite=Lax, HttpOnly.</summary>
    public static void AppendSignedSessionCookie(HttpContext context, string name, string value, CookieSigner signer,
        bool secure, long? expiresMs, bool overwrite)
    {
        var expires = expiresMs.HasValue ? FormatHttpDate(expiresMs.Value) : null;
        var main = BuildHeader(name, value, "/", expires, "lax", secure, httpOnly: true);
        AppendSetCookie(context, name, main, overwrite);
        var signature = CookieSigner.Sign(signer.Keys[0], name + "=" + value);
        var sigHeader = BuildHeader(name + ".sig", signature, "/", expires, "lax", secure, httpOnly: true);
        AppendSetCookie(context, name + ".sig", sigHeader, overwrite);
    }

    /// <summary>Expires a koa-session cookie pair (ctx.session = null).</summary>
    public static void AppendExpiredSessionCookie(HttpContext context, string name, CookieSigner signer, bool secure)
    {
        var main = BuildHeader(name, "", "/", EpochCookieDate, "lax", secure, httpOnly: true);
        AppendSetCookie(context, name, main, overwrite: true);
        var signature = CookieSigner.Sign(signer.Keys[0], name + "=");
        var sigHeader = BuildHeader(name + ".sig", signature, "/", EpochCookieDate, "lax", secure, httpOnly: true);
        AppendSetCookie(context, name + ".sig", sigHeader, overwrite: true);
    }
}

/// <summary>JavaScript truthiness helpers for JsonNode values.</summary>
public static class SessionJson
{
    public static bool IsTruthy(JsonNode? node)
    {
        switch (node)
        {
            case null:
                return false;
            case JsonObject:
            case JsonArray:
                return true;
            case JsonValue value:
                if (value.TryGetValue<bool>(out var b))
                    return b;
                if (value.TryGetValue<string>(out var s))
                    return s.Length > 0;
                try
                {
                    using var doc = JsonDocument.Parse(value.ToJsonString());
                    var element = doc.RootElement;
                    return element.ValueKind switch
                    {
                        JsonValueKind.Null or JsonValueKind.Undefined or JsonValueKind.False => false,
                        JsonValueKind.True => true,
                        JsonValueKind.String => (element.GetString()?.Length ?? 0) > 0,
                        JsonValueKind.Number => element.TryGetDouble(out var d) && d != 0 && !double.IsNaN(d),
                        _ => true,
                    };
                }
                catch
                {
                    return true;
                }
            default:
                return true;
        }
    }

    /// <summary>Returns the node's value only when it is a JSON string; otherwise null (strict typeof === 'string').</summary>
    public static string? GetStrictString(JsonNode? node)
    {
        if (node is not JsonValue value)
            return null;
        if (value.TryGetValue<string>(out var s))
            return s;
        try
        {
            using var doc = JsonDocument.Parse(value.ToJsonString());
            return doc.RootElement.ValueKind == JsonValueKind.String ? doc.RootElement.GetString() : null;
        }
        catch
        {
            return null;
        }
    }

    public static string AssertString(JsonObject parameters, string name)
    {
        var value = parameters.TryGetPropertyValue(name, out var node) ? GetStrictString(node) : null;
        if (value is null)
            throw new ApiException(HfsUris.HttpBadRequest, "bad " + name);
        return value;
    }

    public static double? GetNumber(JsonNode? node)
    {
        if (node is null)
            return null;
        if (node is JsonValue value)
        {
            if (value.TryGetValue<double>(out var d))
                return d;
            if (value.TryGetValue<long>(out var l))
                return l;
            if (value.TryGetValue<int>(out var i))
                return i;
            if (value.TryGetValue<decimal>(out var m))
                return (double)m;
            try
            {
                using var doc = JsonDocument.Parse(value.ToJsonString());
                var element = doc.RootElement;
                if (element.ValueKind == JsonValueKind.Number && element.TryGetDouble(out var parsed))
                    return parsed;
                if (element.ValueKind == JsonValueKind.String && double.TryParse(element.GetString(),
                        NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedString))
                    return parsedString;
            }
            catch
            {
            }
        }
        return null;
    }

    /// <summary>Approximates JavaScript String(value) for JSON nodes.</summary>
    public static string ToJsString(JsonNode? node)
    {
        if (node is null)
            return "";
        if (node is JsonObject)
            return "[object Object]";
        if (node is JsonArray array)
        {
            var parts = new string[array.Count];
            for (var i = 0; i < array.Count; i++)
                parts[i] = array[i] is null ? "" : ToJsString(array[i]);
            return string.Join(",", parts);
        }
        if (node is JsonValue value)
        {
            if (value.TryGetValue<string>(out var s))
                return s;
            if (value.TryGetValue<bool>(out var b))
                return b ? "true" : "false";
            if (value.TryGetValue<long>(out var l))
                return l.ToString(CultureInfo.InvariantCulture);
            if (value.TryGetValue<int>(out var i))
                return i.ToString(CultureInfo.InvariantCulture);
            if (value.TryGetValue<double>(out var d))
                return d.ToString("R", CultureInfo.InvariantCulture);
            try
            {
                using var doc = JsonDocument.Parse(value.ToJsonString());
                var element = doc.RootElement;
                return element.ValueKind switch
                {
                    JsonValueKind.String => element.GetString() ?? "",
                    JsonValueKind.True => "true",
                    JsonValueKind.False => "false",
                    JsonValueKind.Null => "null",
                    JsonValueKind.Number => element.GetRawText(),
                    _ => element.GetRawText(),
                };
            }
            catch
            {
                return "";
            }
        }
        return "";
    }

    /// <summary>String(value || '') semantics.</summary>
    public static string ToJsStringOrEmpty(JsonNode? node) =>
        IsTruthy(node) ? ToJsString(node) : "";

    /// <summary>Approximates JS BigInt(value); returns false when conversion would throw.</summary>
    public static bool TryParseBigInt(JsonNode? node, out System.Numerics.BigInteger value)
    {
        value = default;
        if (node is null)
            return false;
        if (node is JsonValue jsonValue)
        {
            if (jsonValue.TryGetValue<bool>(out var b))
            {
                value = b ? System.Numerics.BigInteger.One : System.Numerics.BigInteger.Zero;
                return true;
            }
            var text = GetStrictString(jsonValue);
            if (text is not null)
                return TryParseBigIntString(text, out value);
            if (jsonValue.TryGetValue<long>(out var l))
            {
                value = l;
                return true;
            }
            if (jsonValue.TryGetValue<int>(out var i))
            {
                value = i;
                return true;
            }
            try
            {
                using var doc = JsonDocument.Parse(jsonValue.ToJsonString());
                var element = doc.RootElement;
                if (element.ValueKind == JsonValueKind.Number)
                {
                    if (element.TryGetInt64(out var integer))
                    {
                        value = integer;
                        return true;
                    }
                    if (element.TryGetDouble(out var d) && !double.IsNaN(d) && !double.IsInfinity(d) && Math.Truncate(d) == d)
                    {
                        value = new System.Numerics.BigInteger(d);
                        return true;
                    }
                }
            }
            catch
            {
            }
        }
        return false;
    }

    private static bool TryParseBigIntString(string text, out System.Numerics.BigInteger value)
    {
        value = default;
        var s = text.Trim();
        if (s.Length == 0)
        {
            value = System.Numerics.BigInteger.Zero;
            return true;
        }
        var negative = false;
        var index = 0;
        if (s[0] is '+' or '-')
        {
            negative = s[0] == '-';
            index = 1;
        }
        if (index >= s.Length)
            return false;
        var body = s[index..];
        System.Globalization.NumberStyles style;
        int radix;
        if (body.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            body = body[2..];
            style = NumberStyles.AllowHexSpecifier;
            radix = 16;
        }
        else if (body.StartsWith("0o", StringComparison.OrdinalIgnoreCase))
        {
            body = body[2..];
            style = NumberStyles.None;
            radix = 8;
        }
        else if (body.StartsWith("0b", StringComparison.OrdinalIgnoreCase))
        {
            body = body[2..];
            style = NumberStyles.None;
            radix = 2;
        }
        else
        {
            style = NumberStyles.None;
            radix = 10;
        }
        if (body.Length == 0)
            return false;
        if (radix != 10)
        {
            var result = System.Numerics.BigInteger.Zero;
            foreach (var c in body)
            {
                int digit;
                if (c is >= '0' and <= '9') digit = c - '0';
                else if (c is >= 'a' and <= 'f') digit = c - 'a' + 10;
                else if (c is >= 'A' and <= 'F') digit = c - 'A' + 10;
                else return false;
                if (digit >= radix)
                    return false;
                result = result * radix + digit;
            }
            value = negative ? -result : result;
            return true;
        }
        if (!System.Numerics.BigInteger.TryParse(body, style, CultureInfo.InvariantCulture, out value))
            return false;
        if (negative)
            value = -value;
        return true;
    }
}

/// <summary>
/// Mutable session data corresponding to a koa-session Session object; property order
/// is preserved because it feeds the cookie hash.
/// </summary>
public sealed class SessionState
{
    private readonly JsonObject _data;

    public SessionState() => _data = new JsonObject();

    public SessionState(JsonObject data) => _data = (JsonObject)data.DeepClone();

    private SessionState(JsonObject data, bool takeOwnership) => _data = takeOwnership ? data : (JsonObject)data.DeepClone();

    public int Count => _data.Count;

    public JsonObject ToJson() => _data;

    public JsonObject CloneData() => (JsonObject)_data.DeepClone();

    public JsonNode? GetNode(string key) => _data.TryGetPropertyValue(key, out var node) ? node : null;

    public string? GetString(string key) => SessionJson.GetStrictString(GetNode(key));

    public bool GetTruthy(string key) => SessionJson.IsTruthy(GetNode(key));

    public JsonObject? GetObject(string key) => GetNode(key) as JsonObject;

    public void SetString(string key, string? value)
    {
        if (value is null)
            _data.Remove(key);
        else
            _data[key] = value;
    }

    public void SetBool(string key, bool value)
    {
        if (value)
            _data[key] = true;
        else
            _data.Remove(key);
    }

    public void SetObject(string key, JsonObject value) => _data[key] = value.DeepClone();

    public void SetNode(string key, JsonNode? value)
    {
        if (value is null)
            _data.Remove(key);
        else
            _data[key] = value.DeepClone();
    }

    public void Remove(string key) => _data.Remove(key);

    /// <summary>
    /// Reconstructs a Session from persisted JSON: restores _maxAge/_session options,
    /// keeps _expire for renewal decisions and copies all other non-underscore keys.
    /// </summary>
    public static SessionState FromRestored(JsonObject obj, out long? maxAgeMs, out bool maxAgeSession, out long? expire)
    {
        maxAgeMs = null;
        maxAgeSession = false;
        expire = null;
        var data = new JsonObject();
        foreach (var (key, node) in obj)
        {
            switch (key)
            {
                case "_maxAge":
                {
                    var number = SessionJson.GetNumber(node);
                    if (number.HasValue)
                        maxAgeMs = (long)number.Value;
                    break;
                }
                case "_session":
                    maxAgeSession = true;
                    break;
                case "_expire":
                {
                    var number = SessionJson.GetNumber(node);
                    if (number.HasValue)
                        expire = (long)number.Value;
                    break;
                }
                default:
                    if (key.Length > 0 && key[0] == '_')
                        break;
                    data[key] = node?.DeepClone();
                    break;
            }
        }
        return new SessionState(data, takeOwnership: true);
    }
}

/// <summary>
/// Per-request koa-session ContextSession equivalent (cookie mode, signed, renew true,
/// SameSite=Lax, no store).
/// </summary>
public sealed class SessionHolder
{
    private const long OneDayMs = 86_400_000L;
    private readonly HttpContext _context;
    private readonly CookieSigner _signer;
    private readonly Func<long> _nowMs;
    private readonly bool _secure;
    private readonly bool _renew;

    public SessionHolder(HttpContext context, string keyName, CookieSigner signer, bool secure, bool renew = true, Func<long>? nowMs = null)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        KeyName = keyName;
        _signer = signer ?? throw new ArgumentNullException(nameof(signer));
        _secure = secure;
        _renew = renew;
        _nowMs = nowMs ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    public string KeyName { get; }
    public bool Accessed { get; private set; }
    public bool Loaded { get; private set; }
    public bool Removed { get; private set; }
    public SessionState? State { get; private set; }
    public int? PrevHash { get; private set; }
    public long? MaxAgeMs { get; private set; }
    public bool MaxAgeSession { get; private set; }
    public long? Expire { get; private set; }
    public bool RequireSave { get; private set; }
    public bool Committed { get; private set; }

    /// <summary>Session getter: loads from cookie on first access, returning null after removal.</summary>
    public SessionState? GetSession()
    {
        Accessed = true;
        if (Removed)
            return null;
        if (State is not null)
            return State;
        if (!Loaded)
            InitFromCookie();
        return State;
    }

    /// <summary>Session setter with an object: replaces the current session object.</summary>
    public void SetSessionObject(JsonObject value)
    {
        Accessed = true;
        Removed = false;
        Loaded = true;
        State = new SessionState(value);
        RequireSave = false;
    }

    /// <summary>Session setter with null: marks removal (cookie expired on commit).</summary>
    public void SetSessionNull()
    {
        Accessed = true;
        Removed = true;
        State = null;
    }

    public SessionState EnsureSession()
    {
        var current = GetSession();
        if (current is not null)
            return current;
        SetSessionObject(new JsonObject());
        return State!;
    }

    /// <summary>session.maxAge = milliseconds (forces a save).</summary>
    public void SetMaxAge(long maxAgeMs)
    {
        MaxAgeMs = maxAgeMs;
        MaxAgeSession = false;
        RequireSave = true;
    }

    private void InitFromCookie()
    {
        Loaded = true;
        var cookie = CookieCodec.GetSigned(_context, KeyName, _signer, _secure);
        if (string.IsNullOrEmpty(cookie))
        {
            State = new SessionState();
            return;
        }
        JsonNode? parsed;
        try
        {
            var bytes = CookieCodec.DecodeBase64Loose(cookie);
            var text = Encoding.UTF8.GetString(bytes);
            parsed = JsonNode.Parse(text);
        }
        catch
        {
            // koa-session: malformed JSON creates a new empty session without clearing the cookie
            State = new SessionState();
            return;
        }
        if (parsed is not JsonObject obj || !IsValid(obj))
        {
            State = new SessionState();
            return;
        }
        State = SessionState.FromRestored(obj, out var maxAgeMs, out var maxAgeSession, out var expire);
        MaxAgeMs = maxAgeMs;
        MaxAgeSession = maxAgeSession;
        Expire = expire;
        PrevHash = Crc32.Compute(JsonUtil.ToJson(State.ToJson()));
    }

    private bool IsValid(JsonObject obj)
    {
        if (obj.TryGetPropertyValue("_expire", out var expireNode) && SessionJson.IsTruthy(expireNode))
        {
            var expire = SessionJson.GetNumber(expireNode);
            if (expire.HasValue && expire.Value < _nowMs())
                return false;
        }
        return true;
    }

    /// <summary>Commits the session (autoCommit) by writing or expiring cookies.</summary>
    public void Commit()
    {
        if (Committed)
            return;
        if (!Accessed)
            return;
        Committed = true;
        if (Removed)
        {
            CookieCodec.AppendExpiredSessionCookie(_context, KeyName, _signer, _secure);
            return;
        }
        var state = State;
        if (state is null)
            return;

        string? reason = null;
        if (RequireSave)
        {
            reason = "force";
        }
        else
        {
            var prevHash = PrevHash;
            if ((prevHash is null or 0) && state.Count == 0)
                return;
            var hash = Crc32.Compute(JsonUtil.ToJson(state.ToJson()));
            if (prevHash != hash)
                reason = "changed";
            else if (_renew && !MaxAgeSession && Expire is { } expire && expire != 0 && MaxAgeMs is { } maxAge && maxAge != 0
                     && expire - _nowMs() < maxAge / 2.0)
                reason = "renew";
        }
        if (reason is null)
            return;
        Save(state);
    }

    private void Save(SessionState state)
    {
        var json = state.CloneData();
        var now = _nowMs();
        long numericMaxAge;
        var sessionMode = MaxAgeSession;
        if (sessionMode)
        {
            MaxAgeSession = false;
            MaxAgeMs = null;
            json["_session"] = true;
            numericMaxAge = OneDayMs;
        }
        else
        {
            numericMaxAge = MaxAgeMs is { } configured && configured != 0 ? configured : OneDayMs;
            json["_expire"] = now + numericMaxAge;
            json["_maxAge"] = numericMaxAge;
        }
        var payload = JsonUtil.ToJson(json);
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(payload));
        long? expiresMs = null;
        if (!sessionMode && MaxAgeMs is { } cookieMaxAge && cookieMaxAge != 0)
            expiresMs = now + cookieMaxAge;
        CookieCodec.AppendSignedSessionCookie(_context, KeyName, encoded, _signer, _secure, expiresMs, overwrite: true);
        PrevHash = Crc32.Compute(JsonUtil.ToJson(state.ToJson()));
        RequireSave = false;
        if (!sessionMode)
            Expire = now + numericMaxAge;
    }
}
