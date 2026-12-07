// FoldInChannel.cs
//
// WHAT THE DEEP BRAIN HAS FINISHED, WAITING TO FOLD INTO THE CONVERSATION.
//
// ConcurrentMinds.MayFoldInNow decides WHEN the deep brain's words may surface - at a seam, never over the
// floor's own voice or the person's. This holds WHAT is waiting: a deep brain's finished deliverable - a
// document the person asked for - kept until the floor folds it into the live stream at that seam
// (WakeTurn / DeviceConversation). A deliverable is a deep (Background) ask meant to be spoken (Spoken) that
// Succeeded with words; the internal background work (the self-heal analyst's aside, Spoken=false) is NOT a
// deliverable and is never read out. Each deliverable folds in once.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using CircleAI.Assistant.Requests;

namespace CircleAI.Assistant;

/// <summary>The deep brain's finished deliverables, waiting to fold into the conversation at a seam.</summary>
public static class FoldInChannel
{
    private static readonly ConcurrentQueue<string> Pending = new();
    private static readonly ConcurrentDictionary<string, byte> Seen = new(StringComparer.Ordinal);

    /// <summary>
    /// Whether a finished ask is a deliverable to fold into the conversation: a deep
    /// (<see cref="AskLane.Background"/>) ask meant to be spoken that succeeded with words. The self-heal
    /// analyst's silent asides (Spoken=false) are not, and are never read out.
    /// </summary>
    public static bool IsDeliverable(AskRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        return record.Lane == AskLane.Background
            && record.Spoken
            && record.State == AskState.Succeeded
            && !string.IsNullOrWhiteSpace(record.Text);
    }

    /// <summary>
    /// Offer a finished ask. If it is a deliverable not offered before, its words are queued to fold in;
    /// returns whether they were. Safe to call on every status change - only the first final success queues.
    /// </summary>
    public static bool Offer(AskRecord record)
    {
        if (!IsDeliverable(record) || !Seen.TryAdd(record.Id, 0)) return false;
        Pending.Enqueue(record.Text);
        return true;
    }

    /// <summary>Whether a deliverable is waiting to fold in.</summary>
    public static bool HasPending => !Pending.IsEmpty;

    /// <summary>Take every waiting deliverable, in order; empties the channel.</summary>
    public static IReadOnlyList<string> Drain()
    {
        var taken = new List<string>();
        while (Pending.TryDequeue(out var text)) taken.Add(text);
        return taken;
    }

    /// <summary>Take the next waiting deliverable, in order; leaves the rest. For folding in one at a time at a seam.</summary>
    public static bool TryTake(out string? text) => Pending.TryDequeue(out text);

    /// <summary>Forget everything waiting and every id seen - for a fresh conversation, and for tests.</summary>
    public static void Reset()
    {
        while (Pending.TryDequeue(out _)) { }
        Seen.Clear();
    }
}
