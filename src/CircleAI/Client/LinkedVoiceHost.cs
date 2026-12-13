// LinkedVoiceHost.cs
//
// Speaking, with the voice in the other process.
//
// WHAT THIS TAKES OUT OF A CLIENT APK. DeviceVoiceHost catalogues TTS models,
// selects one for the device and loads it through BundleModelLoader; VoiceWiring
// unpacks espeak's data and installs the phonemiser. Between them that is
// libespeak-ng.so, a 12 MB data zip, the ONNX runtime and whatever voice the person
// downloaded — in EVERY app that wants to talk. The service already owns all of it,
// so a client only needs bytes back and something to play them with.
//
// THE PHONEMISER GOES TOO, which is the part that is easy to miss. espeak-ng is
// GPL-3.0 and lives out-of-process precisely so linking it does not relicense the
// app; a client that no longer synthesises does not need that arrangement at all.
//
// WHAT STAYS HERE: playback. An audio track is cheap and belongs to the app somebody
// is looking at — it knows when to duck, when to stop, and when the screen went off.
// Only the VOICE crosses.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using CircleAI.Assistant;
using CircleAI.Linking;

namespace CircleAI.Client;

/// <summary>An <see cref="IVoiceHost"/> that asks the CircleAI service to speak.</summary>
/// <param name="brain">The linked brain; its connection is reused rather than a second bind.</param>
/// <param name="play">
/// Plays PCM in <see cref="LinkAudioFormat"/>. Supplied by the head, because playback
/// is platform work and this assembly should not pick an audio API for it.
/// </param>
public sealed class LinkedVoiceHost(LinkedBrain brain, Func<byte[], CancellationToken, Task>? play = null)
    : IVoiceHost
{
    private readonly LinkedBrain _brain = brain ?? throw new ArgumentNullException(nameof(brain));

    /// <inheritdoc />
    /// <remarks>
    /// Says where the sound came from, which matters when two apps on one phone can
    /// sound different: this one has no voice of its own and never did.
    /// </remarks>
    public string Provenance => "the shared CircleAI voice, over the cross-app link";

    /// <inheritdoc />
    /// <remarks>
    /// THE CONTRACT ASKS "CAN THIS HEAD SPEAK", not "does it own a voice", and the
    /// answer here is yes when CircleAI is installed. Its own header says why this
    /// must be truthful: a head that quietly returns silence gives somebody a
    /// "Hear it" button identical to a working one, which is worse than a button that
    /// explains itself.
    /// <para>
    /// A SYNCHRONOUS PROPERTY CAN ONLY ASK A SYNCHRONOUS QUESTION, so this checks
    /// whether the service is INSTALLED rather than whether the link is approved —
    /// binding is asynchronous and needs consent. An installed-but-unapproved service
    /// therefore reads OnDevice and the first SayAsync explains what to do, which is
    /// the better failure: the capability genuinely exists and one tap away.
    /// </para>
    /// </remarks>
    public VoiceAvailability Availability =>
        _brain.ServiceInstalled ? VoiceAvailability.OnDevice : VoiceAvailability.Unavailable;

    /// <inheritdoc />
    /// <remarks>
    /// THE SERVICE'S LIST, ASKED (2026-12-12). This returned nothing, on the reasoning that a
    /// client installs nothing - true, and the wrong conclusion: the service holds the voices and
    /// has no screen to show them on, so the languages screen of the one app that can was empty,
    /// on a phone whose whole point is speaking isiZulu. The rows are the service's own catalogue:
    /// what could be spoken, what each voice costs here, and whether it is already on the phone.
    /// <para>
    /// EMPTY STILL MEANS "NOT REACHED" - no link, or a service too old to list them - never an
    /// invented list.
    /// </para>
    /// </remarks>
    public async Task<IReadOnlyList<VoiceRow>> CatalogueAsync(CancellationToken ct = default)
    {
        var client = await _brain.LinkAsync(ct).ConfigureAwait(false);
        if (client is null) return Array.Empty<VoiceRow>();

        var reply = await client.VoicesAsync(ct).ConfigureAwait(false);
        if (!reply.Ok) return Array.Empty<VoiceRow>();

        var rows = new List<VoiceRow>(reply.Rows.Count);
        foreach (var row in reply.Rows)
            if (LinkVoiceRows.ReadVoice(row) is { } voice) rows.Add(voice);
        return rows;
    }

    /// <inheritdoc />
    /// <remarks>
    /// THE CHECKED GREETING, IN A VOICE THE SERVICE HAS MADE READY (2026-12-12). This declined,
    /// because there was no way to say "get this language's voice" and inventing a line would have
    /// been this app's words in the service's voice. Both halves exist now: the line is the
    /// product's checked table (SampleLanguages) - the same one the in-process head speaks - and
    /// the service fetches the voice while this follows it, so a quarter-gigabyte download shows
    /// its progress instead of a row that says "preparing" for ten minutes.
    /// <para>
    /// A SERVICE TOO OLD TO FETCH A VOICE is simply asked for the words, as before: it renders
    /// with whatever it decides it can run.
    /// </para>
    /// </remarks>
    public async Task<SpeakOutcome> SpeakAsync(string tag, IProgress<string>? progress = null,
                                               CancellationToken ct = default)
    {
        var greeting = SampleLanguages.Find(tag)?.Greeting;
        if (greeting is null)
            // Not a fabricated sentence: the table leaves a greeting null when nobody could
            // confirm it, and mispronouncing an invented phrase at a native speaker is worse
            // than saying nothing.
            return new SpeakOutcome(false, $"No checked phrase for '{tag}'.");

        var client = await _brain.LinkAsync(ct).ConfigureAwait(false);
        if (client is null) return new SpeakOutcome(false, "CircleAI is not linked to this app yet.");

        var clock = Stopwatch.StartNew();
        while (true)
        {
            var reply = await client.VoiceFetchAsync(tag, ct).ConfigureAwait(false);
            if (!reply.Ok)
            {
                if (reply.Error == "unknown verb") break;   // an older service: just ask for the words
                return new SpeakOutcome(false, reply.Error ?? "Circle AI could not get that voice ready.",
                                        clock.ElapsedMilliseconds);
            }

            var fetch = reply.Rows.Count > 0 ? LinkVoiceRows.ReadFetch(reply.Rows[0]) : null;
            if (fetch is null || fetch.State == VoiceFetchState.Ready) break;
            if (fetch.State == VoiceFetchState.Failed)
                return new SpeakOutcome(false, fetch.Detail, clock.ElapsedMilliseconds);

            progress?.Report(fetch.Detail);
            await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
        }

        return await SayAsync(tag, greeting, progress, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// The tag is the requested VOICE, passed through as a language hint. The service
    /// decides what it can actually run — it owns the catalogue and the device fit —
    /// so a client asking for a voice that is not installed gets the service's choice
    /// rather than a failure it cannot act on.
    /// <para>
    /// A SENTENCE AT A TIME (2026-12-12). This asked for the whole text in one call and played
    /// nothing until all of it was back. On the P30 a 138-character Japanese translation took the
    /// voice 48 s, so the person it was for heard nothing for 48 s, and the phone then said it on
    /// whichever screen was open by then - into a Transcribe session, which wrote it down. Each
    /// sentence is asked for on its own now and played as soon as it is back, the next being made
    /// while this one plays (SpokenReply.SayWholeAsync), which is how a spoken answer has been said
    /// for a long time (ServiceConversation.TurnAsync).
    /// </para>
    /// <para>
    /// SO THE TIME IT REPORTS IS THE WAIT FOR THE FIRST WORDS - what the person waited through, and
    /// what a host that renders a whole passage before playing it reports as well, because there
    /// the two are the same number. It was the time to the END of playback, which grew with the
    /// length of what was said and so measured the passage rather than the voice.
    /// </para>
    /// </remarks>
    public async Task<SpeakOutcome> SayAsync(string tag, string text,
                                             IProgress<string>? progress = null,
                                             CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text))
            return new SpeakOutcome(false, "There were no words to say.");

        var clock = Stopwatch.StartNew();
        progress?.Report("asking CircleAI to speak…");

        if (play is not { } player)
        {
            // NOTHING TO PLAY IT WITH, so nothing is gained by asking a sentence at a time: the
            // whole of it is asked for once, and what came back is reported - its reason too.
            var whole = await _brain.SpeakOnceUnlockedAsync(text, tag, ct).ConfigureAwait(false);
            var synth = clock.ElapsedMilliseconds;
            if (!whole.Ok) return new SpeakOutcome(false, whole.Error ?? CouldNotSpeak, synth);
            if (whole.Audio.Length == 0) return new SpeakOutcome(false, CouldNotSpeak, synth);

            return new SpeakOutcome(true,
                $"{whole.Audio.Length / 1024} kB of speech came back; this head has no player wired.",
                synth, AudioMs(whole.Audio.Length));
        }

        // WHY THE LAST SENTENCE LEFT OUT WAS LEFT OUT, so a passage that said nothing says why.
        string? leftOut = null;

        var playing = false;
        var said = await SpokenReply.SayWholeAsync(
            text,
            async (sentence, tok) =>
            {
                // HELD AT THE LOCK, THE PERSON IS ASKED AND IT IS SAID ONCE THEY HAVE PASSED IT
                // (2026-12-13). It came back refused, was turned into empty audio, and the passage
                // went quiet with nothing asked and nothing said.
                var reply = await _brain.SpeakOnceUnlockedAsync(sentence, tag, tok).ConfigureAwait(false);
                if (reply.Ok) return reply.Audio.Length > 0 ? reply.Audio : null;

                // STILL HELD AT THE LOCK, OR NO LOCK TO PASS: every sentence after this one would be
                // refused the same way, each after its own wait, so the passage stops asking here and
                // says why (SpokenPassage.Refused).
                if (EgressDenialCode.Parse(reply.Reason) != EgressDenial.None)
                    throw new InvalidOperationException(reply.Error ?? CouldNotSpeak);

                // ANY OTHER REFUSAL IS THIS SENTENCE'S: it is left out, and the next is tried.
                leftOut = reply.Error;
                return null;
            },
            (pcm, tok) =>
            {
                if (!playing)
                {
                    playing = true;
                    progress?.Report("playing…");
                }
                return player(pcm, tok);
            },
            ct).ConfigureAwait(false);

        var audioMs = AudioMs(said.AudioBytes);
        long? firstMs = said.FirstWords is { } first ? (long)first.TotalMilliseconds : null;

        // ONE LINE PER PASSAGE, so the wait for the first words can be read off the phone rather
        // than guessed from the service's per-sentence lines. The words themselves are not logged.
        Trace($"say ({tag}): {said.Heard}/{said.Sentences} sentences, first words after "
              + $"{(firstMs is { } f ? f + " ms" : "-")}, {audioMs} ms of audio, all of it in "
              + $"{(long)said.Took.TotalMilliseconds} ms"
              + (said.Refused is { } stopped ? $", stopped: {stopped.Message}" : "")
              + (leftOut is { } why && said.Refused is null ? $", left out: {why}" : "")
              + (said.PlayFailure is { } broke ? $", playback failed: {broke.Message}" : ""));

        if (said.PlayFailure is { } failed)
            // The service DID speak; playback is this app's failure and saying so
            // points at the right half. Blaming the link would send somebody to
            // reinstall CircleAI over a broken audio track.
            return new SpeakOutcome(false, $"CircleAI spoke, but playback failed here: {failed.Message}",
                                    firstMs, audioMs);

        // REFUSED: the reason the service gave, which says what to do - "confirm it's you", "set a
        // screen lock" - instead of a guess at what might have gone wrong.
        if (said.Refused is { } refused)
            return new SpeakOutcome(false, refused.Message, firstMs ?? (long)said.Took.TotalMilliseconds, audioMs);

        if (said.Heard == 0)
            return new SpeakOutcome(false, leftOut ?? CouldNotSpeak, (long)said.Took.TotalMilliseconds);

        return new SpeakOutcome(true, Provenance, firstMs, audioMs);
    }

    private const string CouldNotSpeak =
        "CircleAI could not speak that — it may not be linked, or the text may be "
        + "longer than one link call carries.";

    // Duration from the agreed format rather than from the player: it is known
    // before a single sample is played, so a caller can show it immediately.
    private static long AudioMs(long bytes) => bytes * 1000L / LinkAudioFormat.BytesPerSecond;

    /// <summary>One line to logcat.</summary>
    /// <remarks>Android.Util.Log directly, as LinkedBrain does: ILogger reaches nothing on Android.</remarks>
    private static void Trace(string line)
    {
        try { Android.Util.Log.Info("CircleAI.Turn", line); } catch { }
    }
}
