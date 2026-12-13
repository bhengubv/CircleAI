// SpokenSession.cs
//
// A conversation, a meeting or a dictation, taken down as it happens - and then
// read again properly at the end.
//
// WHAT THIS REPLACES. The streaming path re-decoded the WHOLE buffer every
// second, so the cost of the next update grew with everything already said: a
// twenty-minute meeting spent its last minutes decoding twenty minutes of audio,
// once a second, on a phone. It is a design that cannot reach the length it is
// for.
//
// THE SHAPE, WHICH IS THE OWNER'S. Listening opens a session. Speech is cut into
// pieces at the silences between sentences, each piece is transcribed once, and
// the text is APPENDED to what came before. Talk again and it opens the next
// piece and carries on. Cost per update is the length of one sentence and stops
// growing; a meeting costs the same at minute twenty as at minute one.
//
// AND THEN IT READS IT AGAIN. The session keeps its own audio, so when it ends
// the whole recording can be put through in one pass. The live text is what you
// watch; the final pass is what you keep. This matters because the two are not
// the same quality and cannot be: a piece cut at a silence is decoded with no
// idea what follows it, and a word at the join has nothing after it to be
// disambiguated by. Read whole, it has both sides.
//
// NOTHING IS KEPT AFTERWARDS. The audio lives for the length of the session and
// is dropped when it is disposed, which is what the screens now promise - held
// while it is being used, never stored, never sent.

using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace CircleAI.Voice;

/// <summary>One piece of a session, as it lands.</summary>
/// <param name="Text">What this piece said.</param>
/// <param name="All">Everything the session has heard so far, this piece included.</param>
/// <param name="Seconds">How long this piece of speech was.</param>
/// <param name="Final">
/// True for the single result of the closing pass over the whole recording,
/// false for the live pieces.
/// </param>
public sealed record SpokenPiece(string Text, string All, double Seconds, bool Final = false);

/// <summary>
/// Listens for as long as it is asked to, writing down each sentence as it ends.
/// </summary>
public sealed class SpokenSession : IAsyncDisposable
{
    private const int SampleRate = 16_000;
    private const int BytesPerSample = 2;

    private readonly IAudioCapture _capture;
    private readonly IVoiceTranscriber _transcriber;
    private readonly string? _language;

    private readonly List<byte> _session = [];
    private readonly List<byte> _piece = [];
    private readonly List<byte> _quiet = [];

    /// <summary>The last moment of audio, kept in case it turns out to be speech.</summary>
    /// <remarks>
    /// PRESSING RECORD WHILE SOMEBODY IS ALREADY TALKING LOST THE FIRST THREE
    /// SECONDS OF THEM. Measured by meeting-sim: a 7,1 second clip at the start
    /// of a session came out as a 3,9 second piece reading "the quick brown fox,
    /// JUST over the lazy dog", where the same clip later in the same meeting -
    /// by then with a settled noise floor - came out whole and correct.
    /// <para>
    /// Any level-based detector is late, because it cannot know a sound was
    /// speech until enough of it has arrived to be sure, and at the start of a
    /// session it is latest of all: the floor has not yet learned what the room
    /// sounds like. A meeting is exactly where that bites, because somebody is
    /// usually mid-sentence when the recording starts.
    /// </para>
    /// <para>
    /// So the recent past is held and handed to the piece when speech is
    /// declared. It costs a second of memory and removes the whole class of
    /// problem rather than tuning the threshold against one recording.
    /// </para>
    /// </remarks>
    private readonly Queue<byte[]> _preRoll = new();
    private int _preRollBytes;
    private readonly StringBuilder _all = new();

    // NO STREAMING FOLLOWER HERE. One was declared and never used, which read as
    // if this class rode the gain the way the wake word does - it does not. Each
    // piece and the closing pass are lifted by SpeechGain.Normalise instead: the
    // audio is already captured, so its loudest moment is known and one
    // multiplier does the job with nothing to pump against and no lag to clip
    // through. Removed rather than wired up, because the whole-clip lift is the
    // right tool for a recording that has already finished.
    private double _floor = 0.02;
    private double _quietMs;
    private double _speechMs;
    private double _ownVoiceMs;
    private bool _speaking;
    private bool _disposed;

