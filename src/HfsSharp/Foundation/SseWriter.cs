using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace HfsSharp.Foundation;

public sealed class SseOptions
{
    /// <summary>When positive, a `: heartbeat` comment is emitted while no data arrives.</summary>
    public TimeSpan HeartbeatInterval { get; init; } = TimeSpan.Zero;
}

/// <summary>Server-Sent Events over the HFS list protocol (mirrors sse.ts + SendListReadable).</summary>
public static class SseWriter
{
    public static readonly byte[] EndMarker = Encoding.UTF8.GetBytes("data:\n\n");
    private static readonly byte[] HeartbeatMarker = Encoding.UTF8.GetBytes(": heartbeat\n\n");

    public static void PrepareResponse(HttpResponse response)
    {
        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = "text/event-stream";
        response.Headers.CacheControl = "no-cache";
        response.Headers.Connection = "keep-alive";
        response.Headers["X-Accel-Buffering"] = "no";
        try
        {
            response.HttpContext.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
        }
        catch
        {
            // not fatal for proxies/tests
        }
    }

    /// <summary>Formats one protocol value as an SSE data line.</summary>
    public static string FormatData(JsonNode? value) => "data: " + JsonUtil.ToJson(value) + "\n\n";

    public static async Task WriteSseAsync<T>(HttpResponse response, SendList<T> list, SseOptions? options = null, CancellationToken cancellationToken = default)
    {
        PrepareResponse(response);
        cancellationToken = cancellationToken.CanBeCanceled ? cancellationToken : response.HttpContext.RequestAborted;
        await WriteSseAsync(
            response.Body,
            ct => response.Body.FlushAsync(ct),
            list,
            options,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Streams list batches as SSE and cleans up the list when the client disconnects.</summary>
    public static async Task WriteSseAsync<T>(
        Stream body,
        Func<CancellationToken, Task> flush,
        SendList<T> list,
        SseOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new SseOptions();
        var heartbeat = options.HeartbeatInterval;
        var enumerator = list.ReadBatchesAsync(cancellationToken).GetAsyncEnumerator(cancellationToken);
        Task<bool>? pendingNext = null;

        try
        {
            while (true)
            {
                pendingNext ??= enumerator.MoveNextAsync().AsTask();

                if (heartbeat > TimeSpan.Zero)
                {
                    using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    var delayTask = Task.Delay(heartbeat, delayCts.Token);
                    var completed = await Task.WhenAny(pendingNext, delayTask).ConfigureAwait(false);
                    delayCts.Cancel();
                    if (completed != pendingNext)
                    {
                        await body.WriteAsync(HeartbeatMarker, cancellationToken).ConfigureAwait(false);
                        await flush(cancellationToken).ConfigureAwait(false);
                        continue;
                    }
                }

                var hasValue = await pendingNext.ConfigureAwait(false);
                pendingNext = null;
                if (!hasValue)
                    break;

                var payload = Encoding.UTF8.GetBytes(FormatData(enumerator.Current));
                await body.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
                await flush(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // client disconnected: still try to emit the closing marker below
        }
        finally
        {
            await enumerator.DisposeAsync().ConfigureAwait(false);
            list.Close();
            try
            {
                await body.WriteAsync(EndMarker, CancellationToken.None).ConfigureAwait(false);
                await flush(CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // the client is gone
            }
        }
    }
}
