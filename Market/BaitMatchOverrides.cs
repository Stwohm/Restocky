using System.Collections.Generic;
using System.Linq;

namespace Restocker.Market;

internal sealed class BaitMatchOverrides
{
    // Freeze the clicked lot sizes for this item at its first plan in the cycle.
    private readonly Dictionary<(uint Item, bool Hq, int Q), object> queued = new();
    private readonly Dictionary<(uint Item, bool Hq), Dictionary<int, object>> cycle = new();

    // Chat scrollback survives plugin reloads. Keep the ID stable and distinct from old sequential IDs.
    internal static uint LinkId(uint itemId, bool isHq) => 0x80000000u | (itemId << 1) | (isHq ? 1u : 0u);

    public void Queue(uint itemId, bool isHq, int q = 1) => queued[(itemId, isHq, q)] = new object();

    public void BeginCycle() => cycle.Clear();

    // Freeze the choice at the first retainer plan so every copy uses it for this cycle.
    public bool IncludeBaitForPlan(uint itemId, bool isHq, int q = 1)
    {
        var key = (itemId, isHq);
        if (!cycle.TryGetValue(key, out var reviews))
        {
            reviews = queued.Where(p => p.Key.Item == itemId && p.Key.Hq == isHq)
                .ToDictionary(p => p.Key.Q, p => p.Value);
            cycle.Add(key, reviews);
        }
        return reviews.Keys.Any(source => RepriceRules.SameLot(source, q));
    }

    public void Consume(uint itemId, bool isHq, int q = 1)
    {
        if (!cycle.TryGetValue((itemId, isHq), out var reviews)) return;
        foreach (var (source, click) in reviews)
        {
            var key = (itemId, isHq, source);
            if (RepriceRules.SameLot(source, q) && ReferenceEquals(click, queued.GetValueOrDefault(key))) queued.Remove(key);
        }
    }
}
