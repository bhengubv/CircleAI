// FoldInChannelTests.cs
//
// What waits to fold into the conversation, and what never does. A deliverable is the deep brain's finished,
// spoken document; the self-heal analyst's silent background asides are not and are never read out.

using System;
using System.Linq;
using CircleAI.Assistant;
using CircleAI.Assistant.Requests;
using Xunit;

namespace CircleAI.Tests;

// FoldInChannel is a process-wide static (one channel per phone), so the tests that touch it must not run in
// parallel with each other - this one collection serialises FoldInChannelTests and FoldInSpeakerTests.
[CollectionDefinition("FoldIn", DisableParallelization = true)]
public sealed class FoldInCollection { }

[Collection("FoldIn")]
public sealed class FoldInChannelTests
{
    public FoldInChannelTests() => FoldInChannel.Reset();

    private static AskRecord Ask(bool spoken = true, AskLane lane = AskLane.Background,
                                 AskState state = AskState.Succeeded, string text = "the report", string id = "d1")
        => AskRecord.Accept(id, new AskSubmission("internal:deliver", null, "", lane, "draft a report", "draft a report", Spoken: spoken),
                            DateTimeOffset.UtcNow) with { State = state, Text = text };

    [Fact]
    public void A_deep_spoken_succeeded_ask_with_words_is_a_deliverable()
    {
        Assert.True(FoldInChannel.IsDeliverable(Ask()));
        Assert.True(FoldInChannel.Offer(Ask()));
        Assert.True(FoldInChannel.HasPending);
        Assert.Equal(new[] { "the report" }, FoldInChannel.Drain().ToArray());
        Assert.False(FoldInChannel.HasPending);
    }

    [Fact]
    public void The_analysts_silent_aside_is_not_folded_in()
    {
        // A Background ask that is NOT spoken is the self-heal analyst's internal work - never read out.
        Assert.False(FoldInChannel.IsDeliverable(Ask(spoken: false)));
        Assert.False(FoldInChannel.Offer(Ask(spoken: false)));
        Assert.False(FoldInChannel.HasPending);
    }

    [Fact]
    public void A_live_turn_is_not_a_deliverable()
    {
        Assert.False(FoldInChannel.IsDeliverable(Ask(lane: AskLane.Assistant)));
        Assert.False(FoldInChannel.IsDeliverable(Ask(lane: AskLane.Foreground)));
    }

    [Fact]
    public void An_unfinished_or_empty_draft_does_not_fold_in()
    {
        Assert.False(FoldInChannel.IsDeliverable(Ask(state: AskState.Running)));
        Assert.False(FoldInChannel.IsDeliverable(Ask(state: AskState.Failed)));
        Assert.False(FoldInChannel.IsDeliverable(Ask(text: "   ")));
    }

    [Fact]
    public void A_deliverable_folds_in_only_once()
    {
        Assert.True(FoldInChannel.Offer(Ask(id: "same")));
        Assert.False(FoldInChannel.Offer(Ask(id: "same")));   // the same ask again - already queued
        Assert.Single(FoldInChannel.Drain());
    }
}
