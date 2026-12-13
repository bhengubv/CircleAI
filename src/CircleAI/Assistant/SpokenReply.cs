// SpokenReply.cs
//
// Speaks an answer one sentence at a time, as it is still being written.
//
// THE GAP THIS CLOSES WAS MEASURED, NOT IMAGINED. On 2026-09-09 a Redmi 12 took
// 4,4 s to think and then 11,8 s to synthesise a 175-character reply as ONE
// block before a single sound played; a P30 the same day took 21,7 s to think
// and then started with a four-character chunk. Nothing was heard until the
// whole answer existed and the whole of it had been rendered. The owner's words
// for it: "big gaps between speech input and Circle AI response — we need
// shorter gaps."
//
// The answer arrives as fragments, and sentences are natural units of speech.
// So fragments are buffered, each sentence is handed on the moment its end is
// seen, and the voice works through them in order while the model goes on
// producing the next one. The first sentence is heard after ITS OWN cost, not
// after the paragraph's.
//
// TWO STAGES WHEN THE HOST CAN MANAGE IT. With a single "say" per sentence,
// sentence two cannot start rendering until sentence one has finished playing,
// which on a phone that renders slower than real time is a gap between every
// sentence. Given a render step and a play step separately, rendering runs one
// sentence ahead of playback, bounded so a long answer does not render itself
// to the end while the first sentence is still being heard.
//
// IN CONTRACTS BECAUSE THE ONLY HARD PART IS PURE TEXT. Deciding where a
// sentence ends inside a stream that is still growing is the whole difficulty,
// and it has to be testable - "3.5 percent" must not be cut at the dot, "Yes."
// must be spoken without waiting for more, and whatever is left when the model
// stops must still be said.

using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace CircleAI.Assistant;

/// <summary>What saying a whole passage came to.</summary>
/// <param name="Sentences">How many sentences the passage was cut into.</param>
/// <param name="Heard">How many of them were rendered and played to the end.</param>
/// <param name="AudioBytes">The audio that was played, in bytes.</param>
/// <param name="FirstWords">How long after the start the first sentence began to play; null when none did.</param>
/// <param name="Took">How long the whole passage took, to the end of its last sentence.</param>
/// <param name="PlayFailure">Why playback stopped, when it failed; nothing more is played after it.</param>
/// <param name="Refused">
/// Why the voice stopped, when a sentence was refused rather than merely left out: no sentence after it
/// was asked for, and what had already been made was still said.
/// </param>
public sealed record SpokenPassage(
    int Sentences, int Heard, long AudioBytes, TimeSpan? FirstWords, TimeSpan Took, Exception? PlayFailure,
    Exception? Refused = null);

/// <summary>Turns a streamed reply into speech, sentence by sentence, in order.</summary>
public sealed class SpokenReply : IAsyncDisposable
{
    private readonly CancellationToken _ct;
    private readonly Channel<string> _sentences = Channel.CreateUnbounded<string>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
    private readonly StringBuilder _pending = new();
    private readonly StringBuilder _incoming = new();
    private readonly Task _speaking;
    private readonly TaskCompletionSource _started =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _completed;
    private int _nextPiece;
    private string? _leaving;      // what ends the block being left out, while one is
    private bool _leftOutCode;
    private bool _leftOutCall;

    /// <summary>One stage: each sentence is rendered and played by one call.</summary>
    /// <param name="say">Speaks one sentence and returns when it has been said.</param>
    /// <param name="ct">Ends the whole reply — the sentence being spoken and every one queued.</param>
    public SpokenReply(Func<string, CancellationToken, Task> say, CancellationToken ct = default)
    {
        _ct = ct;
        _speaking = Task.Run(() => SayEachAsync(say), CancellationToken.None);
    }

    /// <summary>
    /// Two stages: sentences are rendered one ahead of the one being played.
    /// </summary>
    /// <param name="render">Renders one sentence, or returns null if it could not.</param>
    /// <param name="play">Plays one rendered sentence to the end.</param>
    /// <param name="ct">Ends the whole reply.</param>
    /// <param name="lookAhead">
    /// How many rendered sentences may wait to be played. One is enough to hide
    /// the render of the next behind the playback of this; more only spends
    /// work on sentences that will be thrown away if the person interrupts.
    /// </param>
    public SpokenReply(
        Func<string, CancellationToken, Task<string?>> render,
        Func<string, CancellationToken, Task> play,
        CancellationToken ct = default,
        int lookAhead = 1)
    {
        _ct = ct;
        _speaking = Task.Run(() => RenderAheadAsync(render, play, Math.Max(1, lookAhead)), CancellationToken.None);
    }

