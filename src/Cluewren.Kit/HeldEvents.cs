using System.Text.Json;

namespace Cluewren.Kit;

public sealed class HeldEvents : IDisposable
{
    readonly IGameLink _link;
    readonly int _most;
    readonly List<JsonElement> _held = [];
    Action<JsonElement>? _listener;

    public HeldEvents(IGameLink link, IEnumerable<JsonElement>? earlier = null, int most = int.MaxValue)
    {
        (_link, _most) = (link, most);
        _held.AddRange((earlier ?? []).Select(e => e.Clone()));
        _link.Event += Take;
    }

    public List<JsonElement> SoFar()
    {
        lock (_held)
            return [.. _held];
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
            if (_listener is not null)
                _listener(e);
            else if (_held.Count < _most && GameValue.Of(e)["kind"].Text is "log" or "finding")
                _held.Add(e.Clone());
        }
    }
}
