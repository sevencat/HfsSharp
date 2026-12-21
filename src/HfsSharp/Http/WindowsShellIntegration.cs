using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace HfsSharp.Http;

/// <summary>Minimal registry surface used by the Windows Explorer shell integration.</summary>
public interface IWindowsShellRegistry
{
    bool IsWindows { get; }
    string? GetString(string keyPath, string? name = null);
    void SetString(string keyPath, string? name, string value);
    void DeleteTree(string keyPath);
}

[SupportedOSPlatform("windows")]
internal static partial class RegistryNative
{
    [LibraryImport("advapi32.dll", EntryPoint = "RegDeleteTreeW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    internal static partial int RegDeleteTree(SafeRegistryHandle parent, string child);
}

/// <summary>Real HKCU registry access. The public surface stays callable on every platform.</summary>
public sealed class WindowsShellRegistry : IWindowsShellRegistry
{
    public bool IsWindows => OperatingSystem.IsWindows();

    public string? GetString(string keyPath, string? name = null) =>
        OperatingSystem.IsWindows() ? ReadString(keyPath, name) : null;

    public void SetString(string keyPath, string? name, string value)
    {
        if (OperatingSystem.IsWindows())
            WriteString(keyPath, name, value);
    }

    public void DeleteTree(string keyPath)
    {
        if (OperatingSystem.IsWindows())
            DeleteSubTree(keyPath);
    }

    [SupportedOSPlatform("windows")]
    private static string? ReadString(string keyPath, string? name)
    {
        using var key = Registry.CurrentUser.OpenSubKey(keyPath);
        return key?.GetValue(name ?? "") as string;
    }

    [SupportedOSPlatform("windows")]
    private static void WriteString(string keyPath, string? name, string value)
    {
        using var key = Registry.CurrentUser.CreateSubKey(keyPath, writable: true)
            ?? throw new InvalidOperationException("cannot open registry key " + keyPath);
        key.SetValue(name ?? "", value, RegistryValueKind.String);
    }

    [SupportedOSPlatform("windows")]
    private static void DeleteSubTree(string keyPath)
    {
        var separator = keyPath.LastIndexOf('\\');
        if (separator <= 0)
            return;
        using var parent = Registry.CurrentUser.OpenSubKey(keyPath[..separator], writable: true);
        if (parent is null)
            return;
        _ = RegistryNative.RegDeleteTree(parent.Handle, keyPath[(separator + 1)..]);
    }
}

/// <summary>
/// Installs the Explorer context-menu integration without spawning reg.exe or other child processes.
/// </summary>
public sealed class WindowsShellIntegration
{
    public const string StarKey = @"Software\Classes\*\shell\AddToHFS3";
    public const string DirectoryKey = @"Software\Classes\Directory\shell\AddToHFS3";

    private static readonly string[] Keys = [StarKey, DirectoryKey];

    private readonly IWindowsShellRegistry _registry;

    public WindowsShellIntegration(IWindowsShellRegistry registry)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
    }

    public bool IsWindows => _registry.IsWindows;

    public bool IsIntegrated()
    {
        if (!IsWindows)
            return false;
        foreach (var key in Keys)
        {
            if (!string.IsNullOrEmpty(_registry.GetString(key)))
                return true;
        }
        return false;
    }

    public void Install(string parent, string baseUrl, string iconPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(parent);
        ArgumentException.ThrowIfNullOrEmpty(baseUrl);

        var encodedParent = Convert.ToBase64String(Encoding.UTF8.GetBytes(parent));
        var command = BuildCommand(encodedParent, baseUrl);
        foreach (var key in Keys)
        {
            _registry.SetString(key, null, "Add to HFS (new)");
            _registry.SetString(key, "icon", iconPath);
            _registry.SetString(key + @"\command", null, command);
        }
    }

    public void Remove()
    {
        foreach (var key in Keys)
            _registry.DeleteTree(key);
    }

    public static string BuildCommand(string encodedParent, string baseUrl)
    {
        var schemeCheck = baseUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? "[Net.ServicePointManager]::ServerCertificateValidationCallback = {$true};"
            : "";
        var quotedUrl = EscapeSingleQuoted(baseUrl);
        return "powershell -NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -Command \""
            + "[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12;"
            + "$wsh = New-Object -ComObject Wscript.Shell;"
            + "$p = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('" + encodedParent + "'));"
            + "$b = @{parent=$p;source=@'\n%1\n'@} | ConvertTo-Json -Compress;"
            + "$b = [Text.Encoding]::UTF8.GetBytes($b);"
            + schemeCheck
            + "try {"
            + "$r = Invoke-WebRequest -Uri '" + quotedUrl + "/~/api/add_vfs' -UseBasicParsing -Method POST "
            + "-Headers @{'x-hfs-anti-csrf'='1'} -ContentType 'application/json' -TimeoutSec 3 -Body $b;"
            + "$j = $r.Content | ConvertFrom-Json; $j.link | Set-Clipboard;"
            + "$wsh.Popup('The link is ready to be pasted');"
            + "} catch { $wsh.Popup($_.Exception.Message + ' - " + quotedUrl + "', 0, 'Error', 16); }\"";
    }

    private static string EscapeSingleQuoted(string value) => value.Replace("'", "''", StringComparison.Ordinal);
}

/// <summary>
/// Admin APIs ported from api.vfs.ts: windows_integration, windows_integrated and windows_remove.
/// All handlers are registered as admin-only in <see cref="Register"/>.
/// </summary>
public sealed class AdminWindowsIntegrationApi
{
    private readonly WindowsShellIntegration _shell;