    // THE PIECE BEING SAID, on its way to whatever writes its words as it grows (GrowAsync); null when no
    // piece is open. Only the capture loop touches these two.
    private Channel<byte[]>? _growing;
    private CancellationTokenSource? _growingStop;

    // Which piece the growing words are for: a word that arrives after its piece has ended is not shown.
    private int _growingPiece;

    // Learned once a session: no live ears for this language, so pieces are read again instead.
    private volatile bool _noLiveEars;

    // Text, readable from the growing words' own thread - the StringBuilder is the capture loop's alone.
    private volatile string _written = string.Empty;

    // ONE READING AT A TIME, the piece's own and the growing ones alike (2026-12-13). On the P30 a growing
    // re-read of a 20 s piece was still on its way to the service when the piece reached 25 s and was sent for
    // its own reading. Android holds about a megabyte for everything one app has in flight to another; the two
    // together were 1,4 MB, and the piece's reading failed ("data parcel size 800104 bytes") - twice, and two
    // pieces were missing from the live text. So the piece's own reading waits for a growing one to come back,
    // a growing one is skipped while the piece's is out, and neither is abandoned once sent: a call given up
    // on here is still in flight to the service.
    private readonly SemaphoreSlim _reading = new(1, 1);

    /// <summary>How much audio goes to the live ears at a time: half a second, the pace they write at.</summary>
    private const int LiveBatchBytes = LiveHearing.BytesPerUpdate;

    /// <param name="language">
    /// What is being spoken, when it is known. Worth passing: detection on a tiny
    /// model leans to English, and a session is many decodes rather than one, so
    /// a wrong guess is wrong repeatedly.
    /// </param>
    public SpokenSession(
        IAudioCapture capture, IVoiceTranscriber transcriber, string? language = null)
    {
        _capture = capture ?? throw new ArgumentNullException(nameof(capture));
        _transcriber = transcriber ?? throw new ArgumentNullException(nameof(transcriber));
        _language = language;
    }

    /// <summary>How long a gap ends a piece.</summary>
    /// <remarks>
    /// IT CANNOT BE ONE NUMBER FOR BOTH JOBS, which is why it is settable rather
    /// than a constant. Five seconds is right for a meeting: people pause to
    /// think, and cutting at every breath would shred a sentence across three
    /// decodes and three chances to get its punctuation wrong. It is far too long
    /// for a question, where the same five seconds is five seconds of somebody
    /// waiting for an answer with nothing on screen.
    /// </remarks>
    public double SilenceToEndMs { get; init; } = 5_000;

    /// <summary>Speech shorter than this is not a piece.</summary>
    /// <remarks>
    /// A door, a cough, a chair. Without it every knock in a meeting room opens
    /// and closes a piece, and whisper answers a third of a second of nothing
    /// with a word it invented.
    /// </remarks>
    public double MinSpeechMs { get; init; } = 400;

    /// <summary>Longest piece before it is cut regardless of silence.</summary>
    /// <remarks>
    /// Whisper's window is thirty seconds and anything past it is not read at
    /// all. Somebody who talks for two minutes without a real pause must still
    /// get their words, so the piece is closed on length as well - a worse cut
    /// than a silence, and far better than silently losing the tail.
    /// </remarks>
    public double MaxPieceSeconds { get; init; } = 25;

    /// <summary>How loud speech has to be, relative to the quiet in the room.</summary>
    /// <remarks>
    /// RELATIVE, NOT ABSOLUTE. An absolute level is a promise about the room, the
    /// microphone and the distance, and it breaks the first time any of the three
    /// changes - which on a phone is constantly. The floor tracks the quietest
    /// recent audio and speech is what stands above it.
    /// </remarks>
    public double SpeechOverFloor { get; init; } = 2.5;

