#nullable enable

// VoiceTrace.cs
//
// Where the voice layer says how long it took.
//
// THE MEASUREMENTS WERE BEING TAKEN OUTSIDE THE THING BEING MEASURED. A caller
// timed TranscribeAsync with a stopwatch and logged "transcribe=6834 ms", which
// is true and useless: it cannot say whether that was the encoder, the decoder,
// building a processor that should have been kept, or an audio window six times
// longer than the audio. Six point eight seconds with no way to attribute it is
// a number to quote, not a number to act on.
//
// The component reports its own internals instead. Everything the caller could
// not see from outside — how much audio there was, how wide a window it was
// decoded in, how many threads, and where the milliseconds went — is written
// here, by the code that actually knows.
//
// A SINK RATHER THAN A LOGGER, because this assembly has no project references
// at all (checked: CircleAI.Voice.csproj lists none) and adding a logging
// dependency to reach one line of diagnostics would be the wrong trade. The
// host points this at whatever it already uses — Android.Util.Log on the phone,
// Console on the desktop — and nothing here needs to know which.
//
// Null by default, so a host that wires nothing pays a null check.

using System;

namespace CircleAI.Voice;

/// <summary>Diagnostic timing output from the voice layer.</summary>
public static class VoiceTrace
{
    /// <summary>Where trace lines go. Null — the default — discards them.</summary>
    public static Action<string>? Sink { get; set; }

    /// <summary>True when anything is listening, so callers can skip formatting.</summary>
    public static bool Enabled => Sink is not null;

    /// <summary>
    /// Whether a trace line may carry words that were actually spoken near the phone.
    /// </summary>
    /// <remarks>
    /// OFF BY DEFAULT, AND IT WAS ON FOR EVERYBODY. The keyword spotter's stall trace
    /// prints the three real tokens the model weighed on the frame it is waiting on -
    /// which is the single most useful line in diagnosing a wake word that will not
    /// fire, and is also fragments of whatever was being said in the room. The lines
    /// go to logcat, and logcat goes into bug reports and adb captures; the product
    /// promises that the listening is not kept.
    /// <para>
    /// So the diagnostic keeps the half that names the PHRASE - what the graph wants
    /// next, and how the model scored it - and drops the half that names what was
    /// heard instead, unless a host has deliberately turned it on. The host sets this
    /// from the same marker file CaptureDump uses (CaptureDump.Asked).
    /// </para>
    /// </remarks>
    public static bool KeepsSpeech { get; set; }

    /// <summary>Writes one line, if anything is listening.</summary>
    /// <remarks>
    /// Swallows sink failures. A diagnostic that can break the thing it is
    /// diagnosing is worse than no diagnostic — this must never be the reason a
    /// transcription throws.
    /// </remarks>
    public static void Write(string line)
    {
        var sink = Sink;
        if (sink is null) return;
        try { sink(line); } catch { /* never break the caller for a log line */ }
    }

    /// <summary>The most characters of speech one line carries; a longer passage goes in numbered parts.</summary>
    /// <remarks>Under logcat's limit for one entry (about 4 kB) with room for the label, in any script.</remarks>
    public const int MostSpeechPerLine = 800;

    /// <summary>
    /// Writes words that were actually spoken near the phone - only when <see cref="KeepsSpeech"/> is on,
    /// and in numbered parts when there are more than one line holds.
    /// </summary>
    /// <param name="label">What the words are, e.g. <c>stt heard (en, p=0.82)</c>.</param>
    /// <param name="words">The words. Nothing is written for none.</param>
    /// <returns>Whether anything was written.</returns>
    /// <remarks>
    /// A TEST OF WHAT WAS HEARD HAD TO ASK THE PERSON WHAT THEY HAD SAID (2026-12-13). Transcribe wrote a
    /// paragraph on the P30 and nothing on the phone could say afterwards what the ears had made of it -
    /// the trace carried seconds and a character count, never the words. Off by default, as every
    /// speech-carrying line here is, because the product promises the listening is not kept; switched on
    /// by the same deliberate marker that keeps the audio (CaptureDump.MarkerName).
    /// </remarks>
    public static bool WriteSpeech(string label, string? words)
    {
        if (!KeepsSpeech || Sink is null || string.IsNullOrWhiteSpace(words)) return false;

        // NEVER CUT BETWEEN THE TWO HALVES OF ONE CHARACTER: an emoji, or a CJK character outside the basic
        // plane, is two UTF-16 units, and a part ending on the first half prints as two broken symbols.
        var text = words.Trim();
        var pieces = new System.Collections.Generic.List<string>();
        for (var at = 0; at < text.Length;)
        {
            var take = Math.Min(MostSpeechPerLine, text.Length - at);
            if (take < text.Length - at && char.IsHighSurrogate(text[at + take - 1])) take--;
            pieces.Add(text.Substring(at, take));
            at += take;
        }

        for (var i = 0; i < pieces.Count; i++)
            Write(pieces.Count == 1 ? $"{label}: \"{pieces[i]}\"" : $"{label} {i + 1}/{pieces.Count}: \"{pieces[i]}\"");
        return true;
    }
}
