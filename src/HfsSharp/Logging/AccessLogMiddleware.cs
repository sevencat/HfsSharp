using HfsSharp.Foundation;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace HfsSharp.Logging;

/// <summary>
/// Kestrel middleware mirroring HFS's logMw: captures request start state, emits
/// console/access/error logs once the response completes, and filters spam and
/// excluded networks. Spam detection may consult <see cref="VfsNodeExists"/> when set.
/// </summary>
public sealed class AccessLogMiddleware
{
    private readonly RequestDelegate _next;
    private readonly LogManager _logs;

    public AccessLogMiddleware(RequestDelegate next, LogManager logs)
    {
        _next = next ?? throw new ArgumentNullException(nameof(next));
        _logs = logs ?? throw new ArgumentNullException(nameof(logs));
    }

    /// <summary>Optional resolver provided by the VFS layer for 307 spam checks.</summary>
    public Func<HttpContext, Task<bool>>? VfsNodeExists { get; set; }

    public async Task InvokeAsync(HttpContext context)
    {
        var state = new AccessLogState
        {
            StartTime = DateTimeOffset.Now,
            UserAtStart = context.Items.TryGetValue(AccessLogState.UserItemKey, out var user) ? user as string : null,
        };
        context.Items[AccessLogState.ItemKey] = state;

        // Also fire on completion, which is the accurate moment for status/length.
        context.Response.OnCompleted(async () =>
        {
            await _logs.CompleteRequestAsync(context, state, VfsNodeExists).ConfigureAwait(false);
        });

        try
        {
            await _next(context).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (!ErrorClassifier.IsIgnorable(ex))
                _logs.Debug?.Error("Unhandled exception: " + ex.Message);
            await _logs.CompleteRequestAsync(context, state, VfsNodeExists).ConfigureAwait(false);
            throw;
        }
    }
}
