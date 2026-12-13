// VoiceTraceSpeechTests.cs
//
// A TEST OF TRANSCRIBE HAD TO ASK THE PERSON WHAT THEY HAD SAID (2026-12-13). On the P30 the
// Transcribe tab wrote a paragraph, and nothing on the phone could say afterwards what the ears had
// made of the speech: the recogniser's trace carried seconds and a character count, never the words.
// Asking the speaker makes the test depend on their memory. The words are now written by the recogniser
// itself (VoiceTrace.WriteSpeech, from WhisperNetTranscriber) - and ONLY behind the deliberate switch
// that also keeps the audio, because the product promises the listening is not kept.

using System;
using System.Collections.Concurrent;
using System.Linq;
using Xunit;
using VoiceTrace = global::CircleAI.Voice.VoiceTrace;

namespace CircleAI.Tests;

/// <summary>VoiceTrace's switch and sink are statics the whole suite shares: these tests flip them, so nothing runs beside them.</summary>
[CollectionDefinition("VoiceTraceSpeech", DisableParallelization = true)]
public sealed class VoiceTraceSpeechCollection;

/// <summary>Words that were spoken near the phone reach a log only when somebody deliberately asked.</summary>
[Collection("VoiceTraceSpeech")]
public sealed class VoiceTraceSpeechTests
{
    [Fact]
    public void Words_the_ears_heard_are_written_only_when_somebody_asked_for_them()
    {
        var lines = Capture(keepsSpeech: false, () =>
        {
            Assert.False(VoiceTrace.WriteSpeech("t-heard-off", "hello there"));

            VoiceTrace.KeepsSpeech = true;
            Assert.True(VoiceTrace.WriteSpeech("t-heard-on", "  hello there "));
            Assert.False(VoiceTrace.WriteSpeech("t-heard-none", "   "));
            Assert.False(VoiceTrace.WriteSpeech("t-heard-null", null));
        });

        Assert.Equal(new[] { "t-heard-on: \"hello there\"" }, Mine(lines, "t-heard"));
    }

    [Fact]
    public void With_nothing_listening_nothing_is_written_and_it_says_so()
    {
        var before = (VoiceTrace.Sink, VoiceTrace.KeepsSpeech);
        try
        {
            VoiceTrace.Sink = null;
            VoiceTrace.KeepsSpeech = true;
            Assert.False(VoiceTrace.WriteSpeech("t-nobody", "hello there"));
        }
        finally
        {
            (VoiceTrace.Sink, VoiceTrace.KeepsSpeech) = before;
        }
    }

    [Fact]
    public void A_long_passage_goes_in_numbered_parts_none_longer_than_a_log_line_holds()
    {
        // A meeting's read-back runs to thousands of characters, and logcat cuts one entry at about
        // 4 kB - silently, so the end of what was said would simply not be there.
        var passage = string.Concat(Enumerable.Repeat("会議の議事録です。", 200));   // 1,800 characters
        var lines = Capture(keepsSpeech: true, () => Assert.True(VoiceTrace.WriteSpeech("t-long", passage)));

        var mine = Mine(lines, "t-long");
        Assert.Equal(3, mine.Length);
        Assert.StartsWith("t-long 1/3: \"", mine[0], StringComparison.Ordinal);
        Assert.StartsWith("t-long 2/3: \"", mine[1], StringComparison.Ordinal);
        Assert.StartsWith("t-long 3/3: \"", mine[2], StringComparison.Ordinal);
        Assert.All(mine, l => Assert.True(Words(l).Length <= VoiceTrace.MostSpeechPerLine));

        // Nothing lost and nothing doubled: the parts put back together are the passage.
        Assert.Equal(passage, string.Concat(mine.Select(Words)));
    }

    [Fact]
    public void A_part_never_ends_on_half_of_a_character()
    {
        // An emoji is two UTF-16 units. Placed across the cut, a plain split would end one line on the
        // first half and start the next on the second - two broken symbols where one was said.
        var smile = char.ConvertFromUtf32(0x1F600);
        var passage = new string('a', VoiceTrace.MostSpeechPerLine - 1) + smile + "b";
        var lines = Capture(keepsSpeech: true, () => Assert.True(VoiceTrace.WriteSpeech("t-pair", passage)));

        var mine = Mine(lines, "t-pair");
        Assert.Equal(2, mine.Length);
        Assert.Equal(new string('a', VoiceTrace.MostSpeechPerLine - 1), Words(mine[0]));
        Assert.Equal(smile + "b", Words(mine[1]));
        Assert.Equal(passage, string.Concat(mine.Select(Words)));
    }

    /// <summary>Runs <paramref name="act"/> with a sink of its own and the switch as given, then puts both back.</summary>
    private static string[] Capture(bool keepsSpeech, Action act)
    {
        var before = (VoiceTrace.Sink, VoiceTrace.KeepsSpeech);
        var lines = new ConcurrentQueue<string>();
        try
        {
            VoiceTrace.Sink = lines.Enqueue;
            VoiceTrace.KeepsSpeech = keepsSpeech;
            act();
        }
        finally
        {
            (VoiceTrace.Sink, VoiceTrace.KeepsSpeech) = before;
        }
        return lines.ToArray();
    }

    private static string[] Mine(string[] lines, string label)
        => lines.Where(l => l.StartsWith(label, StringComparison.Ordinal)).ToArray();

    /// <summary>The words inside the quotes of one line.</summary>
    private static string Words(string line) => line[(line.IndexOf('"') + 1)..^1];
}
