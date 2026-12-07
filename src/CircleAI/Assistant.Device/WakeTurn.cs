// WakeTurn.cs
//
// What happens after it hears its name.
//
// IT HEARD ITS NAME AND INCREMENTED AN INTEGER. The detector fired, the counter went
// up, and that was the whole of it: no tone, no microphone, no question, no answer.
// Every part had been built and nothing joined them, which is this repo's named
// first defect sitting on the headline feature. Measured on a P30 on 2026-10-01 - a
// person said "Hey B", the log read HEARD "HEY B" p=0.3029, and the phone did
// nothing at all.
//
// HERE RATHER THAN DeviceConversation, AND NOT FOR CONVENIENCE. That class is the
// app's turn loop and takes seven dependencies, two of which - ISpokenLanguage and
// ISettings - have no implementation anywhere in src/: the only ones in the tree sit
// inside the sample app, which the service cannot reference and which by the
// thin-client rule should not be holding them. A screen-off turn in the service does
// not need a dispatcher or a settings screen; it needs the microphone, the
// recogniser, the brain and the voice, and all four are already wired in this
// process.
//
// ONE MICROPHONE, AND THE WAKE LOOP IS HOLDING IT. Android hands out AudioRecord
// exclusively, so the sequence is strictly ordered: stop listening, wait for the
// capture to actually close, take it, give it back in a finally. ScreenUpWakeWord's
// own header spells out why the stop has to be awaited rather than cancelled -
// cancelling races perfectly on a fast machine and drops the first second of every
// question on a slow one, which reads to a person as "it ignored me".

using System.Diagnostics;
using Android.Util;
using CircleAI.Device;
using CircleAI.Linking;
using CircleAI.Voice;

namespace CircleAI.Assistant.Device;

/// <summary>Runs one spoken exchange, screen off, in the service's own process.</summary>
public static class WakeTurn
{
    private const string Tag = "CircleAI.WakeTurn";

    /// <summary>The recogniser and the voice. Set by the host at process start.</summary>
    /// <remarks>
    /// The SAME ServiceSpeech the link hands to clients, deliberately: one recogniser
    /// and one voice per device, so a spoken turn and a linked app cannot end up on
    /// different models or different languages.
    /// </remarks>
    public static ILinkSpeech? Speech { get; set; }

    /// <summary>Keeps this process on all the cores at full speed until disposed; null where the host has no way to. Set by the host at process start.</summary>
    public static Func<IDisposable?>? HoldCores { get; set; }

    /// <summary>How long a question may run before the turn gives up on it.</summary>
    /// <remarks>
    /// A CEILING, NOT A TARGET. The detector ends the turn on silence; this only
    /// catches the case where silence never comes - a television in the room, a
    /// pocket - and it has to exist, because the alternative is a microphone held
    /// open until the process dies.
    /// <para>
    /// AND IT WAS FIFTEEN SECONDS, WHICH IS A SENTENCE OR TWO. On the P30 on 2026-11-07 somebody explaining
    /// their situation was cut off before they had asked anything. Forty lets a person tell it; a room that
    /// is only loud is ended sooner, by the words stopping (<see cref="WordsStillFor"/>).
    /// </para>
    /// </remarks>
    private static readonly TimeSpan Longest = TimeSpan.FromSeconds(40);

    /// <summary>The quiet that ends a question.</summary>
    /// <remarks>
    /// LONGER THAN A SENTENCE BREAK, AND IT COSTS NOTHING. The brain starts on what was said at a fifth of
    /// a second's quiet and takes about two seconds to reach the voice, so a gate that shuts at a second
    /// was only ever waiting for the answer to catch up. On the P30 on 2026-11-07 that second cut people
    /// off at the end of a first sentence: "Answer in one word." and then nothing of the question.
    /// </remarks>
    private static readonly TimeSpan EndOfQuestion = TimeSpan.FromSeconds(1.7);

    /// <summary>How much longer it waits when the words stop on one that cannot end a sentence.</summary>
    private static readonly TimeSpan Unfinished = TimeSpan.FromSeconds(1.5);

    /// <summary>How many updates of the ears with nothing new end a question the gate will not end: about two seconds of a loud room.</summary>
    private const int WordsStillFor = 4;

    /// <summary>How long it waits for somebody to START, having said hello.</summary>
    /// <remarks>
    /// SEPARATE FROM <see cref="Longest"/>, WHICH IS A DIFFERENT QUESTION. That one
    /// bounds a question already under way; this one bounds the silence before any
    /// question at all, and the two must not share a number. Fifteen seconds of
    /// nothing is not patience, it is a phone that has stopped responding - measured
    /// on a P30 on 2026-10-03, where exactly that silence read as a dead turn.
    ///
    /// SIX SECONDS, between Siri (which closes at about three) and Alexa (about
    /// five), and longer than both because this one has just spoken and the person
    /// has to hear it finish first.
    /// </remarks>
    private static readonly TimeSpan FirstWord = TimeSpan.FromSeconds(6);

    /// <summary>How long it goes on listening after an answer: somebody carrying on needs no name and hears no hello.</summary>
    /// <remarks>
    /// A CONVERSATION IS NOT A STRING OF WAKES. Every turn was the name, a tone, "Hi.", a second tone and
    /// the answer, and then two and a half seconds of hearing nothing while the listener came back. The
    /// owner on 2026-11-07, listening to it: "feels repetitive".
    /// </remarks>
    private static readonly TimeSpan FollowUp = TimeSpan.FromSeconds(4);

    /// <summary>The longest somebody carrying on goes: past this it is a room with people in it, not a reply.</summary>
    /// <remarks>
    /// NOBODY NAMED IT THIS TIME, so nothing says it is being spoken to. On the P30 on 2026-11-07 the window
    /// took in forty seconds of a room, heard 926 characters of it, and answered them, turn after turn on
    /// the one "Hey B". What runs this long here is let go, and the conversation with it.
    /// </remarks>
    private static readonly TimeSpan LongestCarryingOn = TimeSpan.FromSeconds(15);

    /// <summary>How long after the time to start the ears may take to write the first word of somebody who did.</summary>
    private static readonly TimeSpan EarsBehind = TimeSpan.FromSeconds(1.5);


    /// <summary>How long a quiet lasts before the ears start on what has been said so far.</summary>
    /// <remarks>
    /// THE EARS WAITED OUT THE WHOLE HANGOVER, AND THEN STARTED. The gate has to hold a second to
    /// be sure somebody has finished; the ears do not, because a pause that turns out not to be
    /// the end only costs the work they had started, and that work is thrown away while the person
    /// is still talking. So the second of waiting is spent transcribing.
    /// </remarks>
    private static readonly TimeSpan EarsStartAfter = TimeSpan.FromMilliseconds(200);

