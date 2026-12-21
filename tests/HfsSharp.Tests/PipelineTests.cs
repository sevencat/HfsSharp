using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HfsSharp.Config;
using HfsSharp.Foundation;
using HfsSharp.Http;
using HfsSharp.Logging;
using HfsSharp.Storage;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace HfsSharp.Tests;

internal sealed class PipelineFixture : IAsyncDisposable
{
    private readonly string _dir;
    private readonly HfsStore _store;

    private PipelineFixture(string dir, HfsStore store, HfsConfigService config, EventBus events, LogManager logs, HfsHost host, HttpClient client, int port)
    {
        _dir = dir;
        _store = store;
        Config = config;
        Events = events;
        Logs = logs;
        Host = host;
        Client = client;
        Port = port;
    }

    public HfsConfigService Config { get; }
    public EventBus Events { get; }
    public LogManager Logs { get; }
    public HfsHost Host { get; }
    public HttpClient Client { get; }
    public int Port { get; }
    public string BaseUrl => $"http://127.0.0.1:{Port}";
    public string LogsDir => Path.Combine(_dir, "logs");

    private static int GetFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static JsonElement Json(string raw) => JsonDocument.Parse(raw).RootElement.Clone();

    public static async Task<PipelineFixture> CreateAsync(
        Action<HfsConfigService>? configure = null,
        Action<PipelineHooks>? configureHooks = null,
        Action<ApiDispatcher>? configureApi = null,
        bool enableHealth = true,
        int apiBodyMaxBytes = HfsPipeline.DefaultApiBodyMaxBytes)
    {
        var dir = Path.Combine(Path.GetTempPath(), "hfs-pipeline-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var store = new HfsStore(Path.Combine(dir, "hfs.blite"));
        var config = new HfsConfigService(store);
        var port = GetFreePort();
        var accessLog = Path.Combine(dir, "logs", "access.log");
        var errorLog = Path.Combine(dir, "logs", "access-error.log");
        config.SetValues(new Dictionary<string, JsonElement?>
        {
            ["port"] = Json(port.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            ["https_port"] = Json("-1"),
            ["listen_interface"] = Json("\"127.0.0.1\""),
            ["force_https"] = Json("false"),
            ["log"] = Json("\"" + accessLog.Replace("\\", "\\\\") + "\""),
            ["error_log"] = Json("\"" + errorLog.Replace("\\", "\\\\") + "\""),
            ["log_rotation"] = Json("\"\""),
            ["dont_log_net"] = Json("\"\""),
            ["open_browser_at_start"] = Json("false"),
        });
        configure?.Invoke(config);

        var events = new EventBus();
        var logs = new LogManager(config, events, enableDebugLog: false);
        var api = new ApiDispatcher();
        configureApi?.Invoke(api);
        var hooks = new PipelineHooks();
        configureHooks?.Invoke(hooks);

        var host = HfsHost.Create(new HfsHostOptions
        {
            Config = config,
            Events = events,
            Logs = logs,
            Api = api,
            Hooks = hooks,
            EnableHealthEndpoint = enableHealth,
            ApiBodyMaxBytes = apiBodyMaxBytes,
        });
        try
        {
            await host.StartAsync();
        }
        catch
        {
            await host.DisposeAsync();
            logs.Dispose();
            store.Dispose();
            try { Directory.Delete(dir, recursive: true); } catch { }
            throw;
        }

        var client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port}"),
            Timeout = TimeSpan.FromSeconds(15),
        };
        return new PipelineFixture(dir, store, config, events, logs, host, client, port);
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await Host.DisposeAsync();
        Logs.Dispose();
        _store.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    public async Task<string[]> ReadAccessLogAsync()
    {
        var path = Path.Combine(LogsDir, "access.log");
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (DateTime.UtcNow < deadline)
        {
            if (File.Exists(path))
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                var lines = new List<string>();
                while (reader.ReadLine() is { } line)
                    lines.Add(line);
                if (lines.Count > 0)
                    return [.. lines];
            }
            await Task.Delay(30);
        }
        return [];
    }
}

public class PipelineTests
{
    private static JsonElement Json(string raw) => JsonDocument.Parse(raw).RootElement.Clone();

