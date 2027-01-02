using System.Text.Json;

namespace Cluewren.Kit;

public sealed class HeldEvents : IDisposable
{
    readonly IGameLink _link;
    readonly List<JsonElement> _held = [];
    Action<JsonElement>? _listener;

    public HeldEvents(IGameLink link)
    {
        _link = link;
        _link.Event += Take;
    }

    public void HandTo(Action<JsonElement> held, Action<JsonElement> later)
    {
        lock (_held)
        {
            _held.ForEach(held);
            _held.Clear();
            _listener = later;
        }
    }

    public void Dispose() => _link.Event -= Take;

    void Take(JsonElement e)
    {
        lock (_held)
        {
            if (_listener is null)
                _held.Add(e.Clone());
            else
                _listener(e);
        }
    }
}