    /// <summary>How much of the closing silence stays on the end of a piece.</summary>
    /// <remarks>
    /// A MOMENT, NOT THE WHOLE TIMEOUT. Whisper reads the end of a sentence
    /// better with a little quiet after it — the last word is not left hard
    /// against the edge of the window — but a piece that carried the ENTIRE
    /// silence timeout would be decoded with five seconds of room tone stapled to
    /// it. That widens the encoder window, costs real time on a phone, and hands
    /// the model a stretch of nothing to invent words for.
    /// </remarks>
    public double TailMs { get; init; } = 250;

    /// <summary>How much of the moment before speech is kept.</summary>
    /// <remarks>
    /// Long enough to cover a detector that is late and a floor that has not
    /// settled; short enough that it is a second of memory rather than a
    /// recording. See <see cref="_preRoll"/> for the measurement that put it here.
    /// </remarks>
    public double PreRollMs { get; init; } = 1_000;

    /// <summary>How much speech the session will hold for the closing pass.</summary>
    /// <remarks>
    /// THE SCREEN OFFERS THIS FOR "A MEETING, AN INTERVIEW, A CLINIC
    /// APPOINTMENT", and the arithmetic of that is unforgiving: 16 kHz at
    /// sixteen bits is 32 KB of speech per second, so an hour of people actually
    /// talking is about 115 MB - held in a list that doubles its buffer as it
    /// grows, on a phone with 3,7 GB that is already carrying a half-gigabyte
    /// model. A two-hour meeting would take the app down, and it would do it at
    /// the end, having transcribed the whole thing.
    /// <para>
    /// Forty minutes of SPEECH - not of meeting, since the silences are not kept
    /// - is about 77 MB and covers the sessions this is for. Past it the
    /// recording stops growing and the live transcript carries on unaffected;
    /// what is lost is the closing pass over the earliest part, which is worth
    /// far less than the crash it replaces.
    /// </para>
    /// <para>
    /// SAID OUT LOUD WHEN IT HAPPENS. A closing pass that silently covered forty
    /// minutes of a ninety-minute meeting would be the most expensive kind of
    /// quiet failure: it looks like a complete re-read and is not.
    /// </para>
    /// </remarks>
    public double MaxRecordedSeconds { get; init; } = 40 * 60;

    /// <summary>Whether the phone's own voice is coming out of its speaker right now.</summary>
    /// <remarks>
    /// THE SESSION WROTE THE PHONE DOWN. Measured on the P30 on 2026-12-12: a translation the
    /// Translate screen had queued was still being said when the person opened Transcribe and
    /// pressed Start, and the session wrote 23 seconds of the phone's own Japanese into the meeting
    /// as "ZARBAN! YIBING! ... Elrato, Elrato, Elrato". The turn's microphone has skipped the
    /// phone's own sounds for a long time (VoiceTurn asks <see cref="OutLoud"/>), and so has the wake
    /// loop; this was a third microphone, and nothing told it.
    /// <para>
    /// <see cref="OutLoud"/> by default - the one owner of that fact, marked by the players that
    /// speak for the app (AndroidAudioPlayer, AndroidSpeechStream). Settable so a test can say it
    /// without the static.
    /// </para>
    /// </remarks>
    public Func<bool> OwnVoiceNow { get; init; } = static () => OutLoud.Now;

    /// <summary>How much of the phone's own voice the session left out, in seconds.</summary>
    /// <remarks>
    /// A COUNT, so a session that skipped nothing can be told apart from one that was never asked -
    /// the reason <see cref="OutLoud.Spoken"/> is a count too.
    /// </remarks>
    public double OwnVoiceSeconds => _ownVoiceMs / 1000;

    /// <summary>True once the recording stopped growing at its ceiling.</summary>
    public bool RecordingFull { get; private set; }

