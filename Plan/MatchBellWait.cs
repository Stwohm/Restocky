using System;

namespace Restocker.Plan;

internal enum MatchBellStep { Wait, OpenBell, AwaitList, TimedOut, Start }

internal sealed class MatchBellWait
{
    private DateTime? deadline;
    internal bool Attempted { get; private set; }

    internal MatchBellStep Decide(DateTime now, bool busy, bool listVisible, bool listReady, bool canOpen)
    {
        if (busy) return MatchBellStep.Wait;
        if (listReady) return MatchBellStep.Start;
        if (deadline is { } until)
        {
            if (now < until) return MatchBellStep.AwaitList;
            deadline = null;
            return MatchBellStep.TimedOut;
        }
        if (listVisible || Attempted || !canOpen) return MatchBellStep.Wait;
        Attempted = true;
        return MatchBellStep.OpenBell;
    }

    internal void Opening(DateTime now) => deadline = now.AddSeconds(8);
    internal bool OpeningBell => deadline.HasValue;
    internal void Reset() { Attempted = false; deadline = null; }
}
