using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HfsSharp.Foundation;
using HfsSharp.Http;
using Xunit;

namespace HfsSharp.Tests;

public class ApiLayerTests
{
    private static JsonElement Json(string raw) => JsonDocument.Parse(raw).RootElement.Clone();

    private static HttpRequestMessage Post(string path, string body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        request.Headers.TryAddWithoutValidation("x-hfs-anti-csrf", "1");
        return request;
    }

    private static HttpRequestMessage Get(string path, string? accept = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.TryAddWithoutValidation("x-hfs-anti-csrf", "1");
        if (accept is not null)
            request.Headers.TryAddWithoutValidation("Accept", accept);
        return request;
    }

    [Fact]
    public async Task Api_Params_Method_And_Error_Mapping()
    {
        await using var f = await PipelineFixture.CreateAsync(configureApi: api =>
        {
            api.RegisterJson("echo_typed", async (_, _, parameters) =>
            {
                ApiParams.AssertTypes(parameters, "string", "name");
                ApiParams.AssertTypes(parameters, "number_undefined", "age");
                await Task.CompletedTask;
                return new JsonObject
                {
                    ["name"] = ApiParams.String(parameters, "name"),
                    ["age"] = ApiParams.OptionalInt(parameters, "age"),
                };
            }, methods: "POST");
            api.RegisterJson("conflict", (_, _, _) => throw new ApiException(
                HfsUris.HttpConflict,
                "conflict",
                new JsonObject { ["reason"] = "duplicate" }));
        });

        var ok = await f.Client.SendAsync(Post("/~/api/echo_typed", "{\"name\":\"alice\",\"age\":7}"));
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var payload = JsonNode.Parse(await ok.Content.ReadAsStringAsync())!.AsObject();
        Assert.Equal("alice", payload["name"]!.GetValue<string>());
        Assert.Equal(7, payload["age"]!.GetValue<int>());

        var badType = await f.Client.SendAsync(Post("/~/api/echo_typed", "{\"name\":123}"));
        Assert.Equal(HttpStatusCode.BadRequest, badType.StatusCode);
        Assert.Equal("bad name", await badType.Content.ReadAsStringAsync());

        var wrongMethod = await f.Client.SendAsync(Get("/~/api/echo_typed"));
        Assert.Equal(HttpStatusCode.MethodNotAllowed, wrongMethod.StatusCode);
        Assert.True(wrongMethod.Content.Headers.TryGetValues("Allow", out var allow));
        Assert.Contains("POST", allow);

        var conflict = await f.Client.SendAsync(Post("/~/api/conflict", "{}"));
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        var conflictJson = JsonNode.Parse(await conflict.Content.ReadAsStringAsync())!.AsObject();
        Assert.Equal("duplicate", conflictJson["reason"]!.GetValue<string>());
    }