    /// <summary>Everything heard so far.</summary>
    public string Text => _all.ToString();

    /// <summary>How much audio the session is holding, in seconds.</summary>
    public double RecordedSeconds => _session.Count / (double)(SampleRate * BytesPerSample);

    /// <summary>Raised as each piece is written down, and once more at the end.</summary>
    public event EventHandler<SpokenPiece>? Heard;

    /// <summary>How often the words of a piece still being said are read again, in seconds of it; 0 is never.</summary>
    /// <remarks>
    /// A NOTE-TAKER WRITES AS THEY HEAR (2026-12-13). A piece was written down only when it ended - after
    /// <see cref="SilenceToEndMs"/> of quiet or <see cref="MaxPieceSeconds"/> of talking - so on the P30 a video's
    /// 23 seconds of commentary showed nothing until Stop was pressed, and the first words of the session came
    /// 21 seconds after the microphone opened. With this set, the piece so far is read again each time it has
    /// grown by this much, one reading at a time, and <see cref="Growing"/> says what it read. It is more work
    /// for the ears than reading each piece once, which is why the live ears come first (<see cref="OpenHearing"/>).
    /// </remarks>
    public double GrowingEverySeconds { get; init; }

    /// <summary>Live ears for one piece, or null when there are none for this language.</summary>
    /// <remarks>
    /// ASKED ONCE A SESSION: a null answer means there are none for this language, and the next piece is not
    /// going to find some. From then on the piece is read again instead (<see cref="GrowingEverySeconds"/>).
    /// </remarks>
    public Func<CancellationToken, Task<IHearingStream?>>? OpenHearing { get; init; }

    /// <summary>Raised with the words of the piece still being said, before it ends - not on the capture loop.</summary>
    /// <remarks>
    /// <see cref="SpokenPiece.Text"/> is the piece so far, <see cref="SpokenPiece.All"/> everything written down
    /// with it on the end. When the piece ends its own reading replaces them (<see cref="Heard"/>): these are
    /// the words you watch, not the words you keep.
    /// </remarks>
    public event EventHandler<SpokenPiece>? Growing;

    /// <summary>Where the words of pieces still being said came from, for the log; null until a piece grew.</summary>
    public string? GrowingFrom { get; private set; }