    public Func<ConfigPortStatus> PortStatus { get; set; }
    public Func<string> IconPath { get; set; } = () => Environment.ProcessPath ?? "";

    public AdminWindowsIntegrationApi(WindowsShellIntegration shell)
    {
        _shell = shell ?? throw new ArgumentNullException(nameof(shell));
        PortStatus = () => new ConfigPortStatus(false, false, 0, 0);
    }

    public void Register(ApiDispatcher api)
    {
        ArgumentNullException.ThrowIfNull(api);
        api.RegisterAdminJson("windows_integration", WindowsIntegrationAsync);
        api.RegisterAdminJson("windows_integrated", WindowsIntegratedAsync);
        api.RegisterAdminJson("windows_remove", WindowsRemoveAsync);
    }

    private Task<JsonNode?> WindowsIntegrationAsync(HttpContext context, HfsRequestState state, JsonObject p)
    {
        EnsureWindows();
        ApiParams.AssertTypes(p, "string", "parent");
        var parent = ApiParams.RequireString(p, "parent");
        if (!parent.StartsWith('/'))
            throw new ApiException(HfsUris.HttpBadRequest, "bad parent");
        _shell.Install(parent, ResolveLocalUrl(), IconPath());
        return Task.FromResult<JsonNode?>(new JsonObject());
    }

    private Task<JsonNode?> WindowsIntegratedAsync(HttpContext context, HfsRequestState state, JsonObject p) =>
        Task.FromResult<JsonNode?>(new JsonObject { ["is"] = _shell.IsIntegrated() });

    private Task<JsonNode?> WindowsRemoveAsync(HttpContext context, HfsRequestState state, JsonObject p)
    {
        EnsureWindows();
        _shell.Remove();
        return Task.FromResult<JsonNode?>(new JsonObject());
    }

    private void EnsureWindows()
    {
        if (!_shell.IsWindows)
            throw new ApiException(HfsUris.HttpNotAcceptable, "windows only");
    }

    private string ResolveLocalUrl()
    {
        var status = PortStatus();
        if (status.HttpListening && status.HttpPort > 0)
            return $"http://localhost:{status.HttpPort}";
        if (status.HttpsListening && status.HttpsPort > 0)
            return $"https://localhost:{status.HttpsPort}";
        throw new ApiException(HfsUris.HttpServiceUnavailable, "server not listening");
    }
}