    private static JsonObject ToJson(HttpContent content, bool parseAsJson = true)
    {
        var text = content.ReadAsStringAsync().GetAwaiter().GetResult();
        return parseAsJson ? JsonNode.Parse(text)!.AsObject() : new JsonObject { ["raw"] = text };
    }

    private static HttpRequestMessage Request(HttpMethod method, string path, string? host = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (host is not null)
            request.Headers.Host = host;
        return request;
    }

    [Fact]
    public async Task Unknown_Path_Returns_404_Error_Page()
    {
        await using var f = await PipelineFixture.CreateAsync();

        var response = await f.Client.GetAsync("/");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("<h1>Not found</h1>", body);
        Assert.Contains("href=\"/\"", body);
        Assert.False(response.Headers.Contains("Server"));
    }

    [Fact]
    public async Task Admin_Redirects_To_Trailing_Slash_And_Placeholders_404()
    {
        await using var f = await PipelineFixture.CreateAsync();

        var redirect = await f.Client.GetAsync("/~/admin");
        Assert.Equal(HttpStatusCode.Found, redirect.StatusCode);
        Assert.Equal("/~/admin/", redirect.Headers.Location?.OriginalString);

        foreach (var path in new[] { "/~/admin/", "/~/admin/index.html", "/~/frontend/", "/~/icons/a.png", "/~/plugins/foo/bar" })
        {
            var response = await f.Client.GetAsync(path);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
    }

    [Fact]
    public async Task Admin_Redirect_Uses_Validated_Forwarded_Prefix()
    {
        await using var f = await PipelineFixture.CreateAsync(config =>
        {
            config.SetValue("proxies", Json("1"));
        });

        var request = Request(HttpMethod.Get, "/~/admin");
        request.Headers.TryAddWithoutValidation("X-Forwarded-For", "203.0.113.10");
        request.Headers.TryAddWithoutValidation("X-Forwarded-Prefix", "/sub");
        var response = await f.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.Equal("/sub/~/admin/", response.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task GuiFiles_Hook_Serves_Admin_Only_Directly()
    {
        await using var f = await PipelineFixture.CreateAsync(
            config =>
            {
                config.SetValue("proxies", Json("1"));
            },
            hooks =>
            {
                hooks.GuiFiles = async (ctx, _) =>
                {
                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentType = "text/html";
                    await ctx.Response.WriteAsync("ADMIN-UI");
                    return true;
                };
            });

        // direct loopback request: allowed
        var direct = await f.Client.GetAsync("/~/admin/");
        Assert.Equal(HttpStatusCode.OK, direct.StatusCode);
        Assert.Equal("ADMIN-UI", await direct.Content.ReadAsStringAsync());

        // proxied loopback report: rejected (whenProxyDetected)
        var hidden = Request(HttpMethod.Get, "/~/admin/");
        hidden.Headers.TryAddWithoutValidation("X-Forwarded-For", "127.0.0.1");
        var proxied = await f.Client.SendAsync(hidden);
        Assert.Equal(HttpStatusCode.Forbidden, proxied.StatusCode);
        var body = await proxied.Content.ReadAsStringAsync();
        Assert.Contains("<h1>Forbidden</h1>", body);
    }

    [Fact]
    public async Task Api_Csrf_And_Invalid_Errors()
    {
        await using var f = await PipelineFixture.CreateAsync();

        var noCsrf = await f.Client.PostAsync("/~/api/echo", new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.Equal((HttpStatusCode)418, noCsrf.StatusCode);
        Assert.Equal("missing header x-hfs-anti-csrf:1", await noCsrf.Content.ReadAsStringAsync());

        var unknownPost = new HttpRequestMessage(HttpMethod.Post, "/~/api/echo")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json"),
        };
        unknownPost.Headers.TryAddWithoutValidation("x-hfs-anti-csrf", "1");
        var invalidPost = await f.Client.SendAsync(unknownPost);
        Assert.Equal(HttpStatusCode.BadRequest, invalidPost.StatusCode);
        Assert.Equal("invalid api", await invalidPost.Content.ReadAsStringAsync());

        // get_* APIs are csrf-safe but still invalid when unregistered
        var invalidGet = await f.Client.GetAsync("/~/api/get_missing");
        Assert.Equal(HttpStatusCode.BadRequest, invalidGet.StatusCode);
        Assert.Equal("invalid api", await invalidGet.Content.ReadAsStringAsync());

        // non get_ API via GET requires the header
        var protectedGet = await f.Client.GetAsync("/~/api/secure");
        Assert.Equal((HttpStatusCode)418, protectedGet.StatusCode);
    }

    [Fact]
    public async Task Api_Receives_PostJson_And_GetQuery_Params_With_State()
    {
        await using var f = await PipelineFixture.CreateAsync(configureApi: api =>
        {
            api.Register("echo", async (ctx, state, parameters) =>
            {
                var payload = new JsonObject
                {
                    ["method"] = ctx.Request.Method,
                    ["path"] = state.Path,
                    ["originalUrl"] = state.OriginalUrl,
                    ["params"] = parameters.DeepClone(),
                    ["clientIp"] = state.ClientIp,
                    ["host"] = state.Host,
                    ["revProxyPath"] = state.RevProxyPath,
                    ["getOrHead"] = state.GetOrHead,
                };
                ctx.Response.ContentType = "application/json";
                await ctx.Response.WriteAsync(payload.ToJsonString());
            });
        });

        // POST with JSON body
        var post = new HttpRequestMessage(HttpMethod.Post, "/~/api/echo?ignored=1")
        {
            Content = new StringContent("{\"a\":\"1\",\"b\":[2,3]}", Encoding.UTF8, "application/json"),
        };
        post.Headers.TryAddWithoutValidation("x-hfs-anti-csrf", "1");
        var postResponse = await f.Client.SendAsync(post);
        Assert.Equal(HttpStatusCode.OK, postResponse.StatusCode);
        var postJson = JsonNode.Parse(await postResponse.Content.ReadAsStringAsync())!.AsObject();
        Assert.Equal("POST", postJson["method"]!.GetValue<string>());
        Assert.Equal("/~/api/echo", postJson["path"]!.GetValue<string>());
        Assert.Equal("/~/api/echo?ignored=1", postJson["originalUrl"]!.GetValue<string>());
        Assert.Equal("1", postJson["params"]!["a"]!.GetValue<string>());
        Assert.Equal(2, postJson["params"]!["b"]!.AsArray().Count);
        Assert.Equal("127.0.0.1", postJson["clientIp"]!.GetValue<string>());
        Assert.False(postJson["getOrHead"]!.GetValue<bool>());

        // POST with invalid JSON body -> empty params, handler still invoked
        var badJson = new HttpRequestMessage(HttpMethod.Post, "/~/api/echo")
        {
            Content = new StringContent("not json", Encoding.UTF8, "application/json"),
        };
        badJson.Headers.TryAddWithoutValidation("x-hfs-anti-csrf", "1");
        var badResponse = await f.Client.SendAsync(badJson);
        Assert.Equal(HttpStatusCode.OK, badResponse.StatusCode);
        var badJsonBody = JsonNode.Parse(await badResponse.Content.ReadAsStringAsync())!.AsObject();
        Assert.Empty(badJsonBody["params"]!.AsObject());

        // GET query params, repeated key becomes array, plus decoded
        var getRequest = new HttpRequestMessage(HttpMethod.Get, "/~/api/echo?x=1&x=2&y=a+b");
        getRequest.Headers.TryAddWithoutValidation("x-hfs-anti-csrf", "1");
        var getResponse = await f.Client.SendAsync(getRequest);
        Assert.Equal(HttpStatusCode.OK, getResponse.StatusCode);
        var getJson = JsonNode.Parse(await getResponse.Content.ReadAsStringAsync())!.AsObject();
        Assert.Equal("GET", getJson["method"]!.GetValue<string>());
        Assert.Equal(2, getJson["params"]!["x"]!.AsArray().Count);
        Assert.Equal("a b", getJson["params"]!["y"]!.GetValue<string>());
        Assert.True(getJson["getOrHead"]!.GetValue<bool>());
    }

    [Fact]
    public async Task ParamsDecoder_Rejects_Oversized_Bodies_With_413()
    {
        await using var f = await PipelineFixture.CreateAsync(
            apiBodyMaxBytes: 32,
            configureApi: api =>
            {
                api.Register("echo", async (ctx, _, _) =>
                {
                    await ctx.Response.WriteAsync("ok");
                });
            });

        var request = new HttpRequestMessage(HttpMethod.Post, "/~/api/echo")
        {
            Content = new StringContent(new string('x', 200), Encoding.UTF8, "application/json"),
        };
        request.Headers.TryAddWithoutValidation("x-hfs-anti-csrf", "1");
        var response = await f.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.True(response.Headers.ConnectionClose);
    }

    [Fact]
    public async Task Compression_Gzip_Threshold_Mime_And_Identity()
    {
        var bigText = new string('a', 6000);
        var bigBytes = Encoding.UTF8.GetBytes(bigText);
        await using var f = await PipelineFixture.CreateAsync(configureApi: api =>
        {
            api.Register("get_big", async (ctx, _, _) =>
            {
                ctx.Response.ContentType = "text/plain; charset=utf-8";
                ctx.Response.ContentLength = bigBytes.Length;
                await ctx.Response.Body.WriteAsync(bigBytes);
            });
            api.Register("get_small", async (ctx, _, _) =>
            {
                var small = Encoding.UTF8.GetBytes("hello");
                ctx.Response.ContentType = "text/plain; charset=utf-8";
                ctx.Response.ContentLength = small.Length;
                await ctx.Response.Body.WriteAsync(small);
            });
            api.Register("get_png", async (ctx, _, _) =>
            {
                ctx.Response.ContentType = "image/png";
                ctx.Response.ContentLength = bigBytes.Length;
                await ctx.Response.Body.WriteAsync(bigBytes);
            });
        });

        // gzip accepted -> compressed
        var gzipRequest = new HttpRequestMessage(HttpMethod.Get, "/~/api/get_big");
        gzipRequest.Headers.TryAddWithoutValidation("Accept-Encoding", "gzip, deflate");
        var gzipResponse = await f.Client.SendAsync(gzipRequest);
        Assert.Equal("gzip", gzipResponse.Content.Headers.ContentEncoding.ToString());
        Assert.Contains("Accept-Encoding", gzipResponse.Headers.Vary.ToString());
        await using (var raw = await gzipResponse.Content.ReadAsStreamAsync())
        await using (var gz = new GZipStream(raw, CompressionMode.Decompress))
        using (var reader = new StreamReader(gz, Encoding.UTF8))
            Assert.Equal(bigText, await reader.ReadToEndAsync());

        // no Accept-Encoding -> identity
        var plain = await f.Client.GetAsync("/~/api/get_big");
        Assert.Empty(plain.Content.Headers.ContentEncoding);
        Assert.Equal(bigText, await plain.Content.ReadAsStringAsync());

        // below threshold -> identity
        var smallRequest = new HttpRequestMessage(HttpMethod.Get, "/~/api/get_small");
        smallRequest.Headers.TryAddWithoutValidation("Accept-Encoding", "gzip");
        var small = await f.Client.SendAsync(smallRequest);
        Assert.Empty(small.Content.Headers.ContentEncoding);
        Assert.Equal("hello", await small.Content.ReadAsStringAsync());

        // MIME filter excludes image/png
        var pngRequest = new HttpRequestMessage(HttpMethod.Get, "/~/api/get_png");
        pngRequest.Headers.TryAddWithoutValidation("Accept-Encoding", "gzip");
        var png = await f.Client.SendAsync(pngRequest);
        Assert.Empty(png.Content.Headers.ContentEncoding);

        // identity preferred over gzip by quality
        var qRequest = new HttpRequestMessage(HttpMethod.Get, "/~/api/get_big");
        qRequest.Headers.TryAddWithoutValidation("Accept-Encoding", "identity;q=1, gzip;q=0.5");
        var qResponse = await f.Client.SendAsync(qRequest);
        Assert.Empty(qResponse.Content.Headers.ContentEncoding);

        // gzip rejected with q=0 -> identity
        var q0Request = new HttpRequestMessage(HttpMethod.Get, "/~/api/get_big");
        q0Request.Headers.TryAddWithoutValidation("Accept-Encoding", "gzip;q=0");
        var q0 = await f.Client.SendAsync(q0Request);
        Assert.Empty(q0.Content.Headers.ContentEncoding);
    }

    [Fact]
    public async Task ForceHttps_Redirect_Uses_Forwarded_Client_And_Keeps_Method()
    {
        int? httpsPort = 8443;
        await using var f = await PipelineFixture.CreateAsync(
            config =>
            {
                config.SetValues(new Dictionary<string, JsonElement?>
                {
                    ["proxies"] = Json("1"),
                    ["force_https"] = Json("true"),
                });
            },
            hooks =>
            {
                hooks.HttpsWorkingPort = () => httpsPort;
            });

        // remote client (via forwarded ip) is redirected to https with the same method status
        var request = new HttpRequestMessage(HttpMethod.Post, "/path?q=1");
        request.Headers.Host = "example.com";
        request.Headers.TryAddWithoutValidation("X-Forwarded-For", "203.0.113.5");
        var response = await f.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.TemporaryRedirect, response.StatusCode);
        Assert.Equal("https://example.com:8443/path?q=1", response.Headers.Location?.OriginalString);

        // localhost is exempt (no redirect): /health answers 200
        var local = await f.Client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, local.StatusCode);

        // HTTPS not actually listening -> no redirect
        httpsPort = null;
        var request2 = new HttpRequestMessage(HttpMethod.Get, "/path");
        request2.Headers.Host = "example.com";
        request2.Headers.TryAddWithoutValidation("X-Forwarded-For", "203.0.113.5");
        var response2 = await f.Client.SendAsync(request2);
        Assert.Equal(HttpStatusCode.NotFound, response2.StatusCode);
    }

    [Fact]
    public async Task ForceAddress_And_Roots_Rewriting()
    {
        await using var f = await PipelineFixture.CreateAsync(
            config =>
            {
                config.SetValues(new Dictionary<string, JsonElement?>
                {
                    ["proxies"] = Json("1"),
                    ["force_address"] = Json("true"),
                    ["roots"] = Json("{\"files.example.com\":\"/files\",\"*.other.com\":\"/x/\"}"),
                });
            },
            hooks =>
            {
                hooks.SharedFiles = async (ctx, state) =>
                {
                    if (state.Path == "/~/api/echo")
                        return false;
                    var payload = new JsonObject
                    {
                        ["path"] = state.Path,
                        ["originalPath"] = state.OriginalPath,
                        ["root"] = state.Root,
                        ["log"] = state.DontLog,
                    };
                    ctx.Response.ContentType = "application/json";
                    await ctx.Response.WriteAsync(payload.ToJsonString());
                    return true;
                };
            },
            configureApi: api =>
            {
                api.Register("get_path", async (ctx, state, parameters) =>
                {
                    var payload = new JsonObject
                    {
                        ["path"] = state.Path,
                        ["params"] = parameters.DeepClone(),
                        ["root"] = state.Root,
                    };
                    ctx.Response.ContentType = "application/json";
                    await ctx.Response.WriteAsync(payload.ToJsonString());
                });
            });

        // unknown host with force_address and non-local client: connection aborted
        var denied = new HttpRequestMessage(HttpMethod.Get, "/hello.txt");
        denied.Headers.Host = "bad.example.com";
        denied.Headers.TryAddWithoutValidation("X-Forwarded-For", "203.0.113.9");
        await Assert.ThrowsAnyAsync<Exception>(() => f.Client.SendAsync(denied));

        // matching root: path is rewritten with the root prefix
        var allowed = new HttpRequestMessage(HttpMethod.Get, "/hello.txt");
        allowed.Headers.Host = "files.example.com";
        allowed.Headers.TryAddWithoutValidation("X-Forwarded-For", "203.0.113.9");
        var allowedResponse = await f.Client.SendAsync(allowed);
        Assert.Equal(HttpStatusCode.OK, allowedResponse.StatusCode);
        var allowedJson = JsonNode.Parse(await allowedResponse.Content.ReadAsStringAsync())!.AsObject();
        Assert.Equal("/files/hello.txt", allowedJson["path"]!.GetValue<string>());
        Assert.Equal("/hello.txt", allowedJson["originalPath"]!.GetValue<string>());
        Assert.Equal("/files/", allowedJson["root"]!.GetValue<string>());

        // api with root: only uri* params are rewritten, path stays the api path
        var apiRequest = new HttpRequestMessage(HttpMethod.Get, "/~/api/get_path?uri=/sub&x=1");
        apiRequest.Headers.Host = "sub.other.com";
        apiRequest.Headers.TryAddWithoutValidation("X-Forwarded-For", "203.0.113.9");
        var apiResponse = await f.Client.SendAsync(apiRequest);
        Assert.Equal(HttpStatusCode.OK, apiResponse.StatusCode);
        var apiJson = JsonNode.Parse(await apiResponse.Content.ReadAsStringAsync())!.AsObject();
        Assert.Equal("/x/sub", apiJson["params"]!["uri"]!.GetValue<string>());
        Assert.Equal("1", apiJson["params"]!["x"]!.GetValue<string>());
        Assert.Equal("/x/", apiJson["root"]!.GetValue<string>());
        Assert.Equal("/~/api/get_path", apiJson["path"]!.GetValue<string>());
    }

    [Fact]
    public async Task ForwardedPrefix_And_ClientIp_Respect_Proxies()
    {
        await using var f = await PipelineFixture.CreateAsync(
            config => config.SetValue("proxies", Json("1")),
            configureApi: api =>
            {
                api.Register("get_info", async (ctx, state, _) =>
                {
                    var payload = new JsonObject
                    {
                        ["clientIp"] = state.ClientIp,
                        ["revProxyPath"] = state.RevProxyPath,
                    };
                    ctx.Response.ContentType = "application/json";
                    await ctx.Response.WriteAsync(payload.ToJsonString());
                });
            });

        var okRequest = new HttpRequestMessage(HttpMethod.Get, "/~/api/get_info");
        okRequest.Headers.TryAddWithoutValidation("X-Forwarded-For", "203.0.113.7");
        okRequest.Headers.TryAddWithoutValidation("X-Forwarded-Prefix", "/sub");
        var ok = JsonNode.Parse(await (await f.Client.SendAsync(okRequest)).Content.ReadAsStringAsync())!.AsObject();
        Assert.Equal("203.0.113.7", ok["clientIp"]!.GetValue<string>());
        Assert.Equal("/sub", ok["revProxyPath"]!.GetValue<string>());

        var invalidRequest = new HttpRequestMessage(HttpMethod.Get, "/~/api/get_info");
        invalidRequest.Headers.TryAddWithoutValidation("X-Forwarded-Prefix", "/a/../b");
        var invalid = JsonNode.Parse(await (await f.Client.SendAsync(invalidRequest)).Content.ReadAsStringAsync())!.AsObject();
        Assert.Equal("", invalid["revProxyPath"]!.GetValue<string>());
    }

    [Fact]
    public async Task Forwarded_Headers_Are_Ignored_Without_Proxies()
    {
        await using var f = await PipelineFixture.CreateAsync(configureApi: api =>
        {
            api.Register("get_info", async (ctx, state, _) =>
            {
                var payload = new JsonObject
                {
                    ["clientIp"] = state.ClientIp,
                    ["revProxyPath"] = state.RevProxyPath,
                };
                ctx.Response.ContentType = "application/json";
                await ctx.Response.WriteAsync(payload.ToJsonString());
            });
        });

        var request = new HttpRequestMessage(HttpMethod.Get, "/~/api/get_info");
        request.Headers.TryAddWithoutValidation("X-Forwarded-For", "203.0.113.7");
        request.Headers.TryAddWithoutValidation("X-Forwarded-Prefix", "/sub");
        var json = JsonNode.Parse(await (await f.Client.SendAsync(request)).Content.ReadAsStringAsync())!.AsObject();
        Assert.Equal("127.0.0.1", json["clientIp"]!.GetValue<string>());
        Assert.Equal("", json["revProxyPath"]!.GetValue<string>());
    }

    [Fact]
    public async Task Head_Request_Has_No_Body_And_Handler_Exception_Returns_500()
    {
        await using var f = await PipelineFixture.CreateAsync(configureApi: api =>
        {
            api.Register("get_head", async (ctx, state, _) =>
            {
                ctx.Response.Headers["x-get-or-head"] = state.GetOrHead ? "1" : "0";
                ctx.Response.ContentType = "text/plain";
                await ctx.Response.WriteAsync("body");
            });
            api.Register("get_boom", (_, _, _) => throw new InvalidOperationException("boom"));
        });

        var head = await f.Client.SendAsync(new HttpRequestMessage(HttpMethod.Head, "/~/api/get_head"));
        Assert.Equal(HttpStatusCode.OK, head.StatusCode);
        Assert.Equal("1", head.Headers.GetValues("x-get-or-head").Single());
        Assert.Equal("", await head.Content.ReadAsStringAsync());

        // getOrHead is true for both GET and HEAD (ctx.state.getOrHead in HFS)
        var get = await f.Client.SendAsync(new HttpRequestMessage(HttpMethod.Get, "/~/api/get_head"));
        Assert.Equal("1", get.Headers.GetValues("x-get-or-head").Single());
        Assert.Equal("body", await get.Content.ReadAsStringAsync());

        var boom = await f.Client.GetAsync("/~/api/get_boom");
        Assert.Equal(HttpStatusCode.InternalServerError, boom.StatusCode);
        Assert.Equal("Server error", await boom.Content.ReadAsStringAsync());

        // pipeline still serves requests after an exception
        var after = await f.Client.GetAsync("/~/api/get_head");
        Assert.Equal(HttpStatusCode.OK, after.StatusCode);
    }

    [Fact]
    public async Task Traversal_Path_Is_Rejected_Before_Routing()
    {
        await using var f = await PipelineFixture.CreateAsync();

        using var tcp = new TcpClient();
        await tcp.ConnectAsync("127.0.0.1", f.Port);
        var request = "GET /%2e%2e/secret.txt HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: close\r\n\r\n";
        await tcp.GetStream().WriteAsync(Encoding.ASCII.GetBytes(request));
        using var reader = new StreamReader(tcp.GetStream(), Encoding.ASCII);
        var response = await reader.ReadToEndAsync();
        Assert.StartsWith("HTTP/1.1 404", response);
        Assert.DoesNotContain(" 200 ", response);
    }

    [Fact]
    public void HasDirTraversal_Detects_DotDot_Segments()
    {
        Assert.True(HfsRequestState.HasDirTraversal("/../a"));
        Assert.True(HfsRequestState.HasDirTraversal("/a/.."));
        Assert.True(HfsRequestState.HasDirTraversal("/a\\../b"));
        Assert.False(HfsRequestState.HasDirTraversal("/a..b/c"));
        Assert.False(HfsRequestState.HasDirTraversal("/..hidden"));
        Assert.False(HfsRequestState.HasDirTraversal(""));
    }

    [Fact]
    public async Task Access_Log_Uses_Resolved_Client_Ip_And_Safe_Url()
    {
        await using var f = await PipelineFixture.CreateAsync(
            config => config.SetValue("proxies", Json("1")),
            configureApi: api =>
            {
                api.Register("get_logcheck", async (ctx, _, _) =>
                {
                    await ctx.Response.WriteAsync("ok");
                });
            });

        var request = new HttpRequestMessage(HttpMethod.Get, "/~/api/get_logcheck?login=user:secret");
        request.Headers.TryAddWithoutValidation("X-Forwarded-For", "203.0.113.7");
        var response = await f.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var lines = await f.ReadAccessLogAsync();
        var line = Assert.Single(lines);
        Assert.StartsWith("203.0.113.7 - - [", line);
        Assert.Contains("\"GET /~/api/get_logcheck?login=... HTTP/1.1\" 200", line);
        Assert.DoesNotContain("secret", line);
    }

    [Fact]
    public async Task Health_Endpoint_Reports_Status_And_Version()
    {
        await using var f = await PipelineFixture.CreateAsync();

        var response = await f.Client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        var json = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
        Assert.Equal("ok", json["status"]!.GetValue<string>());
        Assert.Equal("3.4.3", json["version"]!.GetValue<string>());
    }
}
