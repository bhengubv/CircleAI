// FoldInSpeaker.cs
//
// FOLDING THE DEEP BRAIN'S FINISHED WORK INTO AN IDLE GAP - NO NEW TURN NEEDED.
//
// The owner's scenario: a document the deep brain drafted while you talked "folds into the conversation"
// in a quiet gap, not as a turn of its own. The turn-seam fold-in (WakeTurn / DeviceConversation) catches
// the next spoken turn; this catches the PURE gap, where nobody says anything more. On a phone the voice is
// built per turn (WakeTurn.RunAsync), so WHETHER it is a seam and HOW to speak are the device's to supply;
// this owns the ordering, which is the same on any machine and is tested there: speak only at a seam, one
// deliverable after another, and STOP the instant the seam closes - the person started talking - leaving
// the rest to fold in at the next gap, never over a voice (ConcurrentMinds.MayFoldInNow).

using System;
using System.Threading;
using System.Threading.Tasks;

namespace CircleAI.Assistant;

/// <summary>Folds waiting deliverables (<see cref="FoldInChannel"/>) into an idle gap, one at a time, stopping on a barge-in.</summary>
public static class FoldInSpeaker
{
    /// <summary>
    /// If a deliverable is waiting and it is a seam now (<paramref name="mayFoldInNow"/>), speak the waiting
    /// deliverables in order through <paramref name="speak"/>, re-checking the seam before each one and stopping
    /// the moment it closes - so a deliverable is never read over the floor's voice or the person's. Returns how
    /// many were spoken; any not spoken stay waiting for the next gap.
    /// </summary>
    public static async Task<int> TryFoldInAsync(Func<bool> mayFoldInNow, Func<string, CancellationToken, Task> speak, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(mayFoldInNow);
        ArgumentNullException.ThrowIfNull(speak);

        var spoken = 0;
        while (!ct.IsCancellationRequested && mayFoldInNow() && FoldInChannel.TryTake(out var text) && text is not null)
        {
            await speak(text, ct).ConfigureAwait(false);
            spoken++;
        }
        return spoken;
    }
}
