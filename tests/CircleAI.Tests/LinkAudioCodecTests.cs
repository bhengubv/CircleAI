// LinkAudioCodecTests.cs
//
// The audio link's wire format. These matter more than most codec tests because a
// Parcel is an unframed byte stream: get the field order wrong on one side and the
// reader does not fail, it reads PLAUSIBLE NONSENSE — a verb that happens to be in
// range, a length that happens to parse — and then acts on it.

using System;
using System.Collections.Generic;
using CircleAI.Linking;
using Xunit;

namespace CircleAI.Tests;

public class LinkAudioCodecTests
{
    /// <summary>A Parcel stand-in: same ordered read/write, no Android.</summary>
    private sealed class Wire : LinkAudioCodec.IWriter, LinkAudioCodec.IReader
    {
        private readonly List<object?> _fields = new();
        private int _at;

        public void WriteInt(int value) => _fields.Add(value);
        public void WriteString(string? value) => _fields.Add(value);
        public void WriteBytes(byte[] value) => _fields.Add(value);

        public int ReadInt() => (int)_fields[_at++]!;
        public string? ReadString() => (string?)_fields[_at++];
        public byte[] ReadBytes() => (byte[])_fields[_at++]!;

        public void Rewind() => _at = 0;
        public int Count => _fields.Count;

        /// <summary>Corrupt one field, to prove a mismatch is caught rather than acted on.</summary>
        public void Poke(int index, object? value) => _fields[index] = value;
    }

    private static byte[] Speech(double seconds)
        => new byte[(int)(seconds * LinkAudioFormat.BytesPerSecond)];

    [Fact]
    public void A_transcribe_request_survives_the_wire()
    {
        var w = new Wire();
        var audio = Speech(3);
        audio[0] = 7; audio[^1] = 9;   // ends matter: a truncated array still round-trips

        Assert.True(LinkAudioCodec.TryWriteRequest(
            w, new LinkAudioRequest(LinkAudioVerb.Transcribe, audio, Language: "en-ZA"), out var refusal));
        Assert.Null(refusal);

        w.Rewind();
        var back = LinkAudioCodec.TryReadRequest(w);

        Assert.NotNull(back);
        Assert.Equal(LinkAudioVerb.Transcribe, back!.Verb);
        Assert.Equal("en-ZA", back.Language);
        Assert.Equal(audio.Length, back.Audio.Length);
        Assert.Equal(7, back.Audio[0]);
        Assert.Equal(9, back.Audio[^1]);
    }

    [Fact]
    public void A_speak_request_carries_words_and_no_audio()
    {
        var w = new Wire();
        Assert.True(LinkAudioCodec.TryWriteRequest(
            w, new LinkAudioRequest(LinkAudioVerb.Speak, Array.Empty<byte>(), "Good morning"), out _));

        w.Rewind();
        var back = LinkAudioCodec.TryReadRequest(w)!;

        Assert.Equal(LinkAudioVerb.Speak, back.Verb);
        Assert.Equal("Good morning", back.Text);
        Assert.Empty(back.Audio);
    }

    [Fact]
    public void Audio_past_the_binder_budget_is_refused_before_it_is_written()
    {
        // THE WHOLE REASON THE LIMIT IS DECLARED. A binder transaction has about a
        // megabyte, SHARED across everything in flight in the process — so a call
        // sized to the documented maximum fails only when something else happens to
        // be talking, intermittently, and blames whichever call was unlucky. Refusing
        // early turns that into a sentence.
        var w = new Wire();
        var tooMuch = new byte[LinkAudio.MaxAudioBytes + 1];

        Assert.False(LinkAudioCodec.TryWriteRequest(
            w, new LinkAudioRequest(LinkAudioVerb.Transcribe, tooMuch), out var refusal));
        Assert.Equal(0, w.Count);                      // nothing was written
        Assert.NotNull(refusal);
        Assert.Contains("seconds", refusal!);          // says it in time, not bytes
    }

