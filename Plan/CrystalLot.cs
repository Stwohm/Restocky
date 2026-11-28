using System;
using System.Collections.Generic;
using System.Linq;

namespace Restocker.Plan;

internal sealed record CrystalLot(int Quantity, int Source, int BagUnits, bool DirectRetainer,
    List<(int Index, int Quantity)> Transfers, bool CapacityLimited)
{
    internal static (int Quantity, bool OnRetainer) DirectFallback(int planned, int bag, int retainer, int required)
    {
        if (bag >= planned) return (planned, false);
        if (retainer >= planned) return (planned, true);
        if (bag >= required) return (bag, false);
        if (retainer >= required) return (retainer, true);
        return (0, false);
    }

    // Sources and balances are parallel arrays. Allocate without consuming either so
    // the caller can try full lots on other sellers before accepting a partial lot.
    internal static CrystalLot Allocate(string seller, int wanted, int bag, int availableBag,
        int[] donors, IReadOnlyList<RestockSource> sources, int[] remaining)
    {
        var bagUnits = Math.Min(wanted, availableBag);
        var quantity = bagUnits;
        var transfers = new List<(int Index, int Quantity)>();
        var limited = false;
        foreach (var index in donors)
        {
            var missing = wanted - quantity;
            if (missing == 0) break;
            var room = Math.Max(0, sources[index].CrystalWithdrawalRoom - availableBag - (quantity - bagUnits));
            var requested = Math.Min(remaining[index], missing);
            var take = Math.Min(requested, room);
            limited |= take < requested;
            if (take == 0) continue;
            transfers.Add((index, take));
            quantity += take;
        }
        var own = donors.FirstOrDefault(i => sources[i].FixedTargetKey == seller, -1);
        if (own >= 0)
        {
            var direct = Math.Min(wanted, remaining[own]);
            if (direct > quantity || direct == quantity && transfers.Count > 0)
                return new(direct, own, 0, true, [], limited && direct < wanted);
        }
        var source = transfers.Count > 0 ? transfers[0].Index : bag;
        return new(quantity, source, bagUnits, false, transfers, limited && quantity < wanted);
    }
}