    /// <summary>
    /// Two stages over audio held in memory: a host whose voice hands back samples rather than a file.
    /// </summary>
    /// <param name="render">Renders one sentence, or returns null if it could not.</param>
    /// <param name="play">Plays one rendered sentence to the end.</param>
    /// <param name="ct">Ends the whole reply.</param>
    /// <param name="lookAhead">How many rendered sentences may wait to be played.</param>
    public SpokenReply(
        Func<string, CancellationToken, Task<byte[]?>> render,
        Func<byte[], CancellationToken, Task> play,
        CancellationToken ct = default,
        int lookAhead = 1)
    {
        _ct = ct;
        _speaking = Task.Run(() => RenderAheadAsync(render, play, Math.Max(1, lookAhead)), CancellationToken.None);
    }

    /// <summary>How many words the first piece may wait for; 0 waits for the first whole sentence.</summary>
    /// <remarks>
    /// THE FIRST SOUND WAITED FOR A WHOLE SENTENCE TO BE WRITTEN AND THEN RENDERED. Measured on the
    /// P30 on 2026-11-06: 3 s to write it and 8,8 s to render it, nearly twelve seconds of silence
    /// for words that could have started after the first four. A sentence is the safe unit to
    /// clean and speak, not the unit a person is waiting for, so the opening is cut short: at the
    /// first clause if one comes, else after this many words. Every piece after it is a sentence.
    /// </remarks>
    public int FirstWords { get; init; }

    /// <summary>The most words a piece after the first may wait for; 0 waits for the end of the sentence.</summary>
    /// <remarks>
    /// A LONG SENTENCE AFTER A SHORT OPENING IS A HOLE IN THE MIDDLE OF THE ANSWER. The opening is
    /// over in a second, and then nothing can be said until the sentence is written and rendered:
    /// measured on the P30 on 2026-11-06, two and a half seconds of silence after the first four
    /// words. Cut here, the voice works on what has been written while the brain writes the rest.
    /// </remarks>
    public int NextWords { get; init; }

    /// <summary>Completes when the first sentence actually starts being spoken.</summary>
    /// <remarks>
    /// THE SIGNAL BARGE-IN WAS MISSING. A watcher armed when this object is
    /// CREATED is armed through the whole think gap - measured at 5 to 13
    /// seconds on 2026-09-09 - during which there is nothing to interrupt, and
    /// it cancelled replies before they were ever spoken. Waiting on this means
    /// the microphone only opens once there is sound to talk over.
    /// <para>
    /// Never completes if nothing is ever spoken, which is correct: a reply that
    /// produced no audio cannot be interrupted.
    /// </para>
    /// </remarks>
    public Task Started => _started.Task;

    /// <summary>How many sentences have been handed on so far.</summary>
    public int Queued { get; private set; }

    /// <summary>How many sentences have finished rendering (two-stage only).</summary>
    public int Rendered { get; private set; }

    /// <summary>How many sentences have been played to the end.</summary>
    public int Spoken { get; private set; }

    /// <summary>Adds the next fragment of the reply as it arrives.</summary>
    public void Push(string? fragment)
    {
        if (string.IsNullOrEmpty(fragment) || _completed) return;
        _incoming.Append(fragment);
        TakeSayable(final: false);
        foreach (var sentence in TakeComplete(_pending)) Enqueue(sentence);

        // THE PIECES GROW, half as long again each time, up to NextWords: the first is short so it
        // starts soon, and each after it has the one before it to be written and rendered behind.
        var words = _nextPiece > 0 ? _nextPiece : Queued == 0 ? FirstWords : NextWords;
        while (words > 0 && TakeOpening(_pending, words) is { } piece)
        {
            Enqueue(piece);
            words = _nextPiece = Math.Min(NextWords, Math.Max(words + 1, words * 3 / 2));
        }
    }