    /// <summary>
    /// Listen until cancelled, writing down each piece of speech as it ends.
    /// </summary>
    /// <remarks>
    /// Returns when the capture stops or the token is signalled. Cancelling is
    /// the normal way to end a session, not an error - so the last piece still in
    /// hand is flushed rather than thrown away, which is the difference between
    /// stopping a recording and losing the end of it.
    /// </remarks>
    public async Task ListenAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        try
        {
            await foreach (var chunk in _capture.CaptureAsync(ct).ConfigureAwait(false))
                await AcceptAsync(chunk, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The ordinary end of a session.
        }

        // WHAT WAS STILL BEING SAID WHEN IT STOPPED. Without this, pressing stop
        // mid-sentence loses that sentence - the piece is only ever written down
        // by a silence that, by definition, never came.
        await ClosePieceAsync(CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>Feeds one block of PCM in, as a microphone would.</summary>
    /// <remarks>
    /// PUBLIC BECAUSE A MICROPHONE IS NOT THE ONLY SOURCE. A session can be
    /// driven from a file, from a recording being replayed, or from a test with
    /// synthetic blocks - and the endpointing is the part worth exercising
    /// without a phone in the room. <see cref="ListenAsync"/> is this in a loop.
    /// </remarks>
    public async Task AcceptAsync(ReadOnlyMemory<byte> chunk, CancellationToken ct = default)
    {
        if (chunk.Length < BytesPerSample) return;

        var ms = chunk.Length / (double)(SampleRate * BytesPerSample) * 1000;

        // THE PHONE'S OWN VOICE IS NOT WHAT WAS SAID (OwnVoiceNow). Skipped before anything is
        // measured or kept, as the turn skips it: it moves no floor, opens no piece and never
        // reaches the closing pass. Nor does it end a sentence it talks over - the pause that ends
        // a piece is the room going quiet, and the phone talking is not that.
        if (OwnVoiceNow())
        {
            _ownVoiceMs += ms;

            // What was held as the run-up to a word was heard before the phone spoke; the next
            // thing anybody says comes after it.
            _preRoll.Clear();
            _preRollBytes = 0;
            return;
        }

        var rms = Rms(chunk.Span);

        // The floor falls quickly to a new quiet and rises slowly, so a room that
        // goes quiet is believed at once and one loud sentence does not convince
        // it that the room is loud.
        _floor = rms < _floor ? rms : _floor + (rms - _floor) * 0.002;

        var loud = rms > Math.Max(_floor * SpeechOverFloor, 0.006);

        if (loud)
        {
            // A GAP THAT TURNED OUT TO BE MID-SENTENCE. It was held back rather
            // than written into the piece, because most gaps end it; this one did
            // not, so it belongs in the middle of the sentence where it was said.
            if (_quiet.Count > 0)
            {
                AddToPiece(_quiet.ToArray());
                _quiet.Clear();
            }

            // A PIECE BEGINS: whatever writes its words as it grows starts now, so it
            // is given the run-up below as well as the speech.
            if (!_speaking) StartGrowing();

            // THE MOMENT BEFORE IT WAS CALLED SPEECH. A level detector is always
            // late, and at the start of a session it is latest of all because the
            // floor has not learned the room yet - which is precisely when
            // somebody is mid-sentence, because that is when recording starts.
            if (!_speaking && _preRoll.Count > 0)
            {
                foreach (var earlier in _preRoll) AddToPiece(earlier);
                _preRoll.Clear();
                _preRollBytes = 0;
            }

            _speaking = true;
            _speechMs += ms;
            _quietMs = 0;
            AddToPiece(chunk.Span);
        }
        else if (_speaking)
        {
            // HELD, NOT APPENDED. Writing silence into the piece as it arrives
            // means every piece carries the whole timeout: at the five-second
            // dictation setting, each sentence would be decoded with five seconds
            // of nothing stapled to it - which widens the encoder window, costs
            // real time on a phone, and hands whisper a stretch of room tone to
            // invent words for.
            _quietMs += ms;
            _quiet.AddRange(chunk.Span);
        }
        else
        {
            // Quiet, and nothing being said. Held only as long as it could still
            // turn out to have been the run-up to a word.
            var copy = chunk.ToArray();
            _preRoll.Enqueue(copy);
            _preRollBytes += copy.Length;

            var keep = (int)(PreRollMs / 1000 * SampleRate) * BytesPerSample;
            while (_preRollBytes > keep && _preRoll.Count > 0)
                _preRollBytes -= _preRoll.Dequeue().Length;
        }

        var longEnough = _piece.Count / (double)(SampleRate * BytesPerSample) >= MaxPieceSeconds;
        if (_speaking && (_quietMs >= SilenceToEndMs || longEnough))
            await ClosePieceAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Transcribes the piece in hand and appends it.</summary>
    private async Task ClosePieceAsync(CancellationToken ct)
    {
        // The piece is over: its words as they came stop here, and its own reading replaces them below.
        StopGrowing();

        // A LITTLE OF THE SILENCE, NOT ALL OF IT. Whisper reads the end of a
        // sentence better with a moment of quiet after it - the last word is not
        // left hanging at the edge of the window - but it only needs a moment.
        // A LITTLE OF THE SILENCE THAT ENDED IT, when there was one.
        //
        // NOT PADDED WHEN THERE WAS NOT. Appending manufactured silence to a
        // piece closed by stopping was tried and changed nothing: on a meeting
        // ending "the board meets on the second of April", the live piece came
        // back as "...on the second" with or without a quarter-second of digital
        // quiet after it. So the truncation is not the last word sitting against
        // the edge of the window, which was the guess. It is the decoder giving
        // up at a low-confidence point with the temperature fallback disabled -
        // and the closing pass recovers it because the whole meeting gives the
        // model the context to be confident, not because it has more room.
        //
        // Which is worth knowing, because it is the second measured case of the
        // closing pass recovering something the live pass dropped, and the
        // clearest evidence for keeping the audio at all.
        var tail = (int)(TailMs / 1000 * SampleRate) * BytesPerSample;
        if (_quiet.Count > 0)
            _piece.AddRange(_quiet.GetRange(0, Math.Min(tail, _quiet.Count)));
        _quiet.Clear();

        var audio = _piece.ToArray();
        _piece.Clear();

        var wasSpeaking = _speaking;
        var spoke = _speechMs;
        _speaking = false;
        _speechMs = 0;
        _quietMs = 0;

        // A cough is not a sentence. Dropped before it costs a decode, and before
        // whisper is given a third of a second of nothing to name.
        if (!wasSpeaking || audio.Length == 0 || spoke < MinSpeechMs) return;

        // THE RECORDING GETS IT, UNTIL IT IS FULL. What the closing pass reads is
        // the session as it was spoken, so it has the same evidence a person
        // listening back would - but not at the price of the app dying at the end
        // of a long meeting, having transcribed the whole thing.
        var ceiling = (int)(MaxRecordedSeconds * SampleRate) * BytesPerSample;
        if (_session.Count + audio.Length <= ceiling)
        {
            _session.AddRange(audio);
        }
        else if (!RecordingFull)
        {
            RecordingFull = true;
            VoiceTrace.Write(
                $"session: recording is full at {RecordedSeconds / 60:0} minutes of speech — "
                + "the transcript carries on, the closing pass will cover what was kept");
        }

        SpeechGain.Normalise(audio);

        var seconds = audio.Length / (double)(SampleRate * BytesPerSample);
        var said = await Read(audio).ConfigureAwait(false);
        if (said.Length == 0) return;

        Append(said);
        Heard?.Invoke(this, new SpokenPiece(said, Text, seconds));
    }

    /// <summary>
    /// Reads the WHOLE recording again, in one pass, and replaces the text.
    /// </summary>
    /// <remarks>
    /// THE REASON THE AUDIO IS KEPT AT ALL. The live text is written a sentence
    /// at a time, and a sentence decoded alone has nothing after it: a word at
    /// the join is guessed with only its left-hand side, punctuation restarts at
    /// every piece, and a name said once at the beginning cannot inform the
    /// spelling of the same name at the end.
    /// <para>
    /// Read whole, all of that is available at once. It costs one more pass over
    /// audio that is already in hand, at the moment somebody has stopped talking
    /// and is not waiting on a word - which is the only moment in the whole
    /// session when a long decode is free.
    /// </para>
    /// <para>
    /// The live text is not discarded until this succeeds. A final pass that
    /// throws must not take the meeting with it.
    /// </para>
    /// </remarks>
    public async Task<string> ReadAgainAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_session.Count == 0) return Text;

        var whole = _session.ToArray();
        SpeechGain.Normalise(whole);

        var said = await Read(whole).ConfigureAwait(false);
        if (said.Length == 0) return Text;

        // A PARTIAL RE-READ MUST NOT REPLACE A COMPLETE TRANSCRIPT. When the
        // recording hit its ceiling the closing pass covers only what was kept,
        // so replacing the live text with it would silently delete the beginning
        // of a long meeting - a far worse outcome than the slightly rougher
        // wording the live pass produces.
        if (RecordingFull)
        {
            VoiceTrace.Write(
                "session: the recording was full, so the closing pass is not the whole "
                + "meeting — keeping the transcript written as it happened");
            return Text;
        }

        _all.Clear();
        _all.Append(said);
        _written = said;

        Heard?.Invoke(this, new SpokenPiece(said, said, RecordedSeconds, Final: true));
        return said;
    }

    private async Task<string> Read(byte[] audio)
    {
        // AFTER ANY GROWING READING STILL ON ITS WAY, and not abandoned once sent (_reading): a stop
        // pressed meanwhile is honoured when this comes back, with the piece's words kept.
        await _reading.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            var result = await _transcriber
                .TranscribeAsync(audio, CancellationToken.None, _language).ConfigureAwait(false);
            return (result?.Text ?? "").Trim();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // ONE BAD PIECE IS NOT A BAD MEETING. A decode that throws loses its
            // own sentence and nothing else; taking the session down would lose
            // the nineteen minutes before it.
            VoiceTrace.Write($"session: could not read a piece: {ex.Message}");
            return "";
        }
        finally
        {
            _reading.Release();
        }
    }

