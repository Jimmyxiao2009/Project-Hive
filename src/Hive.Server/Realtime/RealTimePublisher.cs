using Hive.Infrastructure;
using Microsoft.AspNetCore.SignalR;

namespace Hive.Server.Realtime;

public sealed class RealTimePublisher(IHubContext<ObserverHub> hub)
{
    public Task SendAsync(string method, object payload, CancellationToken ct = default) =>
        hub.Clients.All.SendAsync(method, payload, ct);
}

public sealed class ObserverHub : Hub
{
    public Task SubscribeRoom(string roomId) => Groups.AddToGroupAsync(Context.ConnectionId, "room:" + roomId);
    public Task UnsubscribeRoom(string roomId) => Groups.RemoveFromGroupAsync(Context.ConnectionId, "room:" + roomId);
}
