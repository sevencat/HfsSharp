using System.Text.RegularExpressions;
using HfsSharp.Accounts;
using HfsSharp.Config;
using HfsSharp.Foundation;

namespace HfsSharp.Http;

/// <summary>
/// Admin-panel access checks mirroring HFS's ctxAdminAccess / preventAdminAccess / anyAccountCanLoginAdmin.
/// </summary>
public static class AdminAccessPolicy
{
    private static readonly Regex LocalHostHeaderRegex = new(
        @"^(?:|localhost|127\.0\.0\.1|\[::1])(?::\d+)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static bool PreventAdminAccess(HfsRequestState state, HfsConfig cfg)
    {
        if (PathUtil.IsIpLocalHost(state.ClientIp))
            return state.WhenProxyDetected is not null;
        // admin_net: empty mask allows everything (makeNetMatcher(v, true))
        var matcher = NetMatcher.Cached(cfg.AdminNet, emptyMaskReturns: true);
        return !matcher(state.ClientIp);
    }

    /// <summary>Whether the request's current account (if any) can access the admin panel.</summary>
    public static bool CtxAdminAccess(HfsRequestState state, HfsConfig cfg, AccountService accounts, Account? account)
    {
        if (PreventAdminAccess(state, cfg))
            return false;
        if (state.WhenProxyDetected is null && cfg.LocalhostAdmin
            && PathUtil.IsIpLocalHost(state.ClientIp)
            && LocalHostHeaderRegex.IsMatch(state.Host))
            return true;
        return account is not null && accounts.AccountCanLoginAdmin(account);
    }

    public static bool AnyAccountCanLoginAdmin(AccountService accounts) => accounts.AnyAccountCanLoginAdmin();
}
