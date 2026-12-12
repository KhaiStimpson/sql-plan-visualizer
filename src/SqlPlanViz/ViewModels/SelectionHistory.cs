namespace SqlPlanViz.ViewModels;

/// <summary>
/// Back and forward through the inspector's selections (Sagaro app standard §10, Alt+← / Alt+→).
/// Selecting something new after going back drops the forward history, like a browser. Capped,
/// oldest first out.
/// </summary>
public sealed class SelectionHistory<T>
    where T : class
{
    public const int Capacity = 100;

    private readonly List<T> _items = [];
    private int _index = -1;

    public T? Current => _index >= 0 ? _items[_index] : null;

    public bool CanGoBack => _index > 0;

    public bool CanGoForward => _index < _items.Count - 1;

    /// <summary>A user selection. Re-selecting the current item changes nothing.</summary>
    public void Push(T item)
    {
        if (ReferenceEquals(Current, item))
        {
            return;
        }

        if (_index < _items.Count - 1)
        {
            _items.RemoveRange(_index + 1, _items.Count - _index - 1);
        }

        _items.Add(item);
        if (_items.Count > Capacity)
        {
            _items.RemoveAt(0);
        }

        _index = _items.Count - 1;
    }

    public T? Back()
    {
        if (!CanGoBack)
        {
            return null;
        }

        _index--;
        return Current;
    }

    public T? Forward()
    {
        if (!CanGoForward)
        {
            return null;
        }

        _index++;
        return Current;
    }

    public void Clear()
    {
        _items.Clear();
        _index = -1;
    }
}
