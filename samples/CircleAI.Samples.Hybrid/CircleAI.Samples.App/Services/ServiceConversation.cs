// ServiceConversation.cs
//
// The conversation, with the thinking, the hearing and the voice all in CircleAI.
//
// DeviceConversation ran the whole loop in this process: a recogniser, a model, a
// synthesiser, a translator. This one keeps only the two cheap ends — the microphone
// and the speaker — and sends everything between them across the link.
//
// EVERYTHING ON THIS INTERFACE HAS A WAY ACROSS NOW (2026-12-12). This header used to
// list three things with no transaction - translating, reading a picture, and a file
// longer than one call - and by the time anybody read it the first two had one, and the
// third has one now (LinkIpc.TransactRecording). What a person met in the meantime was a
// translation screen that read "not available" out loud as the translation, a meeting
// that was answered instead of written down, and every recording reported as "nothing
// was said".
//
// AND THE LANGUAGE TRAVELS. The in-process turn told the recogniser what to expect and
// the brain what to reply in; this one sent neither, so the service guessed both - and
// a small model guesses English. The rule is TurnLanguage's, shared with that head.
//
// WHERE IT SAYS NO, IT STILL SAYS WHY - by throwing with the reason, never by returning
// something shaped like an answer. This repo has had that bug twice: a swallowed throw
// let the text model answer about a photograph, and a returned sentence was read out as
// a translation.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CircleAI.Assistant;
using CircleAI.Assistant.Device;
using CircleAI.Client;
using CircleAI.Linking;

namespace CircleAI.Samples.App.Services;