    /// <summary>
    /// The reply is finished: speak whatever is left, then wait for the last word.
    /// </summary>
    public Task CompleteAsync()
    {
        if (!_completed)
        {
            _completed = true;
            TakeSayable(final: true);
            var rest = _pending.ToString().Trim();
            _pending.Clear();
            if (rest.Length > 0) Enqueue(rest);
            if (_leftOutCode) Enqueue(AssistantPersona.CodeLeftOut);
            else if (_leftOutCall && Queued == 0) Enqueue(AssistantPersona.CannotDoThatYet);
            _sentences.Writer.TryComplete();
        }
        return _speaking;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Completing rather than abandoning: a turn that threw half-way still has
    /// sentences in flight, and the honest ending is to finish saying what was
    /// already decided, unless the token has said otherwise.
    /// </remarks>
    public async ValueTask DisposeAsync()
    {
        try { await CompleteAsync().ConfigureAwait(false); }
        catch { /* the turn is over either way */ }
    }

    /// <summary>
    /// Says a passage that is already whole - a translation, a greeting - one sentence at a time,
    /// each rendered while the one before it plays.
    /// </summary>
    /// <param name="text">The passage, cut where <see cref="CircleAI.Voice.SentenceSplitter"/> cuts it.</param>
    /// <param name="render">
    /// Renders one sentence, or returns null if it could not; that sentence is left out. A render that
    /// THROWS has been refused, and no sentence after it is asked for (<see cref="SpokenPassage.Refused"/>).
    /// </param>
    /// <param name="play">Plays one rendered sentence to the end. A failure stops the passage there.</param>
    /// <param name="ct">Ends the passage; thrown once it has stopped.</param>
    /// <returns>How many sentences there were, how many were heard, and how long the first words took.</returns>
    /// <remarks>
    /// A WHOLE PASSAGE WAS RENDERED WHOLE BEFORE A SOUND PLAYED. Measured on the P30 on 2026-12-12:
    /// the Translate screen's last translation, 138 characters of Japanese, was asked of the
    /// service's voice in one call (LinkedVoiceHost) and took it 48,0 s to render - five sentences,
    /// the first of them ready after 9,4 s - so the person it was for heard nothing for 48 seconds.
    /// By then they had opened Transcribe, and the phone said 23 seconds of Japanese into a meeting
    /// being written down. Said a sentence at a time, the first is heard after its own render, the
    /// rest render while it plays, and the passage ends sooner as well as starting sooner.
    /// <para>
    /// CUT WHERE THE VOICE CUTS IT. SentenceSplitter is how the service's own voice splits a passage
    /// (PhrasedTtsEngine), and it knows every script this product speaks: Japanese ends a sentence
    /// with 。 and puts no space after it, which the boundary in <see cref="TakeComplete"/> - written
    /// for a model that is still typing - does not look for.
    /// </para>
    /// <para>
    /// WHOLE SENTENCES GO STRAIGHT IN. A streamed reply is cleaned on its way in, code and tool calls
    /// left out with a line in the persona's words to say so, because a model wrote it; a passage
    /// somebody asked to hear is said as it was given.
    /// </para>
    /// <para>
    /// A REFUSAL ENDS THE ASKING, NOT THE SOUND (2026-12-13). A sentence the voice could not make says
    /// nothing about the next, so it is left out and the next is tried. A sentence REFUSED - held at the
    /// device lock and never let through - says the next will be refused too, so nothing after it is
    /// asked for: one refusal per passage, not one per sentence, each with its own wait for a lock that
    /// was not passed. What was made before it is still said, and the caller gets the reason to show.
    /// </para>
    /// </remarks>
    public static async Task<SpokenPassage> SayWholeAsync(
        string text,
        Func<string, CancellationToken, Task<byte[]?>> render,
        Func<byte[], CancellationToken, Task> play,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(render);
        ArgumentNullException.ThrowIfNull(play);

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var sentences = global::CircleAI.Voice.SentenceSplitter.Split(text);
        if (sentences.Count == 0) return new SpokenPassage(0, 0, 0, null, clock.Elapsed, null);

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        TimeSpan? first = null;
        var heard = 0;
        var bytes = 0L;
        Exception? failed = null;
        Exception? refused = null;

        // ONE RENDERER, IN ORDER, so the sentences after a refusal see it here and are not asked for.
        Func<string, CancellationToken, Task<byte[]?>> asked = async (sentence, tok) =>
        {
            if (refused is not null) return null;
            try
            {
                return await render(sentence, tok).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                refused = ex;
                return null;
            }
        };

        await using (var reply = new SpokenReply(asked, async (pcm, tok) =>
        {
            // NOT ONCE IT HAS BEEN STOPPED. A sentence already rendered is handed over without the
            // channel looking at the token again, so it is looked at here, before a sound is made.
            tok.ThrowIfCancellationRequested();

            first ??= clock.Elapsed;
            try
            {
                await play(pcm, tok).ConfigureAwait(false);
                heard++;
                bytes += pcm.Length;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A SENTENCE THAT WOULD NOT RENDER IS LEFT OUT; A PLAYER THAT FAILS STOPS THE PASSAGE.
                // The voice failing on one sentence says nothing about the next, but an audio track
                // that would not play this one will not play the next either - and the caller has
                // to be able to say why it went quiet.
                failed = ex;
                await stop.CancelAsync().ConfigureAwait(false);
            }
        }, stop.Token))
        {
            foreach (var sentence in sentences) reply.Enqueue(sentence.Text);
            await reply.CompleteAsync().ConfigureAwait(false);
        }

        ct.ThrowIfCancellationRequested();
        return new SpokenPassage(sentences.Count, heard, bytes, first, clock.Elapsed, failed, refused);
    }

    // WHAT CANNOT BE SAID NEVER REACHES A VOICE. Code and a tool's call are written to be read by
    // something else, and said aloud they are a run of symbols. The markers can arrive in pieces, so what
    // could still turn out to be one waits here for the next fragment.
    private static readonly (string Open, string Close)[] Unsayable = [("```", "```"), ("<tool_call>", "</tool_call>")];

    private void TakeSayable(bool final)
    {
        while (_incoming.Length > 0)
        {
            var text = _incoming.ToString();
            if (_leaving is { } close)
            {
                var end = text.IndexOf(close, StringComparison.Ordinal);
                if (end < 0)
                {
                    _incoming.Remove(0, text.Length - (final ? 0 : Math.Min(text.Length, close.Length - 1)));
                    return;
                }
                _incoming.Remove(0, end + close.Length);
                _leaving = null;
                continue;
            }

            var at = -1;
            var marker = default((string Open, string Close));
            foreach (var block in Unsayable)
            {
                var found = text.IndexOf(block.Open, StringComparison.Ordinal);
                if (found >= 0 && (at < 0 || found < at)) (at, marker) = (found, block);
            }
            if (at >= 0)
            {
                _pending.Append(text, 0, at);
                _incoming.Remove(0, at + marker.Open.Length);
                _leaving = marker.Close;
                if (marker.Open[0] == '`') _leftOutCode = true;
                else _leftOutCall = true;
                continue;
            }

            var keep = final ? 0 : MarkerBeginning(text);
            _pending.Append(text, 0, text.Length - keep);
            _incoming.Remove(0, text.Length - keep);
            return;
        }
    }

    // How much of the end of the text could be the beginning of a marker.
    private static int MarkerBeginning(string text)
    {
        foreach (var (open, _) in Unsayable)
        {
            for (var length = Math.Min(open.Length - 1, text.Length); length > 0; length--)
                if (text.AsSpan(text.Length - length).SequenceEqual(open.AsSpan(0, length))) return length;
        }
        return 0;
    }

    private void Enqueue(string sentence)
    {
        Queued++;
        _sentences.Writer.TryWrite(sentence);
    }

    private async Task SayEachAsync(Func<string, CancellationToken, Task> say)
    {
        try
        {
            await foreach (var sentence in _sentences.Reader.ReadAllAsync(_ct).ConfigureAwait(false))
            {
                _started.TrySetResult();
                try { await say(sentence, _ct).ConfigureAwait(false); Spoken++; }
                catch (OperationCanceledException) { break; }
                catch
                {
                    // ONE SENTENCE FAILING MUST NOT SILENCE THE REST. A voice that
                    // could not say a name should still say the sentence after it.
                }
            }
        }
        catch (OperationCanceledException) { /* asked to stop */ }
    }

    private async Task RenderAheadAsync<T>(
        Func<string, CancellationToken, Task<T?>> render,
        Func<T, CancellationToken, Task> play,
        int lookAhead) where T : class
    {
        // Bounded, so rendering cannot run away from playback: a channel that
        // is full makes the renderer wait for the player to take one.
        var rendered = Channel.CreateBounded<T>(new BoundedChannelOptions(lookAhead)
        {
            SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.Wait,
        });

        var renderer = Task.Run(async () =>
        {
            try
            {
                await foreach (var sentence in _sentences.Reader.ReadAllAsync(_ct).ConfigureAwait(false))
                {
                    T? item;
                    try { item = await render(sentence, _ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                    catch { continue; }   // could not render this one; the next may be fine

                    if (item is null) continue;
                    Rendered++;
                    await rendered.Writer.WriteAsync(item, _ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { /* asked to stop */ }
            finally { rendered.Writer.TryComplete(); }
        }, CancellationToken.None);

        try
        {
            await foreach (var item in rendered.Reader.ReadAllAsync(_ct).ConfigureAwait(false))
            {
                _started.TrySetResult();
                try { await play(item, _ct).ConfigureAwait(false); Spoken++; }
                catch (OperationCanceledException) { break; }
                catch { /* one bad file must not silence the rest */ }
            }
        }
        catch (OperationCanceledException) { /* asked to stop */ }

        try { await renderer.ConfigureAwait(false); } catch { }
    }

    /// <summary>
    /// Removes and returns every complete sentence at the front of the buffer,
    /// leaving whatever cannot yet be called finished.
    /// </summary>
    /// <remarks>
    /// A sentence ends at <c>. ! ? …</c> or a line break, but only when the next
    /// thing is whitespace or the buffer ends AFTER whitespace — a dot followed by
    /// a digit is "3.5", a dot at the very end of the buffer may be the model
    /// pausing mid-number, and neither is a place to start speaking.
    /// <para>
    /// The exception is a line break: a model that has moved to a new line has
    /// finished the old one, whatever it ended with.
    /// </para>
    /// </remarks>
    public static IReadOnlyList<string> TakeComplete(StringBuilder buffer)
    {
        var text = buffer.ToString();
        var found = new List<string>();
        var start = 0;

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            var boundary =
                c == '\n'
                || ((c == '.' || c == '!' || c == '?' || c == '…')
                    && i + 1 < text.Length
                    && char.IsWhiteSpace(text[i + 1]));

            if (!boundary) continue;

            // Swallow a run of closing punctuation ("?!", "...") and quotes.
            var end = i + 1;
            while (end < text.Length && (text[end] is '.' or '!' or '?' or '…' or '"' or '\'' or ')'))
                end++;

            var sentence = text[start..end].Trim();
            if (sentence.Length > 0) found.Add(sentence);
            start = end;
        }

        if (start > 0)
        {
            var rest = text[start..];
            buffer.Clear();
            buffer.Append(rest);
        }

        return found;
    }

    // THE SHORTEST OPENING THAT IS A WORD AND NOT A LETTER: on its own the voice read "A" as the letter,
    // and "The" cut from what it leads to has nowhere to go.
    private const int LeastOpening = 5;

    /// <summary>
    /// Removes and returns the opening of a reply that has not finished its first sentence yet:
    /// up to the first clause, or the first <paramref name="words"/> whole words. Null while there
    /// is neither.
    /// </summary>
    /// <remarks>
    /// A WORD IS WHOLE WHEN WHITESPACE FOLLOWS IT, because the last word in a growing buffer may
    /// still be growing. A clause ends at a comma, colon or semicolon with whitespace after it, so
    /// "3,5" and "12:30" are left alone, and only after two words, so that "Yes," is not a
    /// sentence on its own while the next piece is still being rendered.
    /// </remarks>
    public static string? TakeOpening(StringBuilder buffer, int words)
    {
        var text = buffer.ToString();
        var counted = 0;
        for (var i = 1; i < text.Length; i++)
        {
            if (!char.IsWhiteSpace(text[i]) || char.IsWhiteSpace(text[i - 1])) continue;
            counted++;
            var clause = text[i - 1] is ',' or ':' or ';' && counted >= 2;
            if (!clause && (counted < words || i < LeastOpening)) continue;

            var opening = text[..i].Trim();
            buffer.Clear();
            buffer.Append(text.AsSpan(i));
            return opening;
        }
        return null;
    }
}