    [Fact]
    public void The_limit_is_comfortably_under_the_kernels_budget()
    {
        // Leaving a quarter of the budget spare is what makes the failure mode
        // deterministic rather than "whenever something else is talking".
        Assert.True(LinkAudio.MaxAudioBytes < 1024 * 1024,
            "the limit must sit under the ~1 MB binder budget");
        Assert.True(LinkAudio.MaxAudioBytes <= 850 * 1024,
            "leave real headroom: the budget is shared across the process, not owned by this call");

        // and it has to be long enough for a spoken question, or it is useless
        Assert.True(LinkAudio.MaxSeconds >= 20,
            $"only {LinkAudio.MaxSeconds:0.#}s of speech fits; a spoken question needs more");
    }

    [Fact]
    public void The_service_re_checks_the_size_rather_than_trusting_the_caller()
    {
        // A service that trusts its callers on sizes is a service any app can crash.
        // Writing past the limit is impossible through TryWriteRequest, so this
        // fabricates the wire a hostile client would send.
        var w = new Wire();
        w.WriteInt(LinkAudioCodec.WireVersion);
        w.WriteInt((int)LinkAudioVerb.Transcribe);
        w.WriteString("");
        w.WriteString(null);
        w.WriteBytes(new byte[LinkAudio.MaxAudioBytes + 1]);

        w.Rewind();
        Assert.Null(LinkAudioCodec.TryReadRequest(w));
    }

    [Fact]
    public void A_wire_version_mismatch_is_declined_rather_than_guessed_at()
    {
        // Two apps on one phone update independently, so a client CAN be newer than
        // the service it binds. Reading a changed layout with old expectations gives
        // structurally valid rubbish; declining lets somebody be told which app needs
        // updating.
        var w = new Wire();
        LinkAudioCodec.TryWriteRequest(
            w, new LinkAudioRequest(LinkAudioVerb.Transcribe, Speech(1)), out _);
        w.Poke(0, LinkAudioCodec.WireVersion + 1);

        w.Rewind();
        Assert.Null(LinkAudioCodec.TryReadRequest(w));
    }

    [Fact]
    public void A_reply_that_does_not_parse_says_which_side_is_old()
    {
        var w = new Wire();
        LinkAudioCodec.WriteReply(w, LinkAudioReply.Transcribed("hello"));
        w.Poke(0, 99);

        w.Rewind();
        var reply = LinkAudioCodec.ReadReply(w);

        Assert.False(reply.Ok);
        Assert.Contains("v99", reply.Error!);
        Assert.Contains("updating", reply.Error!);
    }

    [Fact]
    public void Synthesis_that_overruns_the_budget_comes_back_as_a_failure_not_a_dead_binder()
    {
        // The direction nobody checks: a short sentence makes several seconds of
        // speech and a paragraph makes more than the link carries. Throwing inside
        // the service's own reply leaves the client with a dead binder and no reason.
        var w = new Wire();
        LinkAudioCodec.WriteReply(w, LinkAudioReply.Spoke(new byte[LinkAudio.MaxAudioBytes + 1]));

        w.Rewind();
        var reply = LinkAudioCodec.ReadReply(w);

        Assert.False(reply.Ok);
        Assert.Contains("seconds", reply.Error!);
        Assert.Empty(reply.Audio);
    }

    [Fact]
    public void Voice_is_its_own_scope_and_not_implied_by_chat()
    {
        // What is being approved differs in kind. Chat is "ask the shared brain a
        // question"; Voice is "send it whatever the microphone picked up", which can
        // include a conversation nobody meant to share. A person must be able to
        // refuse the second while allowing the first.
        Assert.NotEqual(LinkScope.Chat, LinkScope.Voice);
        Assert.False(LinkScope.Chat.HasFlag(LinkScope.Voice));
        Assert.False(LinkScope.Voice.HasFlag(LinkScope.Chat));

        // and it is a distinct flag bit, so a grant can hold both
        Assert.Equal(LinkScope.Chat | LinkScope.Voice, (LinkScope)(1 | 8));
    }

    [Fact]
    public void The_agreed_format_is_the_one_the_recognisers_expect()
    {
        // Stated rather than negotiated: a negotiation is a thing that can disagree,
        // and everything catalogued here resamples to 16 kHz mono 16-bit anyway.
        Assert.Equal(16_000, LinkAudioFormat.SampleRate);
        Assert.Equal(1, LinkAudioFormat.Channels);
        Assert.Equal(16, LinkAudioFormat.BitsPerSample);
        Assert.Equal(32_000, LinkAudioFormat.BytesPerSecond);
    }

