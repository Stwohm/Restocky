using System.Collections.Generic;
using System.Linq;

namespace Restocker.Market;

internal sealed class PriceMatchOverrides
{
    // Click identity matters if the user queues the same price during a running cycle.
    internal sealed record Review(long Price, bool Floor)
    {
        public bool NeedsCycle { get; set; }
    }
    private readonly Dictionary<(uint Item, bool Hq, int Q), Review> queued = new();
    private Dictionary<(uint Item, bool Hq, int Q), Review> cycle = new();

    public bool Queue(uint itemId, bool isHq, long proposed, bool floor = false, int q = 1)
    {
        var replaced = queued.ContainsKey((itemId, isHq, q));
        queued[(itemId, isHq, q)] = new(proposed, floor);
        return replaced;
    }

    internal ((uint Item, bool Hq, int Q) Key, Review Value)? Next()
    {
        foreach (var pair in queued)
            if (!pair.Value.NeedsCycle) return (pair.Key, pair.Value);
        return null;
    }

    internal Review? Waiting(uint item, bool hq, int q = 1) => queued.GetValueOrDefault((item, hq, q));
    internal void Drop(uint item, bool hq, int q = 1) => queued.Remove((item, hq, q));

    public bool IsPending(uint item, bool hq, long price, bool floor, bool running, int q = 1)
    {
        var review = Waiting(item, hq, q) ?? (running ? cycle.GetValueOrDefault((item, hq, q)) : null);
        return review?.Price == price && review.Floor == floor;
    }

    public void BeginApply() => cycle.Clear();

    public void Started(uint item, bool hq, long price, bool floor, int q = 1)
    {
        queued.Remove((item, hq, q));
        cycle[(item, hq, q)] = new(price, floor);
    }

    private (uint Item, bool Hq, int Q) ReviewKey(uint item, bool hq, int quantity) => cycle.Keys
        .Where(k => k.Item == item && k.Hq == hq && RepriceRules.SameLot(k.Q, quantity))
        .OrderBy(k => System.Math.Abs(k.Q - quantity)).FirstOrDefault();

    public bool ReviewedFloor(uint itemId, bool isHq, int q = 1) =>
        cycle.GetValueOrDefault(ReviewKey(itemId, isHq, q))?.Floor == true;

    public void BeginCycle() => cycle = new(queued);

    public long? ForPlan(uint itemId, bool isHq, int q = 1)
        => cycle.GetValueOrDefault(ReviewKey(itemId, isHq, q))?.Price;

    public void Consume(uint itemId, bool isHq, int q = 1)
    {
        var key = ReviewKey(itemId, isHq, q);
        if (cycle.TryGetValue(key, out var review) && ReferenceEquals(queued.GetValueOrDefault(key), review))
            queued.Remove(key);
    }
}
