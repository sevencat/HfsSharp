using System.Text;
using System.Text.Json.Nodes;
using HfsSharp.Http;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace HfsSharp.Tests;

public sealed class WindowsShellIntegrationTests
{
    private readonly FakeRegistry _registry = new() { IsWindows = true };
    private readonly WindowsShellIntegration _shell;
    private readonly ApiDispatcher _api;
    private readonly AdminWindowsIntegrationApi _admin;
    private bool _allowAdmin = true;
    private bool _listening = true;

    public WindowsShellIntegrationTests()
    {
        _shell = new WindowsShellIntegration(_registry);
        _admin = new AdminWindowsIntegrationApi(_shell)
        {
            IconPath = () => @"C:\hfs\hfs.exe",
            PortStatus = () => new ConfigPortStatus(_listening, false, 8080, 0),
        };
        _api = new ApiDispatcher
        {
            AdminAccess = (_, _) => _allowAdmin,
            AdminPossible = () => true,
        };
        _admin.Register(_api);
    }

    private async Task<(int Status, JsonNode? Json)> CallAsync(
        string api, JsonObject parameters, string method = "POST")
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Path = "/~/api/" + api;
        context.Request.Host = new HostString("example.com");
        context.Request.Headers["x-hfs-anti-csrf"] = "1";
        context.Response.Body = new MemoryStream();
        var state = new HfsRequestState
        {
            Context = context,
            ClientIp = "203.0.113.9",
            Host = "example.com",
            Path = "/",
            OriginalPath = "/",
            Query = new JsonObject(),
            Params = parameters,
            GetOrHead = method == "GET",
        };
        context.Items[HfsRequestState.ItemKey] = state;
        await _api.DispatchAsync(context, state, api);
        var text = Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray());
        var json = context.Response.ContentType?.StartsWith("application/json", StringComparison.Ordinal) == true
            ? JsonNode.Parse(text)
            : null;
        return (context.Response.StatusCode, json);
    }

    [Fact]
    public void Install_Writes_Both_Shell_Keys_And_Remove_Clears_Them()
    {
        _shell.Install("/src", "http://localhost:8080", @"C:\hfs\hfs.exe");

        Assert.True(_shell.IsIntegrated());
        foreach (var key in new[] { WindowsShellIntegration.StarKey, WindowsShellIntegration.DirectoryKey })
        {
            Assert.Equal("Add to HFS (new)", _registry.GetString(key));
            Assert.Equal(@"C:\hfs\hfs.exe", _registry.GetString(key, "icon"));
            var command = _registry.GetString(key + @"\command");
            Assert.NotNull(command);
            Assert.Contains(Convert.ToBase64String(Encoding.UTF8.GetBytes("/src")), command!);
            Assert.Contains("http://localhost:8080/~/api/add_vfs", command!);
            Assert.Contains("%1", command!);
        }

        _shell.Remove();
        Assert.False(_shell.IsIntegrated());
        Assert.False(_registry.Contains(WindowsShellIntegration.StarKey));
        Assert.False(_registry.Contains(WindowsShellIntegration.DirectoryKey));
    }

    [Fact]
    public void BuildCommand_Uses_Https_Bypass_And_Escapes_Url()
    {
        var http = WindowsShellIntegration.BuildCommand("abc", "http://localhost:8080");
        Assert.DoesNotContain("ServerCertificateValidationCallback", http);

        var https = WindowsShellIntegration.BuildCommand("abc", "https://localhost:8443");
        Assert.Contains("ServerCertificateValidationCallback", https);

        var quoted = WindowsShellIntegration.BuildCommand("abc", "http://localhost/o'hara");
        Assert.Contains("o''hara/~/api/add_vfs", quoted);
    }

    [Fact]
    public async Task Apis_Run_The_Integration_Lifecycle()
    {
        var (initialStatus, initial) = await CallAsync("windows_integrated", new JsonObject(), "GET");
        Assert.Equal(HfsUris.HttpOk, initialStatus);
        Assert.False(initial!["is"]!.GetValue<bool>());

        var (installStatus, _) = await CallAsync("windows_integration", new JsonObject { ["parent"] = "/src" });
        Assert.Equal(HfsUris.HttpOk, installStatus);
        var command = _registry.GetString(WindowsShellIntegration.StarKey + @"\command");
        Assert.Contains(Convert.ToBase64String(Encoding.UTF8.GetBytes("/src")), command!);

        var (integratedStatus, integrated) = await CallAsync("windows_integrated", new JsonObject(), "GET");
        Assert.Equal(HfsUris.HttpOk, integratedStatus);
        Assert.True(integrated!["is"]!.GetValue<bool>());

        var (removeStatus, _) = await CallAsync("windows_remove", new JsonObject());
        Assert.Equal(HfsUris.HttpOk, removeStatus);

        var (finalStatus, final) = await CallAsync("windows_integrated", new JsonObject(), "GET");
        Assert.Equal(HfsUris.HttpOk, finalStatus);
        Assert.False(final!["is"]!.GetValue<bool>());
    }

    [Fact]
    public async Task WindowsIntegration_Validates_Parent()
    {
        var (badType, _) = await CallAsync("windows_integration", new JsonObject { ["parent"] = 7 });
        Assert.Equal(HfsUris.HttpBadRequest, badType);

        var (relative, _) = await CallAsync("windows_integration", new JsonObject { ["parent"] = "src" });
        Assert.Equal(HfsUris.HttpBadRequest, relative);
    }

    [Fact]
    public async Task WindowsIntegration_Requires_Admin_Access()
    {
        _allowAdmin = false;
        Assert.Equal(HfsUris.HttpUnauthorized,
            (await CallAsync("windows_integration", new JsonObject { ["parent"] = "/" })).Status);
        Assert.Equal(HfsUris.HttpUnauthorized,
            (await CallAsync("windows_integrated", new JsonObject(), "GET")).Status);
        Assert.Equal(HfsUris.HttpUnauthorized,
            (await CallAsync("windows_remove", new JsonObject())).Status);
    }

    [Fact]
    public async Task WindowsIntegration_Rejects_Non_Windows_Hosts()
    {
        _registry.IsWindows = false;

        var (status, integrated) = await CallAsync("windows_integrated", new JsonObject(), "GET");
        Assert.Equal(HfsUris.HttpOk, status);
        Assert.False(integrated!["is"]!.GetValue<bool>());

        Assert.Equal(HfsUris.HttpNotAcceptable,
            (await CallAsync("windows_integration", new JsonObject { ["parent"] = "/" })).Status);
        Assert.Equal(HfsUris.HttpNotAcceptable,
            (await CallAsync("windows_remove", new JsonObject())).Status);
    }

    [Fact]
    public async Task WindowsIntegration_Requires_A_Listening_Port()
    {
        _listening = false;
        var (status, _) = await CallAsync("windows_integration", new JsonObject { ["parent"] = "/" });
        Assert.Equal(HfsUris.HttpServiceUnavailable, status);
    }

    private sealed class FakeRegistry : IWindowsShellRegistry
    {
        private readonly Dictionary<string, Dictionary<string, string>> _keys =
            new(StringComparer.OrdinalIgnoreCase);

        public bool IsWindows { get; set; }

        public string? GetString(string keyPath, string? name = null) =>
            _keys.TryGetValue(keyPath, out var values) && values.TryGetValue(name ?? "", out var text)
                ? text
                : null;

        public void SetString(string keyPath, string? name, string value)
        {
            if (!_keys.TryGetValue(keyPath, out var values))
                _keys[keyPath] = values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            values[name ?? ""] = value;
        }

        public void DeleteTree(string keyPath)
        {
            var prefix = keyPath.TrimEnd('\\') + "\\";
            foreach (var key in _keys.Keys
                         .Where(key => key.Equals(keyPath, StringComparison.OrdinalIgnoreCase)
                             || key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                         .ToList())
                _keys.Remove(key);
        }

        public bool Contains(string keyPath) => _keys.ContainsKey(keyPath);
    }
}
