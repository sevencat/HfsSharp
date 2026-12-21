using System.Text.Json.Nodes;
using HfsSharp.Foundation;

namespace HfsSharp.Http;

/// <summary>
/// Live notification channels used by the frontend and plugins. Mirrors HFS's
/// get_notifications SendList API: channel names are literal event names and
/// messages are delivered as custom list records.
/// </summary>
public static class NotificationApi
{
    public const string NotificationPrefix = "notificationChannel:";

    /// <summary>One notification delivered on a channel.</summary>
    public sealed record NotificationMessage(string Name, JsonNode? Data);

    public static string ChannelEventName(string channel) => NotificationPrefix + channel;

    /// <summary>Sends a notification to subscribers of <paramref name="channel"/>.</summary>
    public static void NotifyClient(EventBus events, string channel, string name, JsonNode? data = null)
    {
        ArgumentNullException.ThrowIfNull(events);
        events.Emit(ChannelEventName(channel), new NotificationMessage(name, data?.DeepClone()));
    }

    public static void Register(ApiDispatcher api, EventBus events)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(events);

        api.RegisterSse<JsonObject>("get_notifications", (context, state, parameters) =>
        {
            var channel = ApiParams.RequireString(parameters, "channel");
            Action? unsubscribe = null;
            var list = new SendList<JsonObject>(new SendListOptions<JsonObject>
            {
                BufferTime = TimeSpan.FromMilliseconds(10),
                OnEnd = _ => unsubscribe?.Invoke(),
            });
            unsubscribe = events.On<NotificationMessage>(
                ChannelEventName(channel),
                message => list.Custom(message.Name, message.Data),
                new OnOptions { WarnAfter = 10_000 });
            list.Ready();

            context.Response.OnCompleted(() =>
            {
                list.Close();
                return Task.CompletedTask;
            });
            return list;
        }, options: new SseOptions { HeartbeatInterval = TimeSpan.FromSeconds(15) });
    }
}
