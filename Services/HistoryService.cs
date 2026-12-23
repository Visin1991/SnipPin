using System;
using System.Collections.Generic;
using SnipPin.Models;

namespace SnipPin.Services;

public sealed class HistoryService
{
    private readonly List<SnipHistoryItem> _items = new();
    private readonly Func<int> _maxCountProvider;

    public IReadOnlyList<SnipHistoryItem> Items => _items;
    public event Action? HistoryChanged;

    public HistoryService(Func<int> maxCountProvider)
    {
        _maxCountProvider = maxCountProvider;
    }

    public void Push(SnipHistoryItem item)
    {
        _items.Insert(0, item);
        Trim();
        HistoryChanged?.Invoke();
    }

    public void Trim()
    {
        int max = Math.Max(1, _maxCountProvider());
        while (_items.Count > max)
            _items.RemoveAt(_items.Count - 1);
    }

    public void Clear()
    {
        _items.Clear();
        HistoryChanged?.Invoke();
    }
}