    /// <summary>One turn at a time; a second wake while one is running is ignored.</summary>
    private static readonly SemaphoreSlim One = new(1, 1);

    // A TEST RECORDING IS NOT A PERSON. Its words are a script we wrote, and a test that can only
    // count an answer's letters cannot say whether the answer was right. From the real microphone
    // this stays false, and the words stay out of the log.
    private static bool _recording;

    /// <summary>Hear the question, answer it, say the answer.</summary>
    /// <param name="phrase">What was heard, for the log.</param>
    /// <param name="ct">Cancelled when the service is going away.</param>
    /// <param name="microphone">What to listen to; null is the phone's own microphone.</param>
    /// <param name="thenHear">With <paramref name="microphone"/>, what to listen to for each turn after the first.</param>
    public static async Task RunAsync(string phrase, CancellationToken ct = default, CircleAI.Voice.IAudioCapture? microphone = null,
        IReadOnlyList<CircleAI.Voice.IAudioCapture>? thenHear = null)
    {
        if (!await One.WaitAsync(TimeSpan.Zero, ct).ConfigureAwait(false))
        {
            Log.Info(Tag, "already in a turn - ignoring this wake");
            return;
        }

        _recording = microphone is not null;
        var took = false;
        SpokenAnswer? early = null;
        IDisposable? cores = null;

        try
        {
            // FIRST, BECAUSE EVERYTHING AFTER IT RUNS ON WHAT THIS GETS: with nothing of ours on the
            // screen the phone keeps this process and the brain's off the big cores, and with the
            // screen off it runs every core at half speed.
            cores = HoldCores?.Invoke();

            Log.Info(Tag, "woke on \"" + phrase + "\" - taking the microphone");

            // THE TONE FIRST, AND BEFORE THE MICROPHONE CHANGES HANDS. It is the only
            // signal a person gets with the screen off that they were heard at all,
            // and it has to arrive while they are still deciding whether to carry on.
            try { Earcon.Woke(); } catch { /* a tone is never worth the turn */ }

            // AND THE BRAIN STARTS ON THE NAME, NOT ON THE QUESTION.
            //
            // THE CHEAPEST SECONDS IN THE WHOLE TURN, AND THEY WERE BEING THROWN
            // AWAY. A cold load is 13 to 23 s on the P30; the greeting, the
            // microphone, the person speaking and Whisper transcribing are another
            // 4 to 8 - and all of that used to happen with the brain untouched,
            // because nothing asked it to start until the question was in hand.
            // Starting here runs the load UNDERNEATH the part of the turn that was
            // going to happen anyway, so a phone that would have answered at 20 s
            // answers at 13, and a warm one is unaffected.
            //
            // Fire-and-forget by nature - Start only posts an intent - and
            // swallowed, because ColdTurn asks again and waits properly later.
            // This is an optimisation, never the mechanism.
            try
            {
                CircleNeuronService.Start(global::Android.App.Application.Context);
                if (CircleNeuronService.Brain is { } brain)
                    _ = brain.EnsureReadyAsync(CancellationToken.None).ContinueWith(
                        t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            }
            catch (Exception ex) { Log.Warn(Tag, "could not start the brain early: " + ex.Message); }

            took = true;

            // THE MICROPHONE CHANGES HANDS WHILE IT SAYS HELLO, because hello does not need it. This
            // used to be stop, wait 700 ms for the end of the name to leave the room, say hello and only
            // then listen: two seconds on the P30 on 2026-11-07, with whatever was said in them lost. The
            // hello is what the end of the name now waits behind.
            var handing = CircleNeuronService.StopListeningAsync(ct);

            // AND THEN IT ANSWERS, BEFORE IT EXPECTS ANYTHING.
            //
            // THE TONE WAS NOT ENOUGH, measured on a P30 on 2026-10-03. A person said
            // "Hey B", the spotter heard it at p=0.4068, the beep played for 345 ms -
            // and they waited, because that is what every assistant they have used
            // does: you say the name, it answers, THEN you ask. This turn meanwhile
            // opened the microphone and sat there. Fifteen seconds later it had
            // collected 10,240 bytes - 0.32 seconds of speech - timed out, and said
            // nothing at all. Nobody was at fault; the order was.
            //
            // BEFORE THE MICROPHONE OPENS, not after, for two reasons: the person has
            // to hear it before they start talking, and speaking into a microphone we
            // are holding would put our own voice at the front of their question.
            //
            // NEVER FATAL. A greeting that failed to synthesise must not cost somebody
            // the turn - the tone already told them something happened, and a question
            // answered without a hello beats no answer.
            try
            {
                // AND THE BRAIN READS WHAT IT CAN WHILE IT DOES: what was said earlier in this
                // conversation is all known by now, and there is no point in anybody waiting for it.
                ReadAhead(string.Empty);

                // FROM THE WARMED COPY - see WarmAsync for the seven seconds this
                // used to cost on the first wake after the service started.
                await GreetAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { Log.Warn(Tag, "could not greet: " + ex.Message); }

            await handing.ConfigureAwait(false);

            var mic = microphone;
            for (var goingOn = 0; ; goingOn++)
            {
                var clock = new SpokenTurnClock();

                // THE ANSWER STARTS WHEN THE WORDS LOOK FINISHED, NOT WHEN THE MICROPHONE IS SURE. The gate
                // holds a good while of quiet in case it was only a pause, and it is right to. Nothing
                // says the brain has to sit that out: it starts on what the ears have, the voice is
                // held back until the gate agrees, and if they carry on it is stopped and nobody ever knew.
                // Both of these run on the ears' own thread, one at a time, and none after HearAsync.
                void Settled(string words)
                {
                    if (CircleAI.Assistant.Opener.IsNothingButHello(words)) return;
                    clock.Heard();
                    early = new SpokenAnswer(words, clock, ct);
                }

                void WentOn()
                {
                    early?.Stop();
                    early = null;
                }

                var question = await HearAsync(clock, mic, Settled, WentOn, goingOn == 0 ? FirstWord : FollowUp,
                    goingOn == 0 ? Longest : LongestCarryingOn, ct).ConfigureAwait(false);
                if (early is null) clock.Heard();

                if (string.IsNullOrWhiteSpace(question))
                {
                    early?.Stop();
                    Log.Info(Tag, "nothing was said");

                    // NOBODY TOOK IT UP, WHICH IS HOW A CONVERSATION ENDS: nothing to apologise for.
                    if (goingOn > 0) return;

                    // IT SAID HELLO AND THEN WENT QUIET, which is the same defect the
                    // greeting exists to fix, one step later: the person is left with no
                    // idea whether it is still listening, gave up, or broke.
                    try { await SayAsync(AssistantPersona.NothingHeard, ct).ConfigureAwait(false); }
                    catch (Exception ex) { Log.Warn(Tag, "could not say so: " + ex.Message); }

                    return;
                }

                // NEVER THE WORDS THEMSELVES. What a person says to their phone is not a
                // log line; its length is enough to tell a question from nothing.
                Log.Info(Tag, "heard: " + question!.Length + " chars");
                if (_recording) Log.Info(Tag, "the recording was heard as: " + question);

                // AND IF ALL THEY SAID WAS THE NAME AGAIN, IT HAS ALREADY ANSWERED. The
                // greeting went out before the microphone opened; saying it twice is
                // better than putting "Hey B" to a language model for thirty seconds.
                if (CircleAI.Assistant.Opener.IsNothingButHello(question))
                {
                    early?.Stop();
                    Log.Info(Tag, "that was a greeting, not a question");
                    return;
                }

                if (goingOn == 0)
                {
                    try { Earcon.Heard(); } catch { /* as above */ }
                }

                // WHAT THE BRAIN STARTED ON IS THE QUESTION, AS OFTEN AS NOT. When the last pass of the
                // ears heard it differently, what it has is an answer to something nobody asked.
                if (early is not null && !SameWords(early.Question, question!))
                {
                    Log.Info(Tag, "the words moved after the brain started; asking again");
                    await early.StopAsync().ConfigureAwait(false);
                    early = null;
                    clock.Heard();
                }

                var answer = early ?? new SpokenAnswer(question!, clock, ct);
                early = null;
                answer.Go();
                await HearItOutAsync(answer, watch: microphone is null, ct).ConfigureAwait(false);

                // AND THEY CAN GO ON, with the microphone already theirs.
                if (microphone is not null)
                {
                    if (thenHear is null || goingOn >= thenHear.Count) return;
                    mic = thenHear[goingOn];
                }
                ReadAhead(string.Empty);
            }
        }
        catch (OperationCanceledException)
        {
            // The service is stopping. The finally still gives the microphone back.
        }
        catch (Exception ex)
        {
            // A FAILED TURN MUST NOT TAKE THE LISTENER WITH IT. Whatever went wrong,
            // the phone has to go back to answering to its name - otherwise one bad
            // question leaves it deaf until somebody opens an app and switches it on.
            Log.Error(Tag, "turn failed: " + ex);
        }
        finally
        {
            // AN ANSWER THE TURN NEVER GOT TO WOULD WAIT FOR ITS GO FOR EVER, with the brain.
            early?.Stop();

            if (took)
            {
                try
                {
                    await CircleNeuronService.StartListeningAsync(CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Log.Error(Tag, "could not resume listening: " + ex.Message);
                }
            }

            cores?.Dispose();
            One.Release();
        }
    }

    // The answer, to its last word or until somebody talks over it.
    private static async Task HearItOutAsync(SpokenAnswer answer, bool watch, CancellationToken ct)
    {
        using var over = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var watching = watch ? WatchForThemAsync(answer, over.Token) : Task.CompletedTask;
        try { await answer.Finished.ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { /* they talked over it */ }

        over.Cancel();
        try { await watching.ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { /* the answer is over either way */ }
    }

    // THE PERSON CAN TALK OVER IT. This turn held on to the floor until the last word: nothing listened
    // while it spoke, so "stop" did nothing, and DeviceConversation's watcher never came here with it.
    private static async Task WatchForThemAsync(SpokenAnswer answer, CancellationToken over)
    {
        try
        {
            await answer.Sounding.WaitAsync(over).ConfigureAwait(false);

            // And a beat after that, so the first syllable of its own voice is not what it hears.
            await Task.Delay(TimeSpan.FromMilliseconds(700), over).ConfigureAwait(false);

            await using var mic = new AndroidAudioCapture();
            if (await new SpeechOnset().WaitAsync(mic, over).ConfigureAwait(false))
            {
                Log.Info(Tag, "talked over: stopping the answer");
                answer.Stop();
            }
        }
        catch (OperationCanceledException) { /* the answer finished first */ }
        catch (Exception ex) { Log.Warn(Tag, "could not listen for being talked over: " + ex.Message); }
    }

    // The same words, however the ears punctuated them this time.
    private static bool SameWords(string one, string other) =>
        Letters(one).SequenceEqual(Letters(other));

    private static IEnumerable<char> Letters(string text) =>
        text.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant);

    /// <summary>One answer on its way: asked, written and rendered, and kept from the speaker until told.</summary>
    private sealed class SpokenAnswer
    {
        private readonly CancellationTokenSource _stop;
        private readonly TaskCompletionSource _go = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _sounding = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly SpokenTurnClock _clock;

        public SpokenAnswer(string question, SpokenTurnClock clock, CancellationToken ct)
        {
            Question = question;
            _clock = clock;
            _stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Finished = Task.Run(() => RunAsync(_stop.Token), CancellationToken.None);
        }

        /// <summary>What it is the answer to.</summary>
        public string Question { get; }

        /// <summary>Done when the last word has been said, or it was stopped.</summary>
        public Task Finished { get; }

        /// <summary>Done when the first sound has gone out; never, if none does.</summary>
        public Task Sounding => _sounding.Task;

        /// <summary>The person has finished: the voice may start.</summary>
        public void Go() => _go.TrySetResult();

        /// <summary>That was not the question after all.</summary>
        public void Stop()
        {
            _stop.Cancel();
            _ = Finished.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }

        /// <summary>Stops it and waits until the brain has let go.</summary>
        public async Task StopAsync()
        {
            Stop();
            try { await Finished.ConfigureAwait(false); }
            catch (OperationCanceledException) { /* what was asked for */ }
        }

        // SPOKEN AS IT IS WRITTEN, ONE SENTENCE AT A TIME - AND THIS PATH WAS
        // THE ONE THAT NEVER GOT IT.
        //
        // SpokenReply was built in September for exactly this complaint ("big
        // gaps between speech input and Circle AI response") and wired into the
        // app's turn loop only. The screen-off turn - the one somebody uses
        // without picking the phone up - still generated the WHOLE answer, then
        // synthesised the WHOLE of it, then played it: measured on a P30 at 21,7
        // s of thinking followed by a render before any sound. The first
        // sentence now costs its own render instead of the paragraph's, and the
        // voice works through the rest while the model is still writing.
        //
        // AND THE HOLDING LINE GOES THROUGH THE SAME MOUTH, which is the only
        // arrangement in which it cannot talk over the answer: one queue, one
        // reader, strict order. Two players on one speaker is worse than
        // silence.
        //
        // AND THE VOICE RENDERS AHEAD. One step per sentence meant the next one was not
        // started until the last had finished playing: measured on the P30 on 2026-11-06, the
        // pieces of one answer came out of a phone that went quiet for seconds between them.
        //
        // AND ALL OF IT THROUGH ONE OPEN TRACK, so the pieces join up: a track built, played and
        // waited out for each piece is a pause in every sentence that nobody wrote.
        private async Task RunAsync(CancellationToken ct)
        {
            AndroidSpeechStream? speaker = null;
            try
            {
                await using var mouth = new SpokenReply(
                    (sentence, tok) => RenderAsync(sentence, _clock, tok),
                    async (pcm, tok) =>
                    {
                        await _go.Task.WaitAsync(tok).ConfigureAwait(false);
                        speaker ??= new AndroidSpeechStream(LinkAudioFormat.SampleRate);
                        _clock.FirstSound();
                        _sounding.TrySetResult();
                        _clock.Playing(TimeSpan.FromSeconds(pcm.Length / (double)(LinkAudioFormat.SampleRate * 2)));
                        await speaker.WriteAsync(pcm, tok).ConfigureAwait(false);
                    }, ct)
                { FirstWords = FirstWords, NextWords = NextWords };

                var answer = await AskAsync(Question, mouth, _clock, ct).ConfigureAwait(false);

                if (!string.IsNullOrWhiteSpace(answer))
                {
                    Log.Info(Tag, "answer: " + answer!.Length + " chars");
                    if (_recording) Log.Info(Tag, "the recording was answered: " + answer);
                }

                // The sentences are already in flight; this waits for the last word to
                // finish rather than for the text to.
                await mouth.CompleteAsync().ConfigureAwait(false);

                // ONE THAT WAS STOPPED SAID NOTHING BECAUSE IT WAS MEANT TO, and the turn's own line is to come.
                if (!ct.IsCancellationRequested) CircleAI.Voice.VoiceTrace.Write(_clock.Report());
            }
            finally
            {
                if (speaker is not null) await speaker.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>Record until they stop talking, and hand back what was said.</summary>
    /// <remarks>
    /// THE DETECTOR DECIDES WHEN THE TURN ENDS, not a timer. A fixed window either
    /// cuts somebody off mid-sentence or makes everybody wait out the remainder of
    /// it; EnergyVadDetector's thresholds were tuned on this phone and are the same
    /// ones the app's spoken turn uses.
    /// </remarks>
    private static async Task<string?> HearAsync(
        SpokenTurnClock turn, CircleAI.Voice.IAudioCapture? microphone, Action<string> settled, Action wentOn, TimeSpan firstWord, TimeSpan most,
        CancellationToken ct)
    {
        var speech = Speech;
        if (speech is null)
        {
            Log.Warn(Tag, "no recogniser wired - cannot hear a question");
            return null;
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(most + TimeSpan.FromSeconds(1));   // the gate gets there first, and says so

        var spoken = new List<byte>();
        var clock = Stopwatch.StartNew();
        Task<string>? early = null;
        CancellationTokenSource? earlyStop = null;

        // THE EARS THAT WORK WHILE THEY TALK, when there are some for this language. What follows
        // keeps the whole question all the same: those ears failing is no reason to lose it.
        var live = speech.BeginHearing(null);
        if (live is not null)
        {
            live.HeldStill += ReadAhead;
            live.Settled += settled;
            live.WentOn += wentOn;
        }

        // THE QUESTION IS NOW CAPTURED BY THE GATE THE WAKE WORD USES, AND KEPT
        // WHOLE. Both halves of that were wrong, and they were found from the one
        // wake that fired in four days of continuous listening on the P30:
        //
        //     06:43:50  HEARD "Hey B" in "HAY B"
        //     06:44:15  captured 20480 bytes in 15180 ms
        //     06:44:17  stt: 0,6 s audio ... 0 chars
        //     06:44:17  nothing was said
        //
        // Fifteen seconds of listening kept 0,64 seconds of audio. The wake had
        // worked, the owner asked his question, and 96 per cent of it was thrown
        // away before a recogniser ever saw it.
        //
        // THE FIRST HALF: A THRESHOLD FROM THE WRONG INSTRUMENT. This used
        // EnergyVadDetector at its default 0,02 RMS - a number taken from a
        // close-talking microphone. Through this phone's capture path the
        // owner's voice reads 0,002 to 0,016, so almost every frame of the
        // question scored as silence and only a plosive or two cleared the bar.
        // It is the same defect SpeechGate had at 0,004, living in a second
        // owner; one fact with two owners ends up with two answers, and here
        // the second answer was "nobody spoke".
        //
        // THE SECOND HALF: KEEPING FRAMES INSTEAD OF A QUESTION. Even with the
        // right threshold, adding only the frames that cleared it chops the
        // utterance into pieces - the quiet syllables, the consonants and the
        // gaps between words are exactly the frames a level test rejects, and a
        // recogniser needs all of them. And the loop ended the question at the
        // first gap it saw, which with a 300 ms silence count is the space
        // between two words.
        //
        // So the gate decides only WHEN the question starts and ends, and
        // everything between those two moments is kept, plus a moment before
        // the start so the first syllable is not clipped. The gate's own
        // hangover is a full second, so a pause to think is not an ending.
        try
        {
            await using var mic = microphone ?? new AndroidAudioCapture();
            // LearnsWhileOpen = false: a fresh gate that learned from the question
            // would take the question as the room and shut mid-sentence. See it.
            var gate = new CircleAI.Voice.SpeechGate { MostOpen = most, LearnsWhileOpen = false, Hangover = EndOfQuestion };

            // The last few blocks before the gate opened. A gate opens on the
            // block that clears its bar, and the attack of the first word is
            // quieter than its middle - without these it is clipped every time.
            var before = new Queue<byte[]>();
            const int BeforeBlocks = 3;     // ~300 ms at the capture's 100 ms blocks

            var started = false;
            var pcm = new float[1600];

            await foreach (var chunk in mic.CaptureAsync(deadline.Token).ConfigureAwait(false))
            {
                // THE ACKNOWLEDGEMENT IS STILL IN THE ROOM. This listens straight
                // after the phone has spoken, and the tail of its own sentence
                // reaches the microphone off the walls - which this gate would
                // otherwise open on, and call the question.
                //
                // ONLY UNTIL THE QUESTION STARTS. After that nothing of ours is playing: the answer's voice
                // waits for this gate. But a render marks the mouth open for as long as its audio will last,
                // for the app that plays it at once, so an answer ready early shut these ears on the very
                // quiet that closes the gate: on the P30 on 2026-11-06 the microphone stayed open two seconds
                // past the end of a question the capitals table answered, and the turn's clock, which takes
                // the gate's word for how long the quiet was, called a real 3,1 s 1,15 s.
                if (!started && CircleAI.Voice.OutLoud.Now) continue;

                var bytes = chunk.ToArray();
                var samples = bytes.Length / 2;
                if (samples > pcm.Length) pcm = new float[samples];
                for (var i = 0; i < samples; i++)
                    pcm[i] = (short)(bytes[i * 2] | (bytes[i * 2 + 1] << 8)) / 32768f;

                gate.Hold = live is not null && CircleAI.Voice.TurnEnd.LooksUnfinished(live.Words) ? Unfinished : TimeSpan.Zero;

                if (gate.Wants(pcm.AsSpan(0, samples)))
                {
                    if (!started)
                    {
                        started = true;
                        foreach (var b in before)
                        {
                            spoken.AddRange(b);
                            live?.Hear(b, TimeSpan.Zero);
                        }
                        before.Clear();
                    }
                    spoken.AddRange(bytes);
                    live?.Hear(bytes, gate.QuietFor);

                    if (live is not null)
                    {
                        // They have it in hand; nothing to start on the quiet.
                    }
                    else if (early is null && gate.QuietFor >= EarsStartAfter)
                    {
                        earlyStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        early = speech.TranscribeAsync(spoken.ToArray(), null, earlyStop.Token);
                    }
                    else if (early is not null && gate.QuietFor < EarsStartAfter)
                    {
                        // THEY WENT ON. What the ears have is not the whole question.
                        earlyStop!.Cancel();
                        earlyStop.Dispose();
                        earlyStop = null;
                        _ = early.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                        early = null;
                    }
                }
                else if (!started)
                {
                    before.Enqueue(bytes);
                    while (before.Count > BeforeBlocks) before.Dequeue();
                }

                // The gate closing after something was said is the end of the
                // question. Not "else if": a stretch that reaches Longest ends
                // on a block that WAS kept, and that is still an ending.
                if (started && gate.Closed)
                {
                    // THE ROOM OPENED IT AND THE ROOM SHUT IT, AND NOBODY HAS SAID ANYTHING. The gate knows
                    // the room now, and they still have the rest of their time to start in.
                    if (live is { Words.Length: 0 } && clock.Elapsed < firstWord)
                    {
                        started = false;
                        spoken.Clear();
                        continue;
                    }

                    turn.MicrophoneClosed(gate.Hangover + gate.Hold);
                    break;
                }

                // A LOUD ROOM NEVER GOES QUIET, BUT IT DOES NOT WRITE WORDS EITHER.
                if (started && live is { SameWordsFor: >= WordsStillFor, Words.Length: > 0 })
                {
                    turn.MicrophoneClosed(TimeSpan.FromSeconds(WordsStillFor * LiveHearing.BytesPerUpdate / (double)(2 * LinkAudioFormat.SampleRate)));
                    Log.Info(Tag, "the words stopped with the room still loud: taking that as the end");
                    break;
                }

                // AND SILENCE THAT NEVER BECOMES ANYTHING IS ITS OWN ANSWER. Without
                // this the loop runs the full Longest deadline on a room where nobody
                // spoke, which is fifteen seconds of a phone doing nothing visible
                // after it has just said hello.
                if (!started && clock.Elapsed > firstWord) break;

                // AND A ROOM THAT HOLDS THE GATE OPEN WITH NOTHING TO WRITE DOWN IS THE SAME SILENCE.
                if (started && live is { Words.Length: 0 } && clock.Elapsed > firstWord + EarsBehind)
                {
                    Log.Info(Tag, "the gate is open and the ears have heard no words: nobody is talking");
                    spoken.Clear();
                    break;
                }
            }

            // Levels only, as what was said is nobody's log line: these say what the room did to the turn.
            Log.Info(Tag, string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"the gate: room {gate.Floor:F4}, opens at {gate.Opening:F4}, between the words {gate.StretchQuiet:F4}, loudest {gate.StretchLoudest:F4}, {gate.Cut} cut"));

            if (most < Longest && gate.Cut > 0)
            {
                Log.Info(Tag, "that ran to its limit with nobody having named it: a room, not somebody carrying on");
                spoken.Clear();
            }
        }
        catch (OperationCanceledException)
        {
            // Deadline or shutdown. Whatever was said up to here is still worth asking.
            turn.MicrophoneClosed(TimeSpan.Zero);
        }
        catch
        {
            // The ears have a thread of their own, waiting for audio that is not coming.
            if (live is not null) await live.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        Log.Info(Tag, "captured " + spoken.Count + " bytes in " + clock.ElapsedMilliseconds + " ms");
        if (spoken.Count == 0)
        {
            if (live is not null) await live.DisposeAsync().ConfigureAwait(false);
            return null;
        }

        if (live is not null)
        {
            await using (live.ConfigureAwait(false))
            {
                try
                {
                    var words = await live.FinishAsync(ct).ConfigureAwait(false);
                    Log.Info(Tag, "the live ears: " + live.Spent);
                    return words;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Log.Warn(Tag, "the live ears failed, hearing it again: " + ex.GetType().Name + " " + ex.Message);
                }
            }
        }

        // WHAT THE EARS STARTED ON THE QUIET HAS THE WHOLE QUESTION: only quiet has come in since.
        if (early is not null)
        {
            try { return await early.ConfigureAwait(false); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { /* heard again below */ }
            finally { earlyStop?.Dispose(); }
        }

        return await speech.TranscribeAsync(spoken.ToArray(), null, ct).ConfigureAwait(false);
    }

    // Hands the brain what has been said so far: a head start on the question, and only that.
    private static void ReadAhead(string words)
    {
        try
        {
            CircleNeuronService.Asks?.ReadAhead(new CircleAI.Assistant.Requests.AskSubmission(
                CallerKey: CallerKey,
                ClientRequestId: null,
                SessionId: SpokenSession(),
                Lane: CircleAI.Assistant.Requests.AskLane.Assistant,
                Message: words,
                Question: words,
                Spoken: true));
        }
        catch (Exception ex) { Log.Warn(Tag, "could not read ahead: " + ex.GetType().Name); }
    }

    /// <summary>Put the question to the brain, starting and waiting for it if need be.</summary>
    /// <remarks>
    /// THIS METHOD IS WHY "VOICE STILL DOESN'T RESPOND TO ME". It used to read
    /// <c>if (node is null || !node.IsReady) { Log.Warn("nothing to ask"); return
    /// null; }</c> - and the caller returns on a null answer, so on any phone where
    /// EMUI had killed the service the whole turn ended without a sound. The person
    /// said "Hey B", heard a hello and a beep, asked their question, and got
    /// nothing. Measured on a P30 on 2026-10-10.
    /// <para>
    /// The link path had been fixed for exactly this a day earlier and this one was
    /// not, because the rule was a private static on an Android Service that no test
    /// leg could see. <see cref="ColdTurn"/> now owns it for both, and whether a
    /// turn can end in silence is asserted on net9 and net10.
    /// </para>
    /// </remarks>
    private static async Task<string?> AskAsync(
        string question, SpokenReply mouth, SpokenTurnClock turn, CancellationToken ct)
    {
        // THROUGH THE QUEUE, LIKE EVERY OTHER QUESTION, when the host has one. The wake
        // turn used to ask the in-process node directly and contend for its lock with
        // every app's question, with no record and no priority. Now it is an ask in the
        // Assistant lane - first in line - and it is spoken as it is written.
        if (CircleNeuronService.Asks is { } front)
            return await AskThroughQueueAsync(front, question, mouth, turn, ct).ConfigureAwait(false);

        var result = await ColdTurn.AnswerAsync(
            ready:   () => CircleNeuronService.Node?.IsReady == true,
            start:   () => CircleNeuronService.Start(global::Android.App.Application.Context),
            ask:     token => AskTheNodeAsync(question, mouth, token),

            // ENQUEUED, NOT SPOKEN. Handing the line to the same mouth is what
            // makes an overlap impossible; the newline is what makes it a complete
            // sentence, so it is taken straight away instead of waiting in the
            // buffer to be glued to the front of the answer.
            say:     (line, _) => { mouth.Push(line + "\n"); return Task.CompletedTask; },

            // THE FIRST SOUND, NOT THE LAST WORD. Without this the filler would be
            // decided on whether the whole answer had arrived, and could be queued
            // behind sentences already being spoken.
            started: mouth.Started,

            givenUp: () => CircleNeuronService.State == CircleNeuronService.ServiceState.Failed,
            log:     line => Log.Info(Tag, "the brain is " + line),
            ct:      ct).ConfigureAwait(false);

        // ALREADY IN THE QUEUE, BOTH OF THEM. ColdTurn has the mouth, so the
        // holding line and the excuse are in front of or instead of the answer by
        // the time this returns - and an empty answer is now correct rather than
        // silent, because something was said either way.
        if (result.Excuse is not null) Log.Warn(Tag, "said instead: " + result.Excuse);

        return result.Answer;
    }

    /// <summary>Who a spoken question is from, as the queue knows it.</summary>
    public const string CallerKey = "internal:assistant";

    private static string _session = Guid.NewGuid().ToString("N");
    private static DateTimeOffset _lastSpoken = DateTimeOffset.MinValue;

    /// <summary>
    /// The conversation a spoken question belongs to: the same one for five minutes, so
    /// "Hey B, and how far is that?" follows on from the question before it.
    /// </summary>
    /// <summary>The next spoken question starts a conversation of its own, as it would after five quiet minutes.</summary>
    public static void NewConversation() => _lastSpoken = DateTimeOffset.MinValue;

    internal static string SpokenSession()
    {
        var now = DateTimeOffset.UtcNow;
        if (now - _lastSpoken > TimeSpan.FromMinutes(5)) _session = Guid.NewGuid().ToString("N");
        _lastSpoken = now;
        return _session;
    }

    /// <summary>Whether a spoken conversation is active now - somebody spoke with the assistant in the last couple of
    /// minutes - so the deep brain's finished work may be folded into a gap rather than waiting for the next turn.</summary>
    public static bool InConversation => DateTimeOffset.UtcNow - _lastSpoken < TimeSpan.FromMinutes(2);

    private static int _foldingIn;

    /// <summary>
    /// Fold the deep brain's finished deliverables into an IDLE gap - no new turn needed (<see cref="FoldInSpeaker"/>):
    /// spoken only while a conversation is active (<see cref="InConversation"/>) and the floor is silent
    /// (<see cref="CircleAI.Voice.OutLoud"/>), through a short-lived track of its own, stopping the moment the person
    /// starts talking. The voice is built per turn on a phone, so this builds one for the fold-in. Called on a clock by
    /// the service; does nothing when nothing waits. ON-DEVICE: its timing, audio focus and barge-in are the P30's to judge.
    /// </summary>
    public static async Task FoldInPendingAsync(CancellationToken ct)
    {
        if (Speech is not { } speech || !FoldInChannel.HasPending) return;
        if (System.Threading.Interlocked.Exchange(ref _foldingIn, 1) != 0) return;   // one fold-in at a time
        try
        {
            await FoldInSpeaker.TryFoldInAsync(
                mayFoldInNow: () => InConversation && !CircleAI.Voice.OutLoud.Now,
                speak: async (text, tok) =>
                {
                    var pcm = await speech.SpeakAsync(text, null, tok).ConfigureAwait(false);
                    await using var speaker = new AndroidSpeechStream(LinkAudioFormat.SampleRate);
                    await speaker.WriteAsync(pcm, tok).ConfigureAwait(false);
                },
                ct).ConfigureAwait(false);
        }
        catch (Exception ex) { Log.Warn(Tag, "fold-in: " + ex.GetType().Name + " " + ex.Message); }
        finally { System.Threading.Interlocked.Exchange(ref _foldingIn, 0); }
    }

    private static async Task<string?> AskThroughQueueAsync(
        CircleAI.Assistant.Requests.IAskFront front, string question, SpokenReply mouth, SpokenTurnClock turn, CancellationToken ct)
    {
        var admission = front.Submit(new CircleAI.Assistant.Requests.AskSubmission(
            CallerKey: CallerKey,
            ClientRequestId: Guid.NewGuid().ToString("N"),
            SessionId: SpokenSession(),
            Lane: CircleAI.Assistant.Requests.AskLane.Assistant,
            Message: question,
            Question: question,
            Spoken: true));

        if (!admission.Accepted || admission.Record is null)
        {
            mouth.Push((admission.Refusal ?? AssistantPersona.CouldNotStart) + "\n");
            return null;
        }

        var id = admission.Record.Id;
        long seq = admission.Record.Seq;

        // STOPPED MEANS THE BRAIN STOPS TOO: an answer nobody wants is the next question's wait.
        using var stopping = ct.Register(() =>
        {
            try { front.Cancel(CallerKey, id); } catch { /* going away */ }
        });

        var pushed = string.Empty;

        // FIRST-BEAT AT ONCE: the warmed holding line goes into the mouth the instant the question is
        // admitted, ahead of the brain, so the first sound is the ~1.7 s mic tail plus its ~60 ms cached
        // play (WarmAsync/RenderAsync), not the queue's ~0.8 s poll. It leads even a fast answer (always-
        // ack, as the app's "One moment." does). The brain this path asks is the worker's, not
        // CircleNeuronService.Node, so a warm turn is the rule: "Let me think.", one cached sentence.
        // FOLD IN THE DEEP BRAIN'S FINISHED WORK AT THIS SEAM: the person has stopped and the floor has not begun
        // (ConcurrentMinds.MayFoldInNow), so a document the deep brain drafted while we talked is read into the
        // conversation now, ahead of this turn's answer, rather than waiting as a turn of its own (the owner:
        // "it folds into the conversation").
        if (FoldInChannel.HasPending
            && ConcurrentMinds.MayFoldInNow(new MindsNow(FloorSpeaking: CircleAI.Voice.OutLoud.Now, DeepWorking: true, CallerSpeaking: false)))
        {
            foreach (var delivered in FoldInChannel.Drain())
                mouth.Push(delivered + "\n");
        }

        mouth.Push(AssistantPersona.Thinking + "\n");

        while (!ct.IsCancellationRequested)
        {
            var ask = await front.WaitForChangeAsync(CallerKey, id, seq, TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
            if (ask is null) return null;
            seq = ask.Seq;

            // SPEAK WHAT IS NEW. The record carries the answer so far; the mouth cleans
            // and speaks it a sentence at a time, as it did when this streamed itself.
            if (ask.Text.Length > pushed.Length && ask.Text.StartsWith(pushed, StringComparison.Ordinal))
            {
                turn.FirstText();
                mouth.Push(ask.Text[pushed.Length..]);
                pushed = ask.Text;
            }

            if (!ask.IsFinal) continue;

            if (ask.State == CircleAI.Assistant.Requests.AskState.Succeeded)
            {
                // THE FINAL TEXT IS CLEANED, THE PARTIAL WAS NOT. Whatever of it has not
                // been spoken yet is the part after what was pushed - in either form.
                var cleanPushed = PlainReply.Clean(pushed);
                turn.FirstText();
                if (pushed.Length == 0) mouth.Push(ask.Text);
                else if (ask.Text.StartsWith(pushed, StringComparison.Ordinal)) mouth.Push(ask.Text[pushed.Length..]);
                else if (cleanPushed.Length > 0 && ask.Text.StartsWith(cleanPushed, StringComparison.Ordinal))
                    mouth.Push(ask.Text[cleanPushed.Length..]);
                mouth.Push("\n");
                return ask.Text;
            }

            if (pushed.Length == 0)
                mouth.Push((ask.Sentence ?? CircleAI.Assistant.Requests.AskSentences.CouldNotAnswer) + "\n");
            Log.Warn(Tag, $"spoken ask {id} ended {ask.State} ({ask.Kind})");
            return null;
        }

        return null;
    }

    /// <summary>Stream one answer out of the resident node, speaking as it goes.</summary>
    private static async Task<string?> AskTheNodeAsync(
        string question, SpokenReply mouth, CancellationToken ct)
    {
        var node = CircleNeuronService.Node;
        if (node is null) return null;

        var answer = new System.Text.StringBuilder();
        await foreach (var chunk in node
                           .StreamAsync(new[] { new CircleAI.Hosting.Chat.ChatTurn("user", question) })
                           .ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            answer.Append(chunk);

            // PUSHED RAW, AND CLEANED A SENTENCE AT A TIME WHERE IT IS SPOKEN.
            //
            // NOT PER FRAGMENT. PlainReply.Clean returns "" for anything blank, so
            // the single-space chunk a model emits between words would vanish and
            // "Hello world" would be said as "Helloworld"; and its code-fence state
            // does not survive between calls, so a fence split across two fragments
            // corrupts both. A sentence is the smallest unit that is safe to clean,
            // and it is exactly the unit the voice is handed.
            mouth.Push(chunk);
        }

        // The same cleaning the link does, for the same reason and more so: this one
        // is only ever spoken, so an asterisk is a syllable.
        return PlainReply.Clean(answer.ToString());
    }

    /// <summary>Say it out loud.</summary>
    /// <remarks>
    /// THE SAME VOICE THE LINK SERVES, so a spoken answer and an answer read aloud in
    /// an app sound like the same assistant rather than two of them.
    /// </remarks>
    /// <summary>The greeting, already rendered, so a wake never waits for a voice to load.</summary>
    private static byte[]? _greeting;

    // The other ways of saying it, rendered with it: the same word on every wake is a machine.
    private static readonly List<byte[]> OtherGreetings = [];
    private static int _greeted;

    // THE HOLDING LINES, RENDERED ONCE IN THIS VERY VOICE (first-beat). The queue path plays one the
    // instant it has the question, rather than synthesising two words while the person waits - the live
    // render was most of the first sound. Warmed here, not taken from AckBank, for the same reason the
    // greeting is: AckBank's other voice would hold in a different one from the answer. Null until warmed.
    private static byte[]? _thinking;   // "Let me think." - the brain is up and prefilling
    private static byte[]? _notUpYet;   // "My brain is still coming up." - it is still loading

    /// <summary>Whether the voice has been opened and the greeting rendered (Step 4: the voice primed).</summary>
    public static bool GreetingWarmed => _greeting is { Length: > 0 };

    /// <summary>
    /// Renders the greeting before anybody says the wake word.
    /// </summary>
    /// <remarks>
    /// SEVEN SECONDS OF NOTHING, MEASURED ON THE ONE WAKE THAT FIRED IN FOUR DAYS.
    /// <para>
    ///     06:43:50  HEARD "Hey B" in "HAY B"
    ///     06:43:59  tts: 3 chars -> 626 ms audio in 4438 ms (INCLUDING model open)
    ///     06:43:59  rendered 3 chars -> 626 ms audio in 7066 ms
    /// </para>
    /// <para>
    /// A person said its name and waited seven seconds to hear "Hi." - long
    /// enough to conclude it had not heard, and long enough that whatever they
    /// said next went into a microphone that was not yet listening for it. Four
    /// of those seconds were the voice model opening for the first time: the
    /// very next sentence, twenty-one characters, took 2,7 s with the model
    /// already open.
    /// </para>
    /// <para>
    /// AckBank exists for exactly this and its header says so - "synthesising
    /// 'Yes?' at wake time would cost the same seconds it exists to cover" - but
    /// it renders through CircleAITtsProbe rather than the voice this turn speaks
    /// with, into a cache directory that belongs to whichever app process called
    /// it. Wiring it here would buy the speed with a greeting in a different
    /// voice from the answer, which its own remark warns against. So the turn
    /// warms ITS OWN voice and keeps its own greeting: rendering it once opens
    /// the model, which the engine cache then keeps open for every answer after.
    /// </para>
    /// <para>
    /// NEVER FATAL AND NEVER AWAITED BY STARTUP. A voice that cannot warm leaves
    /// the turn exactly as it was - greeting synthesised live - rather than
    /// holding up a service that has a microphone to open.
    /// </para>
    /// </remarks>
    public static async Task WarmAsync(CancellationToken ct = default)
    {
        var speech = Speech;
        if (speech is null) return;

        try
        {
            var clock = Stopwatch.StartNew();
            var pcm = await speech.SpeakAsync(AssistantPersona.Greeting, null, ct).ConfigureAwait(false);
            if (pcm.Length == 0)
            {
                Log.Warn(Tag, "greeting could not be warmed: the voice produced nothing");
                return;
            }

            // AND SAID AGAIN, BECAUSE THE FIRST TIME OPENED THE MODEL AND PROVED NOTHING ABOUT ITS
            // PACE (VoicePace). A voice that cannot keep up is passed over on the next render, so
            // this goes round until the voice that answers is the voice that greeted: a render to
            // measure one voice and a render to open the next, until a pair finds nothing wrong.
            for (var pair = 0; pair < 3; pair++)
            {
                var verdicts = CircleAI.Voice.VoicePace.Verdicts;
                pcm = await speech.SpeakAsync(AssistantPersona.Greeting, null, ct).ConfigureAwait(false);
                pcm = await speech.SpeakAsync(AssistantPersona.Greeting, null, ct).ConfigureAwait(false);
                if (CircleAI.Voice.VoicePace.Verdicts == verdicts) break;
            }

            _greeting = pcm;
            foreach (var line in AssistantPersona.OtherGreetings)
            {
                var other = await speech.SpeakAsync(line, null, ct).ConfigureAwait(false);
                if (other.Length > 0) lock (OtherGreetings) OtherGreetings.Add(other);
            }
            Log.Info(Tag, $"greeting warmed in {clock.ElapsedMilliseconds} ms - a wake will not wait for the voice to load");

            // THE FIRST-BEAT LINES, IN THE SAME VOICE: the queue path plays one the moment it has the
            // question instead of rendering it live (RenderAsync reads these back). Never fatal.
            var think = await speech.SpeakAsync(AssistantPersona.Thinking, null, ct).ConfigureAwait(false);
            if (think.Length > 0) _thinking = think;
            var notUp = await speech.SpeakAsync(AssistantPersona.NotUpYet, null, ct).ConfigureAwait(false);
            if (notUp.Length > 0) _notUpYet = notUp;

            await RehearseAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log.Warn(Tag, "greeting could not be warmed: " + ex.Message); }
    }

    /// <summary>
    /// Walks a turn's own path once with nobody waiting, so the first real one is not the one to pay for it.
    /// </summary>
    /// <remarks>
    /// THE FIRST QUESTION AFTER A START TOOK A SECOND AND A HALF LONGER THAN THE NEXT, and on this phone
    /// a start is every hour or so, so the first is most of them. Measured on the P30 on 2026-11-06:
    /// a second of it between the question going in and the brain being told, code running for the
    /// first time. A greeting is answered by the queue itself, so this costs no brain, leaves
    /// nothing in anybody's memory and says nothing out loud; the track is opened and shut for the
    /// same reason.
    /// </remarks>
    private static async Task RehearseAsync(CancellationToken ct)
    {
        try
        {
            await new AndroidSpeechStream(LinkAudioFormat.SampleRate).DisposeAsync().ConfigureAwait(false);

            if (CircleNeuronService.Asks is not { } front) return;
            var admission = front.Submit(new CircleAI.Assistant.Requests.AskSubmission(
                CallerKey: "internal:rehearsal",
                ClientRequestId: Guid.NewGuid().ToString("N"),
                SessionId: string.Empty,
                Lane: CircleAI.Assistant.Requests.AskLane.Assistant,
                Message: AssistantPersona.Greeting,
                Question: AssistantPersona.Greeting,
                Spoken: true));
            if (admission is { Accepted: true, Record: { } record })
                await front.WaitForChangeAsync("internal:rehearsal", record.Id, record.Seq, TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);

            await front.RehearseAsync(new CircleAI.Assistant.Requests.AskSubmission(
                CallerKey: "internal:rehearsal",
                ClientRequestId: null,
                SessionId: string.Empty,
                Lane: CircleAI.Assistant.Requests.AskLane.Assistant,
                Message: "Name one kind of bird.",
                Question: "Name one kind of bird.",
                Spoken: true), ct).ConfigureAwait(false);
            ReadAhead(string.Empty);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warn(Tag, "could not rehearse a turn: " + ex.GetType().Name);
        }
    }

    /// <summary>Says hello, from the warmed copy when there is one.</summary>
    private static async Task GreetAsync(CancellationToken ct)
    {
        var warm = _greeting;
        if (warm is not { Length: > 0 })
        {
            await SayAsync(AssistantPersona.Greeting, ct).ConfigureAwait(false);
            return;
        }

        lock (OtherGreetings)
        {
            var turn = _greeted++ % (OtherGreetings.Count + 1);
            if (turn > 0) warm = OtherGreetings[turn - 1];
        }

        await using var player = new AndroidAudioPlayer();
        await player.PlayAsync(
            warm, LinkAudioFormat.SampleRate, LinkAudioFormat.Channels, LinkAudioFormat.BitsPerSample, ct)
            .ConfigureAwait(false);
    }

    /// <summary>The words the voice starts on, before the first sentence is finished.</summary>
    public static int FirstWords { get; set; } = 1;

    /// <summary>The most words a later piece may wait for, short of the end of a sentence.</summary>
    private const int NextWords = 8;

    // One piece of an answer as samples, for the stage that plays them; null when there is nothing
    // to say or the voice could not. A thrown render is a piece lost, not the reply (SpokenReply).
    private static async Task<byte[]?> RenderAsync(string piece, SpokenTurnClock turn, CancellationToken ct)
    {
        var speech = Speech;
        var words = PlainReply.ForTheEar(piece);
        if (speech is null || string.IsNullOrWhiteSpace(words)) return null;

        // A HOLDING LINE IS PLAYED FROM ITS WARMED COPY, NOT SYNTHESISED NOW (first-beat): its two words
        // are a fixed phrase whose live render was most of the first sound, and the warmed copy is this
        // same voice (WarmAsync). Everything else is said as it is written.
        if (_thinking is { Length: > 0 } && words == PlainReply.ForTheEar(AssistantPersona.Thinking)) { turn.FirstPiece(words.Length); return _thinking; }
        if (_notUpYet is { Length: > 0 } && words == PlainReply.ForTheEar(AssistantPersona.NotUpYet)) { turn.FirstPiece(words.Length); return _notUpYet; }

        turn.FirstPiece(words.Length);
        var pcm = await speech.SpeakAsync(words, null, ct).ConfigureAwait(false);
        if (pcm.Length > 0) return pcm;

        Log.Warn(Tag, "the voice produced nothing");
        return null;
    }

    private static async Task SayAsync(string answer, CancellationToken ct)
    {
        var speech = Speech;
        if (speech is null) return;

        var pcm = await speech.SpeakAsync(answer, null, ct).ConfigureAwait(false);
        if (pcm.Length == 0)
        {
            Log.Warn(Tag, "the voice produced nothing");
            return;
        }

        await using var player = new AndroidAudioPlayer();
        // LinkAudioFormat, because that is what ServiceSpeech hands back - the same
        // 16 kHz mono 16-bit the link carries, so the spoken answer and a linked
        // app's are literally the same bytes at the same rate.
        await player.PlayAsync(
            pcm, LinkAudioFormat.SampleRate, LinkAudioFormat.Channels, LinkAudioFormat.BitsPerSample, ct)
            .ConfigureAwait(false);
    }
}
