using System.Collections.Generic;

namespace Restocker.Market;

internal sealed class PriceMatchOverrides
{
    // Click identity matters if the user queues the same price during a running cycle.
    internal sealed record Review(long Price, bool Floor)
    {
        public bool NeedsCycle { get; set; }
    }
    private readonly Dictionary<(uint, bool), Review> queued = new();
    private Dictionary<(uint, bool), Review> cycle = new();

    public bool Queue(uint itemId, bool isHq, long proposed, bool floor = false)
    {
        var replaced = queued.ContainsKey((itemId, isHq));
        queued[(itemId, isHq)] = new(proposed, floor);
        return replaced;
    }

    internal ((uint Item, bool Hq) Key, Review Value)? Next()
    {
        foreach (var pair in queued)
            if (!pair.Value.NeedsCycle) return (pair.Key, pair.Value);
        return null;
    }

    internal Review? Waiting(uint item, bool hq) => queued.GetValueOrDefault((item, hq));
    internal void Drop(uint item, bool hq) => queued.Remove((item, hq));

    public bool IsPending(uint item, bool hq, long price, bool floor, bool running)
    {
        var review = Waiting(item, hq) ?? (running ? cycle.GetValueOrDefault((item, hq)) : null);
        return review?.Price == price && review.Floor == floor;
    }

    public void BeginApply() => cycle.Clear();

    public void Started(uint item, bool hq, long price, bool floor)
    {
        queued.Remove((item, hq));
        cycle[(item, hq)] = new(price, floor);
    }

    public bool ReviewedFloor(uint itemId, bool isHq) => cycle.GetValueOrDefault((itemId, isHq))?.Floor == true;

    public void BeginCycle() => cycle = new(queued);

    public long? ForPlan(uint itemId, bool isHq)
        => cycle.GetValueOrDefault((itemId, isHq))?.Price;

    public void Consume(uint itemId, bool isHq)
    {
        var key = (itemId, isHq);
        if (cycle.TryGetValue(key, out var review) && ReferenceEquals(queued.GetValueOrDefault(key), review))
            queued.Remove(key);
    }
}
