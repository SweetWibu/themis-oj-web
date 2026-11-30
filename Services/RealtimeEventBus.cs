using System.Collections.Concurrent;
using System.Threading.Channels;

namespace ThemisOJ.Services;

public sealed record SseEvent(string Type, string Data);

public sealed class RealtimeEventBus
{
    private readonly ConcurrentDictionary<Guid, Channel<SseEvent>> _clients = new();

    public (Guid ClientId, ChannelReader<SseEvent> Reader) Subscribe()
    {
        var id = Guid.NewGuid();
        var channel = Channel.CreateBounded<SseEvent>(new BoundedChannelOptions(32)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });
        _clients[id] = channel;
        return (id, channel.Reader);
    }

    public void Unsubscribe(Guid clientId)
    {
        if (_clients.TryRemove(clientId, out var channel))
        {
            channel.Writer.TryComplete();
        }
    }

    public void Publish(string type, string data = "{}")
    {
        var evt = new SseEvent(type, data);
        foreach (var kv in _clients)
        {
            kv.Value.Writer.TryWrite(evt);
        }
    }
}