    /// <summary>Joins a piece to what is already written.</summary>
    /// <remarks>
    /// A space unless there is punctuation to sit against, because whisper
    /// returns each piece already trimmed and joining them bare produces
    /// "the meetingis at three".
    /// </remarks>
    private void Append(string piece)
    {
        if (_all.Length > 0 && _all[^1] is not (' ' or '\n')) _all.Append(' ');
        _all.Append(piece);
        _written = _all.ToString();
    }

    /// <summary>Adds audio to the piece being said, and passes it on to whatever writes its words as it grows.</summary>
    private void AddToPiece(ReadOnlySpan<byte> pcm)
    {
        _piece.AddRange(pcm);
        _growing?.Writer.TryWrite(pcm.ToArray());
    }

    /// <summary>Starts writing the words of a new piece as it grows, when the session was asked to.</summary>
    private void StartGrowing()
    {
        if (GrowingEverySeconds <= 0 && OpenHearing is null) return;
        StopGrowing();

        var audio = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        var stop = new CancellationTokenSource();
        _growing = audio;
        _growingStop = stop;
        var piece = Interlocked.Increment(ref _growingPiece);

        // OFF THE CAPTURE LOOP: a microphone that waits for the ears drops audio.
        _ = Task.Run(() => GrowAsync(piece, audio.Reader, stop));
    }