    [Fact]
    public async Task Admin_Api_Returns_Unauthorized_With_Possible_Payload()
    {
        await using var f = await PipelineFixture.CreateAsync(configureApi: api =>
        {
            api.AdminAccess = (_, _) => false;
            api.AdminPossible = () => true;
            api.RegisterAdminJson("secret", (_, _, _) =>
                Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true }));
        });

        var response = await f.Client.SendAsync(Get("/~/api/secret"));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var json = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
        Assert.True(json["possible"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Sse_Api_Streams_Events_And_Serves_Initial_Snapshot()
    {
        await using var f = await PipelineFixture.CreateAsync(configureApi: api =>
        {
            api.RegisterSse<JsonObject>("get_notifications_test", (_, _, _) =>
            {
                var list = new SendList<JsonObject>(new SendListOptions<JsonObject>
                {
                    BufferTime = TimeSpan.Zero,
                });
                list.Props(new JsonObject { ["you"] = "me" });
                list.Add(new JsonObject { ["n"] = 1 });
                list.Ready();
                list.Close();
                return list;
            });
        });

        var streamResponse = await f.Client.SendAsync(Get("/~/api/get_notifications_test", "text/event-stream"));
        Assert.Equal(HttpStatusCode.OK, streamResponse.StatusCode);
        Assert.Equal("text/event-stream", streamResponse.Content.Headers.ContentType?.MediaType);
        var stream = await streamResponse.Content.ReadAsStringAsync();
        Assert.Contains("[\"props\",{\"you\":\"me\"}]", stream);
        Assert.Contains("[\"+\",{\"n\":1}]", stream);
        Assert.Contains("[\"ready\"]", stream);
        Assert.EndsWith("data:\n\n", stream);

        var snapshotResponse = await f.Client.SendAsync(Get("/~/api/get_notifications_test"));
        Assert.Equal(HttpStatusCode.OK, snapshotResponse.StatusCode);
        var snapshot = JsonNode.Parse(await snapshotResponse.Content.ReadAsStringAsync())!.AsObject();
        Assert.Equal("me", snapshot["you"]!.GetValue<string>());
        Assert.Equal(1, snapshot["list"]!.AsArray()[0]!["n"]!.GetValue<int>());
    }

    [Fact]
    public async Task Notification_Api_Requires_Channel_And_Serves_Snapshot()
    {
        var events = new EventBus();
        await using var f = await PipelineFixture.CreateAsync(
            configureApi: api => NotificationApi.Register(api, events));

        var missing = await f.Client.SendAsync(Get("/~/api/get_notifications"));
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);

        var response = await f.Client.SendAsync(Get("/~/api/get_notifications?channel=room"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
        Assert.Empty(json["list"]!.AsArray());
    }

    [Fact]
    public async Task Notification_Channel_Receives_Custom_Messages_Only()
    {
        var events = new EventBus();
        await using var f = await PipelineFixture.CreateAsync(
            configureApi: api => NotificationApi.Register(api, events));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var response = await f.Client.SendAsync(
            Get("/~/api/get_notifications?channel=room%201", "text/event-stream"),
            HttpCompletionOption.ResponseHeadersRead, cts.Token);

        NotificationApi.NotifyClient(events, "other", "message", JsonValue.Create("wrong"));
        NotificationApi.NotifyClient(events, "room 1", "message", JsonValue.Create("hello"));

        await using var stream = await response.Content.ReadAsStreamAsync(cts.Token);
        using var reader = new StreamReader(stream);
        var received = new StringBuilder();
        while (!cts.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(cts.Token);
            if (line is null)
                break;
            received.AppendLine(line);
            if (received.ToString().Contains("[\"message\",\"hello\"]", StringComparison.Ordinal))
                break;
        }

        Assert.Contains("[\"message\",\"hello\"]", received.ToString());
        Assert.DoesNotContain("[\"message\",\"wrong\"]", received.ToString());
    }

    [Fact]
    public async Task Binary_Body_Is_Not_Consumed_By_Params_Decoder()
    {
        await using var f = await PipelineFixture.CreateAsync(configureApi: api =>
        {
            api.RegisterJson("echo_body", async (context, state, parameters) =>
            {
                using var reader = new StreamReader(context.Request.Body, Encoding.UTF8, leaveOpen: true);
                var body = await reader.ReadToEndAsync();
                return new JsonObject
                {
                    ["body"] = body,
                    ["uri"] = ApiParams.String(parameters, "uri"),
                };
            }, methods: "POST");
        });

        const string body = "--boundary\r\nContent-Disposition: form-data; name=\"file\"\r\n\r\npayload\r\n--boundary--\r\n";
        var request = new HttpRequestMessage(HttpMethod.Post, "/~/api/echo_body?uri=/a")
        {
            Content = new StringContent(body, Encoding.UTF8),
        };
        request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("multipart/form-data")
        {
            Parameters = { new System.Net.Http.Headers.NameValueHeaderValue("boundary", "boundary") },
        };
        request.Headers.TryAddWithoutValidation("x-hfs-anti-csrf", "1");

        var response = await f.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
        Assert.Equal(body, json["body"]!.GetValue<string>());
        Assert.Equal("/a", json["uri"]!.GetValue<string>());
    }

    [Fact]
    public async Task Log_Api_Disabled_Marks_Request_DontLog()
    {
        await using var f = await PipelineFixture.CreateAsync(
            config => config.SetValue("log_api", Json("false")),
            configureApi: api =>
            {
                api.RegisterJson("get_logflag", (_, state, _) =>
                    Task.FromResult<JsonNode?>(new JsonObject { ["dontLog"] = state.DontLog }));
            });

        var response = await f.Client.SendAsync(Get("/~/api/get_logflag"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
        Assert.True(json["dontLog"]!.GetValue<bool>());
    }
}
