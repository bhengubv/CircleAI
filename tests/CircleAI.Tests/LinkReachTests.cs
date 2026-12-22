// LinkReachTests.cs
//
// What an app could not reach, and now can (2026-12-12): freeing the service's scratch, listing
// and fetching its voices, and writing down a recording. Five verbs and one transaction, appended
// to a wire two separately-updated apps share.
//
// WHAT IS PINNED HERE IS THE TRUST AND THE SHAPE, not the behaviour behind them - that is the
// Android head's and is checked on a phone. A verb that fell through to the chat floor would hand
// any app that may ask a question the power to start downloads; a recording held behind the
// person-gate would refuse the person who picked the file in front of them; and a verb whose name
// did not travel would read on a phone as "update the app" when it was a missing line.

using System;
using System.Collections.Generic;
using System.Linq;
using CircleAI.Linking;
using Xunit;

namespace CircleAI.Tests;

public sealed class LinkReachTests
{
    private static readonly LinkVerb[] NewVerbs =
    [
        LinkVerb.Reclaim, LinkVerb.Voices, LinkVerb.VoiceFetch, LinkVerb.RecordingStatus, LinkVerb.RecordingCancel,
    ];

    [Theory]
    [InlineData(LinkVerb.Reclaim, LinkScope.Settings)]          // what the service holds, for every app
    [InlineData(LinkVerb.Voices, LinkScope.Chat)]               // reads nothing private, like Abilities
    [InlineData(LinkVerb.VoiceFetch, LinkScope.Setup)]          // spends data, like setup
    [InlineData(LinkVerb.RecordingStatus, LinkScope.Voice)]     // the caller's own audio
    [InlineData(LinkVerb.RecordingCancel, LinkScope.Voice)]
    public void Each_new_verb_costs_the_scope_it_declares(LinkVerb verb, LinkScope expected)
    {
        Assert.Equal(expected, LinkVerbs.DeclaredScope(verb));
        Assert.Equal(expected, LinkVerbs.RequiredScope(verb));
    }

    [Fact]
    public void Starting_a_download_never_rides_the_chat_floor()
    {
        // A Chat grant is "may ask the assistant"; it must not be enough to fetch a quarter of a
        // gigabyte onto somebody's phone, nor to empty what the service keeps for every app.
        Assert.NotEqual(LinkScope.Chat, LinkVerbs.RequiredScope(LinkVerb.VoiceFetch));
        Assert.NotEqual(LinkScope.Chat, LinkVerbs.RequiredScope(LinkVerb.Reclaim));
    }

    [Fact]
    public void None_of_them_is_held_behind_the_person_gate()
    {
        // THE CALLER'S OWN INPUT IS NOT THE PERSON'S DATA LEAVING, as with translating or embedding
        // the caller's own text: the recording is the one the person just picked on the screen in
        // front of them, and the voices and the scratch are the service's upkeep.
        foreach (var verb in NewVerbs)
            Assert.False(LinkVerbs.IsEgress(verb), $"{verb} must not wait for the device lock");
    }

    [Fact]
    public void None_of_them_is_kept_to_our_own_apps_alone()
    {
        // Scoped, so a third party with the grant may use them - which is what a grant is for.
        foreach (var verb in NewVerbs)
            Assert.False(LinkVerbs.FirstPartyOnly(verb), $"{verb} is scoped, not first-party-only");
    }

    [Fact]
    public void They_were_appended_not_inserted()
    {
        // A verb travels by name, but the enum's order is still what an older reader assumed;
        // appending keeps every verb it knows meaning what it meant.
        // Forget came after them (2026-12-16), so they end where it begins.
        var all = Enum.GetValues<LinkVerb>();
        LinkVerb[] since = [.. NewVerbs, LinkVerb.Forget];
        Assert.Equal(since, all.Skip(all.Length - since.Length).ToArray());
    }

    [Theory]
    [InlineData(LinkVerb.Reclaim, null)]
    [InlineData(LinkVerb.Voices, null)]
    [InlineData(LinkVerb.VoiceFetch, "zu")]
    [InlineData(LinkVerb.RecordingStatus, "0f3c2a")]
    [InlineData(LinkVerb.RecordingCancel, "0f3c2a")]
    public void Each_new_verb_travels_by_name_and_comes_back_the_same(LinkVerb verb, string? query)
    {
        var request = new LinkVerbRequest(verb, Query: query);
        var map = LinkVerbCodec.Encode(request);

        Assert.Equal(verb.ToString(), map[LinkVerbCodec.KeyVerb]);
        Assert.Equal(request, LinkVerbCodec.TryDecodeRequest(map));
    }

    [Fact]
    public void An_older_service_that_does_not_know_a_new_verb_reads_it_as_unknown()
    {
        // The client's fallbacks key on this: "unknown verb" means "an older service", and the app
        // says "update it" rather than showing an empty list as if it were the truth.
        var map = new Dictionary<string, string> { [LinkVerbCodec.KeyVerb] = "VoiceFetchV2" };

        Assert.Null(LinkVerbCodec.TryDecodeRequest(map));
    }

    [Fact]
    public void The_recording_transaction_has_its_own_code_and_a_protocol_that_says_so()
    {
        var codes = new[] { LinkIpc.TransactAsk, LinkIpc.TransactVerb, LinkIpc.TransactAudio, LinkIpc.TransactImage };

        Assert.DoesNotContain(LinkIpc.TransactRecording, codes);

        // A CLIENT CHECKS THE PROTOCOL BEFORE IT SENDS ONE: an older service answers an unknown
        // code with nothing at all, so the revision is the only warning there is.
        Assert.True(LinkIpc.Protocol >= 4, "recordings arrived in protocol 4; a client reading 3 must not send one");
    }
}
