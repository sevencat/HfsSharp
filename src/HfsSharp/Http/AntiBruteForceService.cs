using System.Collections.Concurrent;
using System.Text.Json;
using HfsSharp.Accounts;
using HfsSharp.Config;
using HfsSharp.Foundation;
using HfsSharp.Plugins;
using Microsoft.AspNetCore.Http;

namespace HfsSharp.Http;

/// <summary>Defaults from plugins/antibrute/plugin.js.</summary>
public sealed record AntiBruteOptions(
    double IncrementSeconds = 5,
    double MaxSeconds = 60,
    int BlockAfter = 100,
    double BlockForHours = 24,
    string Exclude = "",
    int MaxQueuePerIp = 32,
    int MaxQueuePerAccount = 16,
    int MaxQueueGlobal = 512);

/// <summary>
/// Built-in C# replacement for HFS's antibrute plugin. Login attempts are queued
/// per IP/account, each failure increases the next-attempt delay, and repeated
/// failures add a permanent block rule for the offending IP.
/// </summary>
public sealed class AntiBruteForceService
{
    private sealed class PenaltyRecord
    {
        public readonly object Sync = new();
        public long Failures;
        public DateTimeOffset Next;
        public DateTimeOffset Expires;
        public int Waiting;
    }

    private sealed class Admission
    {
        public required string Ip { get; init; }
        public required string Account { get; init; }
        public required PenaltyRecord IpRecord { get; init; }
        public required PenaltyRecord AccountRecord { get; init; }
        public required SemaphoreSlim IpLane { get; init; }
        public required SemaphoreSlim AccountLane { get; init; }
        public bool LanesHeld { get; set; }
    }

    private const string UnknownAccount = "unknown\t";
    private readonly HfsConfigService _config;
    private readonly EventBus _events;
    private readonly BlockingRules _blocks;
    private readonly AccountService _accounts;
    private readonly Func<DateTimeOffset> _now;
    private readonly IDisposable _configSubscription;

    private readonly ConcurrentDictionary<string, PenaltyRecord> _byIp = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PenaltyRecord> _byAccount = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _laneByIp = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _laneByAccount = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<HttpContext, Admission> _active = new();
    private readonly object _queueSync = new();
    private int _waitingGlobal;

    public AntiBruteForceService(
        HfsConfigService config,
        EventBus events,
        BlockingRules blocks,
        AccountService accounts,
        Func<DateTimeOffset>? now = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _events = events ?? throw new ArgumentNullException(nameof(events));
        _blocks = blocks ?? throw new ArgumentNullException(nameof(blocks));
        _accounts = accounts ?? throw new ArgumentNullException(nameof(accounts));
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _configSubscription = config.Subscribe("plugins_config", _ => Options = ReadOptions(config.Current));
        Options = ReadOptions(config.Current);

        events.On("attemptingLogin", (args, _) => AttemptingLoginAsync((AuthEventArgs)args!));
        events.On<AuthEventArgs>("failedLogin", FailedLogin);
        events.On<AuthEventArgs>("loginAttemptFinished", LoginAttemptFinished);
        events.On<HttpContext>("login", context => OnLogin(context));
    }

    public AntiBruteOptions Options { get; private set; }

    /// <summary>True while the compiled-in antibrute plugin is enabled.</summary>
    public bool Enabled => PluginManifestPolicy.IsEnabled(_config.Current, AntiBrutePlugin.Id);