    // ── the typed reason, which never reached audio (2026-12-12) ─────────────────
    //
    // A transcript held at the device lock crossed as the sentence alone, and the app took the
    // sentence for what the person had said: on the P30 the brain was asked "Open Circle AI and
    // confirm it's you to continue." in place of their question.

    [Fact]
    public void A_transcript_held_at_the_lock_says_why_by_kind_not_only_in_words()
    {
        var w = new Wire();
        LinkAudioCodec.WriteReply(w, LinkAudioReply.Failure(PersonGate.NotUnlocked, EgressDenialCode.Of(EgressDenial.NeedsUnlock)));

        w.Rewind();
        var reply = LinkAudioCodec.ReadReply(w);

        Assert.False(reply.Ok);
        Assert.Equal(PersonGate.NotUnlocked, reply.Error);
        Assert.Equal(EgressDenial.NeedsUnlock, EgressDenialCode.Parse(reply.Reason));
        Assert.Equal(string.Empty, reply.Text);   // never the sentence in the transcript's place
    }

    [Fact]
    public void An_older_services_reply_has_no_reason_and_still_reads()
    {
        // WRITTEN AS A SERVICE FROM BEFORE THE REASON WROTE IT: the five fields and nothing after.
        // This reader throws past its end, where a Parcel answers null - both read as no reason.
        var w = new Wire();
        w.WriteInt(LinkAudioCodec.WireVersion);
        w.WriteInt(0);
        w.WriteString(string.Empty);
        w.WriteString(PersonGate.NotUnlocked);
        w.WriteBytes(Array.Empty<byte>());

        w.Rewind();
        var reply = LinkAudioCodec.ReadReply(w);

        Assert.False(reply.Ok);
        Assert.Equal(PersonGate.NotUnlocked, reply.Error);
        Assert.Null(reply.Reason);
        Assert.Equal(EgressDenial.None, EgressDenialCode.Parse(reply.Reason));
    }

    [Fact]
    public void An_older_app_reads_a_reply_with_a_reason_exactly_as_before()
    {
        // THE VERSION DOES NOT MOVE AND NOTHING IS INSERTED: the reason is the last field, after
        // everything an older reader reads, so that reader stops where it always stopped.
        var w = new Wire();
        LinkAudioCodec.WriteReply(w, LinkAudioReply.Failure(PersonGate.NotUnlocked, EgressDenialCode.Of(EgressDenial.NeedsUnlock)));

        w.Rewind();
        Assert.Equal(LinkAudioCodec.WireVersion, w.ReadInt());
        Assert.Equal(0, w.ReadInt());
        Assert.Equal(string.Empty, w.ReadString());
        Assert.Equal(PersonGate.NotUnlocked, w.ReadString());
        Assert.Empty(w.ReadBytes());

        Assert.Equal(6, w.Count);
        Assert.Equal("NeedsUnlock", w.ReadString());   // ...and only then the reason
    }

    [Fact]
    public void A_translation_keeps_what_was_heard_with_the_reason_after_it()
    {
        var w = new Wire();
        LinkAudioCodec.WriteReply(w, LinkAudioReply.Translated("Where is the station", "Ekuphi isiteshi", new byte[] { 1, 2 }));

        w.Rewind();
        var reply = LinkAudioCodec.ReadReply(w);

        Assert.True(reply.Ok);
        Assert.Equal("Where is the station", reply.Heard);
        Assert.Equal("Ekuphi isiteshi", reply.Text);
        Assert.Equal(new byte[] { 1, 2 }, reply.Audio);
        Assert.Null(reply.Reason);
    }

    [Fact]
    public void A_transcript_that_came_back_carries_no_reason()
    {
        var w = new Wire();
        LinkAudioCodec.WriteReply(w, LinkAudioReply.Transcribed("What is the capital of France?"));

        w.Rewind();
        var reply = LinkAudioCodec.ReadReply(w);

        Assert.True(reply.Ok);
        Assert.Equal("What is the capital of France?", reply.Text);
        Assert.Null(reply.Reason);
    }

    // ── live ears over the link (LinkAudioVerb.Hear, 2026-12-13) ─────────────────