    /// <summary>Stops the words of the piece as it grew; anything of theirs still on its way is not shown.</summary>
    private void StopGrowing()
    {
        if (_growing is null) return;

        Interlocked.Increment(ref _growingPiece);
        _growing.Writer.TryComplete();
        _growing = null;

        try { _growingStop?.Cancel(); }
        catch (ObjectDisposedException) { /* that piece's words had already stopped */ }
        _growingStop = null;
    }

    /// <summary>Writes the words of one piece as it grows, until it ends: the live ears if there are any, else reading it again.</summary>
    private async Task GrowAsync(int piece, ChannelReader<byte[]> audio, CancellationTokenSource stop)
    {
        var ct = stop.Token;
        try
        {
            // THE LIVE EARS FIRST, where there are some for this language: words as they come, for less work.
            if (OpenHearing is { } open && !_noLiveEars)
            {
                IHearingStream? hearing = null;
                try { hearing = await open(ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    VoiceTrace.Write($"session: the live ears could not open: {ex.Message}");
                }

                if (hearing is not null)
                {
                    try
                    {
                        Source("the live ears");
                        await HearLiveAsync(piece, audio, hearing, ct).ConfigureAwait(false);
                    }
                    finally
                    {
                        await hearing.DisposeAsync().ConfigureAwait(false);
                    }
                    return;
                }

                _noLiveEars = true;
            }

            if (GrowingEverySeconds > 0)
            {
                Source($"reading the piece again every {GrowingEverySeconds:0.#} s");
                await ReadGrowingAsync(piece, audio, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // The piece ended.
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // THE WORDS AS THEY COME ARE A VIEW, NOT THE RECORD: the piece is still written down when it ends.
            VoiceTrace.Write($"session: the words as they come stopped for this piece: {ex.Message}");
        }
        finally
        {
            stop.Dispose();
        }
    }

    /// <summary>Feeds the live ears half a second at a time and shows what they have written.</summary>
    private async Task HearLiveAsync(int piece, ChannelReader<byte[]> audio, IHearingStream hearing, CancellationToken ct)
    {
        var batch = new List<byte>(LiveBatchBytes * 2);
        while (await audio.WaitToReadAsync(ct).ConfigureAwait(false))
        {
            while (audio.TryRead(out var block)) batch.AddRange(block);
            if (batch.Count < LiveBatchBytes) continue;

            var words = await hearing.HearAsync(batch.ToArray(), ct).ConfigureAwait(false);
            batch.Clear();
            Report(piece, words);
        }
    }

    /// <summary>Reads the piece so far again each time it has grown by <see cref="GrowingEverySeconds"/>, one reading at a time.</summary>
    /// <remarks>
    /// ONE AT A TIME, BY CONSTRUCTION: the next reading is not started until this one is back, and what was
    /// said meanwhile is simply in it. On a slow phone the readings come further apart; nothing queues up.
    /// </remarks>
    private async Task ReadGrowingAsync(int piece, ChannelReader<byte[]> audio, CancellationToken ct)
    {
        var every = (int)(GrowingEverySeconds * SampleRate) * BytesPerSample;
        var heard = new List<byte>();
        var readUpTo = 0;
        while (await audio.WaitToReadAsync(ct).ConfigureAwait(false))
        {
            while (audio.TryRead(out var block)) heard.AddRange(block);
            if (heard.Count - readUpTo < every) continue;

            readUpTo = heard.Count;

            // SKIPPED, NOT QUEUED, while the piece's own reading is out (_reading).
            if (!_reading.Wait(0)) continue;
            try
            {
                var clip = heard.ToArray();
                SpeechGain.Normalise(clip);

                // NOT CANCELLED ONCE SENT: the piece's own reading waits for this to come back (_reading).
                var result = await _transcriber.TranscribeAsync(clip, CancellationToken.None, _language).ConfigureAwait(false);
                Report(piece, (result?.Text ?? string.Empty).Trim());
            }
            finally
            {
                _reading.Release();
            }

            ct.ThrowIfCancellationRequested();
        }
    }

    /// <summary>Shows the words of the piece as it grows - unless that piece has ended since.</summary>
    private void Report(int piece, string words)
    {
        if (string.IsNullOrWhiteSpace(words) || piece != Volatile.Read(ref _growingPiece)) return;

        var written = _written;
        var all = written.Length == 0 ? words
                : written[^1] is ' ' or '\n' ? written + words
                : written + " " + words;
        Growing?.Invoke(this, new SpokenPiece(words, all, 0));
    }

    /// <summary>Says where the words as they come are coming from, once each time it changes.</summary>
    private void Source(string from)
    {
        if (string.Equals(GrowingFrom, from, StringComparison.Ordinal)) return;
        GrowingFrom = from;
        VoiceTrace.Write($"session: the words as they come are from {from}");
    }

    private static double Rms(ReadOnlySpan<byte> pcm16)
    {
        var count = pcm16.Length / BytesPerSample;
        if (count == 0) return 0;

        double sum = 0;
        for (var i = 0; i < count; i++)
        {
            double v = (short)(pcm16[i * 2] | (pcm16[i * 2 + 1] << 8));
            sum += v * v;
        }
        return Math.Sqrt(sum / count) / 32768.0;
    }

    /// <inheritdoc />
    /// <remarks>
    /// THE AUDIO GOES HERE AND NOWHERE ELSE. It was held for the length of the
    /// session so the closing pass could read it; the session is over, so it is
    /// dropped. That is the whole of what "nothing is kept" means.
    /// </remarks>
    public ValueTask DisposeAsync()
    {
        _disposed = true;
        StopGrowing();
        _session.Clear();
        _piece.Clear();
        _quiet.Clear();
        return ValueTask.CompletedTask;
    }
}