    public async Task<object?> AttemptingLoginAsync(AuthEventArgs args)
    {
        if (!Enabled || args.Ctx is null)
            return null;
        var ip = ResolveIp(args);
        if (string.IsNullOrEmpty(ip))
            return null;
        var account = GetAccountKey(args.Username);
        var options = Options;
        var ipRecord = GetRecord(_byIp, ip);
        var accountRecord = GetRecord(_byAccount, account);

        if (!TryReserve(ipRecord, accountRecord, options))
        {
            args.Ctx.Response.StatusCode = HfsUris.HttpTooManyRequests;
            return _events.Stop;
        }

        var ipLane = GetLane(_laneByIp, ip);
        var accountLane = GetLane(_laneByAccount, account);
        var admission = new Admission
        {
            Ip = ip,
            Account = account,
            IpRecord = ipRecord,
            AccountRecord = accountRecord,
            IpLane = ipLane,
            AccountLane = accountLane,
        };
        var releaseHere = true;
        try
        {
            await ipLane.WaitAsync(args.Ctx.RequestAborted).ConfigureAwait(false);
            await accountLane.WaitAsync(args.Ctx.RequestAborted).ConfigureAwait(false);
            admission.LanesHeld = true;
            await WaitForPenaltyAsync(args.Ctx, ipRecord, accountRecord, args.Ctx.RequestAborted).ConfigureAwait(false);

            if (IsSrp(args.Via))
            {
                ReleaseLanes(admission);
                admission.LanesHeld = false;
            }
            else
            {
                releaseHere = false;
                _active[args.Ctx] = admission;
            }
            return null;
        }
        catch (OperationCanceledException)
        {
            args.Ctx.Response.StatusCode = HfsUris.HttpTooManyRequests;
            return _events.Stop;
        }
        finally
        {
            if (releaseHere)
            {
                if (admission.LanesHeld)
                    ReleaseLanes(admission);
                ReleaseWaiting(admission);
            }
            DropIdleLane(_laneByIp, ip, ipLane);
            DropIdleLane(_laneByAccount, account, accountLane);
        }
    }

    public void FailedLogin(AuthEventArgs args)
    {
        if (!Enabled)
            return;
        var ip = ResolveIp(args);
        if (string.IsNullOrEmpty(ip))
            return;
        var now = _now();
        var attempts = Increase(GetRecord(_byIp, ip), now);
        Increase(GetRecord(_byAccount, GetAccountKey(args.Username)), now);

        var options = Options;
        if (attempts > options.BlockAfter && !PathUtil.IsIpLocalHost(ip) && !IsExcluded(ip))
        {
            var expire = options.BlockForHours > 0 ? now.AddHours(options.BlockForHours) : (DateTimeOffset?)null;
            _blocks.Add(
                new BlockRule(ip, "From antibrute plugin", expire),
                new BlockRule(ip, "From antibrute plugin"));
        }
    }

    private void LoginAttemptFinished(AuthEventArgs args)
    {
        if (args.Ctx is null || !_active.TryRemove(args.Ctx, out var admission))
            return;
        if (args.Success)
            ResetRecord(_byAccount, admission.Account);
        ReleaseWaiting(admission);
        ReleaseLanes(admission);
    }

    private void OnLogin(HttpContext? context)
    {
        if (context is null || !HfsRequestState.TryGet(context, out var state) || state?.Account is null)
            return;
        ResetRecord(_byAccount, GetAccountKey(state.Account.Username));
    }

    private bool TryReserve(PenaltyRecord ipRecord, PenaltyRecord accountRecord, AntiBruteOptions options)
    {
        lock (_queueSync)
        {
            lock (ipRecord.Sync)
            {
                lock (accountRecord.Sync)
                {
                    if (ipRecord.Waiting >= options.MaxQueuePerIp
                        || accountRecord.Waiting >= options.MaxQueuePerAccount
                        || _waitingGlobal >= options.MaxQueueGlobal)
                        return false;
                    ipRecord.Waiting++;
                    accountRecord.Waiting++;
                    _waitingGlobal++;
                    return true;
                }
            }
        }
    }

    private void ReleaseWaiting(Admission admission)
    {
        lock (_queueSync)
        {
            lock (admission.IpRecord.Sync)
                admission.IpRecord.Waiting = Math.Max(0, admission.IpRecord.Waiting - 1);
            lock (admission.AccountRecord.Sync)
                admission.AccountRecord.Waiting = Math.Max(0, admission.AccountRecord.Waiting - 1);
            _waitingGlobal = Math.Max(0, _waitingGlobal - 1);
        }
    }

    private async Task WaitForPenaltyAsync(HttpContext context, PenaltyRecord ipRecord, PenaltyRecord accountRecord, CancellationToken token)
    {
        var now = _now();
        DateTimeOffset Effective(PenaltyRecord record)
        {
            lock (record.Sync)
                return record.Expires > now && record.Next > now ? record.Next : now;
        }
        var wait = (long)Math.Max(0, Math.Max(Effective(ipRecord).ToUnixTimeMilliseconds(), Effective(accountRecord).ToUnixTimeMilliseconds()) - now.ToUnixTimeMilliseconds());
        if (wait <= 0)
            return;
        context.Response.Headers["x-anti-brute-force"] = wait.ToString(System.Globalization.CultureInfo.InvariantCulture);
        await Task.Delay((int)Math.Min(int.MaxValue, wait), token).ConfigureAwait(false);
    }

