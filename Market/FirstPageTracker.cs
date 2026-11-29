using System.Collections.Generic;

namespace Restocker.Market;

internal sealed class FirstPageTracker
{
    private readonly HashSet<(uint, int)> seen = new();
    private bool awaitingItem;
    internal void Expect(uint item)
    {
        // Zero arms the watcher before the dialog reveals its item. Identifying
        // that item must preserve any pages that arrived in the meantime.
        if (!awaitingItem) seen.Clear();
        awaitingItem = item == 0;
    }

    internal void EndSearch() => awaitingItem = false;
    internal void EndVisit()
    {
        EndSearch();
        seen.Clear();
    }

    internal bool Observe(uint item, int request) => seen.Add((item, request));
}
