// FoldInSpeakerTests.cs
//
// The ordering of folding a deep brain's finished work into an idle gap: only at a seam, one at a time, and
// stopping the instant the person starts talking - the rest waits for the next gap. The seam and the voice are
// the device's; this is the logic, on any machine.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CircleAI.Assistant;
using CircleAI.Assistant.Requests;
using Xunit;

namespace CircleAI.Tests;

[Collection("FoldIn")]   // shares FoldInChannel's static state with FoldInChannelTests - run serially, never in parallel
public sealed class FoldInSpeakerTests
{
    public FoldInSpeakerTests() => FoldInChannel.Reset();

    private static void Queue(string text, string id) =>
        FoldInChannel.Offer(AskRecord.Accept(id, new AskSubmission("internal:deliver", null, "", AskLane.Background, "draft", "draft", Spoken: true),
                                              DateTimeOffset.UtcNow) with { State = AskState.Succeeded, Text = text });

    [Fact]
    public async Task It_speaks_the_waiting_deliverables_in_order_at_a_seam()
    {
        Queue("the first report", "a");
        Queue("the second report", "b");
        var said = new List<string>();
        var spoken = await FoldInSpeaker.TryFoldInAsync(() => true, (t, _) => { said.Add(t); return Task.CompletedTask; });
        Assert.Equal(2, spoken);
        Assert.Equal(new[] { "the first report", "the second report" }, said.ToArray());
        Assert.False(FoldInChannel.HasPending);
    }

    [Fact]
    public async Task It_says_nothing_when_it_is_not_a_seam()
    {
        Queue("the report", "a");
        var spoken = await FoldInSpeaker.TryFoldInAsync(() => false, (_, _) => Task.CompletedTask);
        Assert.Equal(0, spoken);
        Assert.True(FoldInChannel.HasPending);   // still waiting for a gap
    }

    [Fact]
    public async Task It_stops_the_moment_the_person_starts_talking_and_the_rest_waits()
    {
        Queue("the first report", "a");
        Queue("the second report", "b");
        var said = new List<string>();
        var seam = true;
        // The person starts talking while the first deliverable is read: the seam closes, the second is held.
        var spoken = await FoldInSpeaker.TryFoldInAsync(() => seam, (t, _) => { said.Add(t); seam = false; return Task.CompletedTask; });
        Assert.Equal(1, spoken);
        Assert.Equal(new[] { "the first report" }, said.ToArray());
        Assert.True(FoldInChannel.HasPending);   // the second report waits for the next gap
    }

    [Fact]
    public async Task Nothing_waiting_folds_in_nothing()
    {
        var spoken = await FoldInSpeaker.TryFoldInAsync(() => true, (_, _) => Task.CompletedTask);
        Assert.Equal(0, spoken);
    }
}