    private long Increase(PenaltyRecord record, DateTimeOffset now)
    {
        lock (record.Sync)
        {
            if (record.Expires <= now)
            {
                record.Failures = 0;
                record.Next = default;
            }
            var failures = ++record.Failures;
            var seconds = Math.Min(Options.MaxSeconds, failures * Options.IncrementSeconds);
            record.Next = (record.Next > now ? record.Next : now).AddMilliseconds(seconds * 1000);
            record.Expires = now.AddHours(24);
            return failures;
        }
    }

    private PenaltyRecord GetRecord(ConcurrentDictionary<string, PenaltyRecord> container, string key)
    {
        var now = _now();
        while (true)
        {
            var record = container.GetOrAdd(key, _ => new PenaltyRecord());
            lock (record.Sync)
            {
                if (record.Expires > now || record.Waiting > 0)
                    return record;
                record.Failures = 0;
                record.Next = default;
                return record;
            }
        }
    }

    private void ResetRecord(ConcurrentDictionary<string, PenaltyRecord> container, string key)
    {
        if (!container.TryGetValue(key, out var record))
            return;
        lock (record.Sync)
        {
            if (record.Waiting > 0)
            {
                record.Failures = 0;
                record.Next = default;
                record.Expires = default;
                return;
            }
        }
        container.TryRemove(key, out _);
    }

    private SemaphoreSlim GetLane(ConcurrentDictionary<string, SemaphoreSlim> container, string key) =>
        container.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));

    private static void ReleaseLanes(Admission admission)
    {
        admission.IpLane.Release();
        admission.AccountLane.Release();
        admission.LanesHeld = false;
    }

    private static void DropIdleLane(ConcurrentDictionary<string, SemaphoreSlim> container, string key, SemaphoreSlim lane)
    {
        if (lane.CurrentCount == 1)
            container.TryRemove(key, out _);
    }

    private string ResolveIp(AuthEventArgs args)
    {
        if (args.State is not null && !string.IsNullOrEmpty(args.State.ClientIp))
            return args.State.ClientIp;
        return args.Ctx.Connection.RemoteIpAddress?.ToString() ?? "";
    }

    private string GetAccountKey(string? username)
    {
        var account = _accounts.GetAccount(username);
        return account?.Username ?? UnknownAccount;
    }

    private bool IsExcluded(string ip)
    {
        var mask = Options.Exclude;
        if (string.IsNullOrWhiteSpace(mask))
            return false;
        try { return NetMatcher.Cached(mask)(ip); }
        catch (Exception ex)
        {
            Console.Error.WriteLine("bad antibrute exclude mask: " + ex.Message);
            return false;
        }
    }

    private static bool IsSrp(string? via) => string.Equals(via, "srp", StringComparison.OrdinalIgnoreCase);

    private static AntiBruteOptions ReadOptions(HfsConfig cfg)
    {
        if (!cfg.PluginsConfig.TryGetValue("antibrute", out var element)
            || element.ValueKind != JsonValueKind.Object)
            return new AntiBruteOptions();
        using var doc = JsonDocument.Parse(element.GetRawText());
        var root = doc.RootElement;
        double Number(string name, double fallback)
        {
            if (!root.TryGetProperty(name, out var value))
                return fallback;
            if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number))
                return number;
            return fallback;
        }
        int Integer(string name, int fallback)
        {
            if (!root.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Number)
                return fallback;
            return value.TryGetInt32(out var number) ? number : fallback;
        }
        string Text(string name, string fallback) =>
            root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() ?? fallback
                : fallback;
        return new AntiBruteOptions(
            Number("increment", 5),
            Number("max", 60),
            Integer("blockAfter", 100),
            Number("blockForHours", 24),
            Text("exclude", ""),
            Integer("maxQueuePerIp", 32),
            Integer("maxQueuePerAccount", 16),
            Integer("maxQueueGlobal", 512));
    }
}