/// <inheritdoc />
/// <param name="brain">The service, over the link.</param>
/// <param name="memory">The person's memory, which is the service's.</param>
/// <param name="spoken">The language the person speaks, for what each turn should expect.</param>
/// <param name="settings">Whether they fixed the answering language.</param>
/// <param name="microphone">Whether this app may listen - asking Android's own question when nobody has answered it.</param>
public sealed class ServiceConversation(
    LinkedBrain brain, IRemembers memory, ISpokenLanguage spoken, ISettings settings, IMicrophoneAccess microphone) : IConversation
{
    /// <summary>Whether this app may listen, asked before anything says it is listening; says so when it may not.</summary>
    /// <remarks>
    /// NOBODY ASKED (2026-12-17). The in-process conversation asks before each turn; this one, which took its place, never did.
    /// A microphone Android has not allowed does not fail - it records nothing - so on a phone the app was new to, every press
    /// of "Tap and talk" and "Say it" ended in a tenth of a second with "I did not catch that.", as though the person had
    /// mumbled. It was not seen before because the P30 had said yes months ago. The owner found it on AngelDust, on the CV.
    /// </remarks>
    private async Task<bool> MayListenAsync(IProgress<TurnState> updates, CancellationToken ct)
    {
        if (await microphone.GrantedAsync(ct).ConfigureAwait(false)) return true;
        updates.Report(new TurnState(TurnPhase.Idle, Detail: MicrophoneAsk.NotAllowed));
        return false;
    }

    /// <inheritdoc />
    public Task<BrainState> StateAsync(CancellationToken ct = default) => brain.StateAsync(ct);

    /// <inheritdoc />
    /// <remarks>
    /// Preparing is binding, not loading. There is nothing here to warm up — the
    /// model is already resident in the service, which is the point of the split.
    /// </remarks>
    public async Task<string> PrepareAsync(IProgress<string>? progress = null,
                                           CancellationToken ct = default)
    {
        progress?.Report("connecting to CircleAI…");
        var state = await brain.StateAsync(ct).ConfigureAwait(false);
        return state.Detail;
    }

    /// <inheritdoc />
    public async Task TurnAsync(IProgress<TurnState> updates, CancellationToken ct = default)
    {
        // TOLD WHAT TO EXPECT, as the in-process turn is (TurnLanguage.Expect): the language the
        // person fixed, or the one they speak. The service's own guess is a small model's, and it
        // leans English.
        if (!await MayListenAsync(updates, ct).ConfigureAwait(false)) return;
        var now = await settings.LoadAsync(ct).ConfigureAwait(false);
        var heard = await ListenOnceAsync(updates, ct, TurnLanguage.Expect(now, spoken)).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(heard))
        {
            // SAID, AS THE IN-PROCESS TURN SAYS IT (DeviceConversation), AND NOT LEFT LISTENING ON
            // SCREEN (2026-12-12). This returned with nothing reported, so the last thing a screen
            // had been told was that it was listening: on the P30 the bar went on saying "hearing…"
            // for minutes after the conversation had ended, and a question asked into that was
            // heard by nothing. Every early return in a turn ends on an Idle with its reason - the
            // contract the bar reads.
            updates.Report(new TurnState(TurnPhase.Idle, Detail: "I did not catch that."));
            return;
        }

        // ANSWERED IN THE LANGUAGE IT WAS ASKED IN, unless they fixed one - the reply, the voice
        // and the read-out all follow it.
        var tag = TurnLanguage.Of(now, heard, spoken);
        updates.Report(new TurnState(TurnPhase.Thinking, Heard: heard, Language: tag));

        // SPOKEN AS IT IS WRITTEN, AS THE TURN THE PHONE'S NAME OPENS IS (WakeTurn): the opening
        // words as soon as they exist, each piece rendered behind the one being heard, through one
        // open track. This asked for the whole answer, then rendered the whole of it, then played
        // it, so the person waited for all of that in silence and the answer was thought over first.
        AndroidSpeechStream? speaker = null;
        string reply;
        try
        {
            await using var mouth = new SpokenReply(
                async (piece, tok) =>
                {
                    var audio = await brain.SpeakAsync(PlainReply.Clean(piece), tag, tok).ConfigureAwait(false);
                    return audio.Length > 0 ? audio : null;
                },
                (pcm, tok) =>
                {
                    if (speaker is null)
                    {
                        speaker = new AndroidSpeechStream(LinkAudioFormat.SampleRate);
                        updates.Report(new TurnState(TurnPhase.Speaking, Heard: heard, Language: tag));
                    }
                    return speaker.WriteAsync(pcm, tok);
                }, ct)
            { FirstWords = 1, NextWords = 8 };

            // THE BRAIN IS TOLD THE LANGUAGE, AFTER THE WORDS; the service looks things up with
            // the words alone (LinkedBrain.AskSpokenAsync).
            reply = await brain.AskSpokenAsync(TurnLanguage.Instruct(heard, tag), heard, mouth.Push, ct).ConfigureAwait(false);
            updates.Report(new TurnState(speaker is null ? TurnPhase.Thinking : TurnPhase.Speaking,
                                         Heard: heard, Reply: reply, Language: tag));
            await mouth.CompleteAsync().ConfigureAwait(false);
        }
        finally
        {
            if (speaker is not null) await speaker.DisposeAsync().ConfigureAwait(false);
        }

        updates.Report(new TurnState(TurnPhase.Idle, Heard: heard, Reply: reply, Language: tag));
    }

    /// <inheritdoc />
    /// <remarks>
    /// ENDS BY SAYING WHAT IT HEARD, OR THAT IT HEARD NOTHING, as the in-process head's does
    /// (DeviceConversation.DictateAsync). It returned with the screen still told it was listening.
    /// </remarks>
    public async Task<string?> DictateAsync(IProgress<TurnState> updates, CancellationToken ct = default,
                                            string? language = null)
    {
        if (!await MayListenAsync(updates, ct).ConfigureAwait(false)) return null;
        var heard = await ListenOnceAsync(updates, ct, language).ConfigureAwait(false);
        updates.Report(heard is null
            ? new TurnState(TurnPhase.Idle, Detail: "I did not catch that.")
            : new TurnState(TurnPhase.Idle, Heard: heard));
        return heard;
    }

    /// <inheritdoc />
    /// <remarks>
    /// A SESSION, NOT A TURN (2026-12-12). This ran TurnAsync - listen, ask, answer out loud
    /// - and returned nothing: the first sentence of the meeting was put to the brain as a
    /// question, the answer was said into the room, and not a word was written down. It is
    /// the in-process session now (DeviceConversation.SessionAsync): one microphone for the
    /// whole meeting, cut at the silences, each piece written down by the service's ears
    /// and appended, and the whole recording read again at the end. Nothing goes to the
    /// answering model at all.
    /// <para>
    /// THE CLOSING PASS GOES THE WAY A RECORDING GOES, because a meeting is longer than one
    /// call carries (LinkedTranscriber), and it runs even though the session was stopped -
    /// stopping means "I have finished speaking", not "throw away the accurate version".
    /// </para>
    /// </remarks>
    public async Task<string> SessionAsync(IProgress<TurnState> updates, CancellationToken ct = default,
                                           string? language = null, double silenceMs = 5000)
    {
        var tag = string.IsNullOrWhiteSpace(language) ? spoken.Current : language;
        try
        {
            if (!await MayListenAsync(updates, ct).ConfigureAwait(false)) return string.Empty;
            await using var mic = new AndroidAudioCapture();
            await using var session = new CircleAI.Voice.SpokenSession(mic, new LinkedTranscriber(brain), tag)
            {
                SilenceToEndMs = silenceMs,

                // WORDS WHILE THEY ARE STILL BEING SAID (2026-12-13): the button was pressed and nothing
                // showed until a piece had ended - 21 s on the P30, and a 23 s stretch of a video only
                // after Stop. The service's live ears where it has them for this language (its call);
                // otherwise the piece is read again every three seconds of it.
                OpenHearing = hearingCt => brain.OpenHearingAsync(tag, hearingCt),
                GrowingEverySeconds = 3,

                // TEN SECONDS A PIECE, NOT TWENTY-FIVE, BECAUSE EVERY READING CROSSES TO THE SERVICE INLINE
                // (2026-12-13). Android holds about a megabyte for everything in flight to one process, shared
                // by every caller and broken up by them: on the P30 a 25 s piece (800 KB) and then, alone, a
                // 20.7 s growing reading (663 KB) were refused ("FAILED BINDER TRANSACTION"), and the piece's
                // words never reached the screen. Ten seconds is 320 KB. Nothing is lost by it: the closing
                // pass reads the whole recording again in one, and goes as a file, not inline.
                MaxPieceSeconds = 10,
            };

            // FILTERED, as the in-process session is: a pause near a television must not be
            // written down as somebody having said "[Music]".
            session.Heard += (_, piece) => updates.Report(new TurnState(
                piece.Final ? TurnPhase.Idle : TurnPhase.Listening,
                Heard: CircleAI.Assistant.Heard.Speech(piece.All) ?? string.Empty, Language: tag));

            // The piece still being said, on the end of what is written - replaced when the piece ends.
            session.Growing += (_, piece) => updates.Report(new TurnState(
                TurnPhase.Listening,
                Heard: CircleAI.Assistant.Heard.Speech(piece.All) ?? string.Empty, Language: tag));

            updates.Report(new TurnState(TurnPhase.Listening, Language: tag));
            await session.ListenAsync(ct).ConfigureAwait(false);

            // THE LIVE TEXT, TAKEN BEFORE THE READ-BACK REPLACES IT (2026-12-13). ReadAgainAsync clears the
            // session's text and writes the read-back in its place, and the line below measured "live" after
            // that - so it always printed the read-back's length twice ("live 385, closing pass 385" for a
            // live text of 403), and the one line meant to show the two differ never could.
            // FILTERED as every piece on the screen was (Heard.Speech), so the two numbers compare like with
            // like and the "Reading it back…" moment shows no "[Music]" the live pieces had kept off it.
            var live = CircleAI.Assistant.Heard.Speech(session.Text) ?? string.Empty;

            updates.Report(new TurnState(TurnPhase.Thinking, Heard: live, Language: tag,
                                         Detail: "Reading it back…"));
            var final = CircleAI.Assistant.Heard.Speech(
                await session.ReadAgainAsync(CancellationToken.None).ConfigureAwait(false)) ?? string.Empty;

            // AND HOW MUCH OF THE PHONE'S OWN VOICE IT LEFT OUT (2026-12-12): a translation still
            // being said when a meeting started was written into it. The session skips whatever this
            // app is saying out loud now (SpokenSession.OwnVoiceNow), and the count is how a run on
            // the phone shows that it did - a zero alone could also mean it was never asked.
            Android.Util.Log.Info("CircleAI.Turn",
                $"session ({tag}): live {live.Length} chars, closing pass {final.Length} chars, "
                + $"{session.RecordedSeconds:0} s of speech, {session.OwnVoiceSeconds:0} s of this phone's own voice left out, "
                + $"words as they came from {session.GrowingFrom ?? "nowhere (no piece grew)"}");
            return final;
        }
        catch (OperationCanceledException)
        {
            updates.Report(new TurnState(TurnPhase.Idle));
            return string.Empty;
        }
        catch (Exception ex)
        {
            updates.Report(new TurnState(TurnPhase.Idle, Detail: Trouble.Say(ex)));
            return string.Empty;
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// THE SERVICE WRITES IT DOWN (2026-12-12). This declined every file - not only the long
    /// ones its own note gave as the reason - by returning Transcript.Nothing, and the screen
    /// read that as "Nothing was said in that recording" about recordings full of speech. A
    /// recording now goes to the service by file descriptor and is written down there as the
    /// in-process head wrote it down: in chunks, timed, and told apart by voice where that
    /// model is on the phone. A refusal is thrown with its reason, which the screen shows; an
    /// empty transcript now really is a quiet recording.
    /// </remarks>
    public Task<Transcript> TranscribeFileAsync(string path, string? language = null,
                                                IProgress<double>? progress = null,
                                                CancellationToken ct = default)
        => brain.TranscribeFileAsync(path, language, progress, ct);

    /// <inheritdoc />
    /// <remarks>
    /// THE SERVICE'S TRANSLATE REQUEST, THROUGH THE BRAIN. This returned "Translating is not
    /// available in this app yet." AS THE TRANSLATION, so the Translate screen put that sentence
    /// on the other person's half and read it out to them, in their language's voice, as if it
    /// were what had been said. The request has been on the wire since LinkVerb.Translate; a
    /// refusal now arrives as an exception carrying the reason, which the screen turns into words
    /// - a returned sentence would be read out as the translation (LinkedBrain.TranslateAsync).
    /// </remarks>
    public Task<string> TranslateAsync(string text, string fromTag, string toTag,
                                       CancellationToken ct = default)
        => brain.TranslateAsync(text, fromTag, toTag, ct);

    /// <inheritdoc />
    /// <remarks>
    /// DONE HERE, because it is formatting rather than intelligence: a transcript is
    /// already words with times on them, and turning that into SubRip needs no model
    /// and no service.
    /// </remarks>
    public string AsSubtitles(Transcript transcript, SubtitleFormat format = SubtitleFormat.SubRip)
    {
        ArgumentNullException.ThrowIfNull(transcript);
        var segments = transcript.Lines
            .Select(l => new CircleAI.Voice.TranscriptSegment(l.Text, l.Start, l.End) { Speaker = l.Speaker })
            .ToList();
        return format == SubtitleFormat.WebVtt
            ? CircleAI.Voice.Subtitles.ToVtt(segments)
            : CircleAI.Voice.Subtitles.ToSrt(segments);
    }

    /// <inheritdoc />
    /// <remarks>
    /// IN THE PERSON'S LANGUAGE WHEN NONE IS NAMED, as the in-process head says it
    /// (DeviceConversation.SayAsync). Unnamed went to the service as no language at all, and the
    /// service fell back to its own idea of the phone's language - a different store, in a
    /// different app, from the one this person chose.
    /// </remarks>
    public async Task SayAsync(string text, string? languageTag = null, CancellationToken ct = default)
    {
        var audio = await brain.SpeakAsync(text, languageTag ?? spoken.Current, ct).ConfigureAwait(false);
        if (audio.Length == 0) return;

        await PlayAsync(audio, ct).ConfigureAwait(false);
    }

    /// <summary>Plays what the service's voice rendered, in this app.</summary>
    /// <remarks>
    /// PLAYBACK STAYS HERE. An audio track is cheap and belongs to the app somebody is
    /// looking at — it knows when the screen went off and when to stop. ONE PLAYER FOR THE
    /// APP: the voice host plays through this too (MauiProgram), which it was never given,
    /// so the Translate screen and "Hear it" got the audio back and played nothing.
    /// </remarks>
    public static async Task PlayAsync(byte[] pcm, CancellationToken ct)
    {
        await using var player = new AndroidAudioPlayer();
        await player.PlayAsync(pcm, LinkAudioFormat.SampleRate, LinkAudioFormat.Channels,
                               LinkAudioFormat.BitsPerSample, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// IT WRITES THE WORDS DOWN. THAT IS ALL IT DOES, and getting that wrong cost a
    /// working app on the phone. This asked the brain and then spoke the answer -
    /// two round trips over the link, the second needing a voice model - while the
    /// screen sat awaiting it BEFORE making its own real ask. The contract says, in
    /// as many words, that it "never throws and never keeps the caller waiting", and
    /// the typed screen calls it on the way in precisely because it is supposed to be
    /// free. What a person saw was their question sitting on screen with no reply, no
    /// error and nothing in logcat.
    /// <para>
    /// NOT AWAITED, and it cannot throw out of here: a memory that could take a
    /// conversation down with it would deserve to be turned off. Same shape as
    /// DeviceConversation.HeardAsync, which had it right all along.
    /// </para>
    /// <para>
    /// CancellationToken.None deliberately: the token belongs to the turn, and a turn
    /// that ends must not cancel the note about what was said in it.
    /// </para>
    /// </remarks>
    public Task HeardAsync(string said, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(said)) return Task.CompletedTask;

        _ = Task.Run(async () =>
        {
            try { await memory.LearnAsync(said, CancellationToken.None).ConfigureAwait(false); }
            catch { /* a memory is never worth an answer */ }
        }, CancellationToken.None);

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    /// <remarks>
    /// THE BRAIN'S, AS IN THE IN-PROCESS HEAD (DeviceConversation.SeeAsync). This declined
    /// with a sentence shaped like an answer, on the grounds that the wire had no transaction
    /// for an image; it has had one since protocol 3 (LinkIpc.TransactImage), and the picture
    /// screens were already asking through the brain. The service shrinks the picture, asks
    /// whichever brain on the phone can see, and an older service says it cannot take
    /// pictures rather than the text model answering about one it never saw.
    /// </remarks>
    public Task<string> SeeAsync(string question, byte[] image, Action<string>? token = null,
                                 CancellationToken ct = default)
        => brain.SeeAsync(question, image, token, ct);

    /// <summary>Record until they stop talking, then ask the service for the words.</summary>
    /// <remarks>
    /// THE MICROPHONE IS THIS APP'S, the recogniser is not.
    /// <para>
    /// IT USED TO RECORD UNTIL THE LINK'S LIMIT, EVERY TIME. The loop had one stop
    /// condition - <see cref="LinkAudio.MaxAudioBytes"/>, 800 KB, which is 25,6
    /// seconds - and no idea whether anybody was still speaking. Measured on the
    /// P30 on 2026-10-16: a single sentence came back as "stt: 25,6 s audio |
    /// decode=5800 ms", to the decimal. So every spoken question waited about
    /// twenty seconds after the person had stopped, and then Whisper spent six
    /// seconds on a clip that was mostly silence instead of one second on the
    /// sentence. Roughly twenty-five seconds of every voice turn, gone before the
    /// brain had been asked anything.
    /// </para>
    /// <para>
    /// The endpointer that should have been here already existed: VoiceTurn, in
    /// the SDK, which ends the turn after 1,4 s of silence following speech and is
    /// what the device's own conversation uses. It was simply never wired to this
    /// app. Its own log line - floor, peak, gate, what ended it, seconds kept -
    /// says on the phone exactly how it judged each turn.
    /// </para>
    /// <para>
    /// The link limit stays as a ceiling. VoiceTurn stops at twenty seconds, which
    /// is inside it; the slice below only matters if that ever changes.
    /// </para>
    /// <para>
    /// HELD AT THE DEVICE LOCK, IT IS HEARD AGAIN ONCE THE PERSON HAS PASSED IT (2026-12-12). The
    /// ears used to hand back the service's refusal as the transcript, and the turn asked the brain
    /// "Open Circle AI and confirm it's you to continue." in place of the person's question. The
    /// ears that start mid-sentence only throw now; once the person has finished, whatever they did
    /// not manage is heard again through <see cref="LinkedBrain.TranscribeOnceUnlockedAsync"/>,
    /// which raises the lock in place and waits for it - after the speaking, never during it.
    /// </para>
    /// </remarks>
    private async Task<string?> ListenOnceAsync(IProgress<TurnState> updates, CancellationToken ct,
                                                string? language = null)
    {
        updates.Report(new TurnState(TurnPhase.Listening));

        ReadOnlyMemory<byte> audio;
        var turn = new VoiceTurn
        {
            Ears = (pcm, tok) => brain.TranscribeAsync(pcm.Length > LinkAudio.MaxAudioBytes ? pcm[..LinkAudio.MaxAudioBytes] : pcm, language, tok),
        };
        await using (var mic = new AndroidAudioCapture())
        {
            audio = await turn.ListenAsync(mic, ct).ConfigureAwait(false);
        }

        if (audio.Length == 0) return null;
        if (audio.Length > LinkAudio.MaxAudioBytes) audio = audio[..LinkAudio.MaxAudioBytes];

        // THINKING, WITH NO WORDS ON IT (2026-12-12). This said "hearing…" as the turn's Detail, and
        // a Detail is what a screen keeps as the turn's reason: the bar showed "hearing…" after every
        // answer and after the conversation had ended. The in-process turn never said it; the mark
        // already shows it is thinking.
        updates.Report(new TurnState(TurnPhase.Thinking));
        var heard = await HeardAsync(turn.Heard, audio, language, ct).ConfigureAwait(false);

        // An empty transcript is a RESULT — a quiet room — so it comes back as null
        // rather than an error a screen would show.
        return string.IsNullOrWhiteSpace(heard) ? null : heard;
    }

    /// <summary>
    /// What the ears made of the turn, or - when they did not manage it, or never started - the
    /// whole of it heard again, waiting for the device lock if the service holds it there.
    /// </summary>
    private async Task<string> HeardAsync(Task<string>? early, ReadOnlyMemory<byte> audio, string? language,
                                          CancellationToken ct)
    {
        if (early is not null)
        {
            try
            {
                return await early.ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // Refused, or the link dropped: heard again below, now that the person has finished.
                Android.Util.Log.Info("CircleAI.Turn", "hear: the early ears did not manage it (" + ex.Message + "); hearing it again");
            }
        }

        return await brain.TranscribeOnceUnlockedAsync(audio.ToArray(), language, ct).ConfigureAwait(false);
    }
}