    [Fact]
    public void A_hearing_request_carries_its_name_and_whether_it_is_the_end()
    {
        var w = new Wire();
        var audio = Speech(0.5);
        audio[0] = 3;

        Assert.True(LinkAudioCodec.TryWriteRequest(
            w, new LinkAudioRequest(LinkAudioVerb.Hear, audio, Language: "en", Hearing: "abc123", End: true), out _));

        w.Rewind();
        Assert.Equal(LinkAudioCodec.HearWireVersion, w.ReadInt());   // its own version, so an older service refuses it

        w.Rewind();
        var back = LinkAudioCodec.TryReadRequest(w);

        Assert.NotNull(back);
        Assert.Equal(LinkAudioVerb.Hear, back!.Verb);
        Assert.Equal("abc123", back.Hearing);
        Assert.True(back.End);
        Assert.Equal("en", back.Language);
        Assert.Equal(3, back.Audio[0]);
    }

    [Fact]
    public void Opening_a_hearing_sends_no_name_and_the_reply_names_it()
    {
        var w = new Wire();
        Assert.True(LinkAudioCodec.TryWriteRequest(
            w, new LinkAudioRequest(LinkAudioVerb.Hear, Array.Empty<byte>(), Hearing: ""), out _));
        w.Rewind();
        var open = LinkAudioCodec.TryReadRequest(w)!;
        Assert.Equal(string.Empty, open.Hearing);
        Assert.False(open.End);

        var r = new Wire();
        LinkAudioCodec.WriteReply(r, LinkAudioReply.HeardSoFar("h-1", "the meeting is"));
        r.Rewind();
        var reply = LinkAudioCodec.ReadReply(r);

        Assert.True(reply.Ok);
        Assert.Equal("h-1", reply.Hearing);
        Assert.Equal("the meeting is", reply.Text);
        Assert.Null(reply.Heard);      // a hearing is not a translation
        Assert.Null(reply.Reason);
    }

    [Fact]
    public void A_transcribe_or_speak_stays_version_1_and_carries_no_hearing()
    {
        // NOTHING THAT EXISTED CHANGES: an older service reads these exactly as before.
        var w = new Wire();
        LinkAudioCodec.TryWriteRequest(w, new LinkAudioRequest(LinkAudioVerb.Transcribe, Speech(1)), out _);
        w.Rewind();
        Assert.Equal(LinkAudioCodec.WireVersion, w.ReadInt());
        Assert.Equal(5, w.Count);   // version, verb, text, language, audio - nothing more

        var r = new Wire();
        LinkAudioCodec.WriteReply(r, LinkAudioReply.Transcribed("hello"));
        r.Rewind();
        Assert.Equal(LinkAudioCodec.WireVersion, r.ReadInt());
        Assert.Null(LinkAudioCodec.ReadReply(Rewound(r)).Hearing);
    }

    [Fact]
    public void A_hearing_claiming_another_verbs_version_is_refused()
    {
        // EACH VERB HAS ONE VERSION: a hearing's layout read as version 1 would take its name for the next request.
        var w = new Wire();
        LinkAudioCodec.TryWriteRequest(
            w, new LinkAudioRequest(LinkAudioVerb.Hear, Speech(0.5), Hearing: "abc", End: false), out _);
        w.Poke(0, LinkAudioCodec.WireVersion);

        w.Rewind();
        Assert.Null(LinkAudioCodec.TryReadRequest(w));
    }

    [Fact]
    public void A_hearing_name_longer_than_any_the_service_gives_is_refused()
    {
        var w = new Wire();
        LinkAudioCodec.TryWriteRequest(
            w, new LinkAudioRequest(LinkAudioVerb.Hear, Speech(0.5), Hearing: new string('x', LinkAudioCodec.MostHearingChars + 1)), out _);

        w.Rewind();
        Assert.Null(LinkAudioCodec.TryReadRequest(w));
    }

    [Fact]
    public void A_hearing_refused_at_the_lock_still_carries_its_typed_reason()
    {
        var w = new Wire();
        LinkAudioCodec.WriteReply(w, LinkAudioReply.Failure("Open Circle AI and confirm it's you to continue.", "NeedsUnlock"));

        w.Rewind();
        var reply = LinkAudioCodec.ReadReply(w);

        Assert.False(reply.Ok);
        Assert.Equal("NeedsUnlock", reply.Reason);
        Assert.Null(reply.Hearing);
    }

    private static Wire Rewound(Wire w)
    {
        w.Rewind();
        return w;
    }
}
