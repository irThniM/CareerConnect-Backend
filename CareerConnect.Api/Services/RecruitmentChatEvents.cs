using System.Threading.Channels;

namespace CareerConnect.Api.Services;

public sealed class RecruitmentChatEvents
{
    private readonly object _gate = new();
    private readonly Dictionary<string, HashSet<Channel<bool>>> _listeners = new();

    public static string Candidate(Guid id) => $"candidate:{id}";
    public static string Company(long id) => $"company:{id}";

    public Channel<bool> Subscribe(string audience)
    {
        var channel = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.DropWrite
        });
        lock (_gate)
        {
            if (!_listeners.TryGetValue(audience, out var listeners))
                _listeners.Add(audience, listeners = new());
            listeners.Add(channel);
        }
        return channel;
    }

    public void Unsubscribe(string audience, Channel<bool> channel)
    {
        lock (_gate)
        {
            var listeners = _listeners[audience];
            listeners.Remove(channel);
            if (listeners.Count == 0) _listeners.Remove(audience);
        }
    }

    public void Publish(string audience)
    {
        lock (_gate)
        {
            if (!_listeners.TryGetValue(audience, out var listeners)) return;
            foreach (var listener in listeners) listener.Writer.TryWrite(true);
        }
    }
}
