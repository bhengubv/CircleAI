// SentenceStop.cs
//
// AN ANSWER ENDS ON A SENTENCE IT HAS FINISHED, BEFORE ITS END - NOT WHEREVER ITS END FINDS IT (2026-12-13).
//
// An answer somebody waits for has an end (BrainJob.Until), and one that met it was stopped mid-word, the guard dropping the
// unfinished sentence afterwards. On StarDust on 2026-12-13 a search's answer was sized to its time at 4.0 s a token written,
// with a quarter of that time to spare; the watch warmed, wrote 5.2 s a token, and was stopped at its end one word short of
// its second sentence. The person got the first sentence, and every word written after it was time spent on nothing, the
// watch heating as it wrote them. A bigger allowance does not fix that for good: heat slowed the writing by 29% that day and
// by 75% the day before. Deciding at every sentence the answer finishes whether the next can be finished in the time left,
// at the speed the answer is being written now, does - when it cannot, the answer ends there, before its end, on the words
// it would have been cut back to anyway.

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace CircleAI.Inference;

/// <summary>
/// Whether an answer ends at a sentence it has just finished: when the next - as long as its sentences have been, at the speed
/// it is being written now - would not be finished by the answer's end.
/// </summary>
/// <remarks>Times are <see cref="Stopwatch"/> readings. One answer, written on one thread.</remarks>
internal sealed class SentenceStop
{
    /// <summary>The fewest tokens the next sentence is taken to need: "Yes." is a sentence, and the one after it seldom as short.</summary>
    internal const int NextAtLeast = 8;

    /// <summary>
    /// How much longer than the answer's sentences have taken the next is allowed: a watch writes slower as it warms (StarDust,
    /// 2026-12-13: 4.0 s a token, then 5.2), and the next sentence is seldom the average's length.
    /// </summary>
    internal const double Allowance = 1.25;

    /// <summary>
    /// The tokens the speed now is read over: few enough to follow a watch warming, enough to even out a draft the trunk took
    /// whole. Until the answer has written this many, what was written before it tells the time, when anything was.
    /// </summary>
    internal const int Recent = 8;

    // What ends a sentence when a space follows it: the full stop, "!" and "?", and their kin in other scripts. Not the
    // ellipsis, which goes on as often as it ends.
    private const string Stops = ".!?؟۔।॥።";

    // What ends a sentence with no space after it: Chinese and Japanese write the next one straight on.
    private const string FullWidthStops = "。！？｡";

    // What may close a sentence after its stop: a quote, a bracket, an emphasis.
    private const string Closers = "\"'”’)]}»›*_」』）】〉》";

    // What opens a quote or an aside, and what shuts each, pair by pair: a sentence inside one is the quote's, not the answer's.
    // The straight double quote shuts itself. Not the single quote, an apostrophe as often as a quote ("don't", "the lions'
    // den"), and not the guillemets, which open one way in French and the other in German.
    private const string Opens = "\"“([{「『（【〈《";
    private const string Shuts = "\"”)]}」』）】〉》";

    private const double Year = 365 * 86400.0;

    // Words a full stop ends that a sentence does not: a title before a name.
    private static readonly HashSet<string> Titles = new(StringComparer.OrdinalIgnoreCase) { "mr", "mrs", "ms", "dr", "prof", "st", "sr", "jr", "vs" };

    private readonly long _endsAt;
    private readonly double _remembered;          // seconds a token, as written before this answer; 0 when nothing was
    private readonly List<long> _written = [];    // when each of the answer's tokens was written
    private int _from;                            // the token the sentence being written began with
    private int _sentences;
    private int _sentenceTokens;

    /// <param name="endsAt">When the answer has to have ended, as a <see cref="Stopwatch"/> reading.</param>
    /// <param name="remembered">How long a token took to write before this answer began; null when nothing measured it.</param>
    internal SentenceStop(long endsAt, TimeSpan? remembered)
    {
        _endsAt = endsAt;
        _remembered = remembered is { Ticks: > 0 } cost ? cost.TotalSeconds : 0;
    }

    /// <summary>A stop for an answer that has to have ended by <paramref name="by"/>, on this process's clock; null when it has no end.</summary>
    internal static SentenceStop? For(DateTimeOffset? by, TimeSpan? remembered)
    {
        if (by is not { } end) return null;
        var left = Math.Clamp((end - DateTimeOffset.UtcNow).TotalSeconds, -Year, Year);   // an end of "never" is a year away
        return new SentenceStop(Stopwatch.GetTimestamp() + (long)(left * Stopwatch.Frequency), remembered);
    }

    /// <summary>
    /// A token of the answer - not of a thought, not of a tool call - written at <paramref name="now"/>, its text beginning with
    /// <paramref name="piece"/>, after <paramref name="answer"/>. Returns why the answer ends before it; null when it goes on.
    /// </summary>
    internal string? Next(StringBuilder answer, ReadOnlySpan<byte> piece, long now)
    {
        _written.Add(now);
        if (!EndsASentence(answer, piece)) return null;

        // THE SENTENCE JUST FINISHED: the tokens since the last one ended - not this one, which begins the next.
        var finished = _written.Count - 1 - _from;
        _from = _written.Count - 1;
        if (finished <= 0) return null;
        _sentences++;
        _sentenceTokens += finished;

        var pace = Pace();
        if (pace <= 0) return null;   // nothing to tell the time by: the answer's end decides, as it did
        var next = Math.Max(NextAtLeast, (int)Math.Ceiling((double)_sentenceTokens / _sentences));
        var needs = next * pace * Allowance;
        var left = (double)(_endsAt - now) / Stopwatch.Frequency;
        if (left >= needs) return null;

        return string.Create(CultureInfo.InvariantCulture,
            $"the answer ends on the sentence it has finished, {Math.Max(0, left):F0} s before its end: a next one of about {next} tokens at {pace * 1000:F0} ms each needs {needs:F0} s ({_sentences} sentence(s), {_written.Count - 1} tokens written)");
    }

    // The speed the answer is being written at now, in seconds a token: the slower of all of it and its last few tokens - a
    // watch warming writes slower now than on average, and a draft taken whole is quicker now than on average. Until the answer
    // has written a few tokens of its own, how fast this brain wrote before it, when that is known.
    private double Pace()
    {
        var n = _written.Count;
        if (n - 1 < Recent && _remembered > 0) return _remembered;
        if (n < 2) return 0;
        var all = (double)(_written[n - 1] - _written[0]) / (n - 1);
        var w = Math.Min(Recent, n - 1);
        var recent = (double)(_written[n - 1] - _written[n - 1 - w]) / w;
        var measured = Math.Max(all, recent) / Stopwatch.Frequency;
        return measured > 0 ? measured : _remembered;
    }

    /// <summary>
    /// Whether <paramref name="answer"/> ends a sentence, given the text that comes next: a stop and then a space, as the answer
    /// guard reads a whole sentence - not the point in "3.5", the "2." of a list, the dots of "...", an initial or a title - or a
    /// Chinese or Japanese stop, which needs no space after it. A quote, a bracket or an emphasis may close it first; and in a
    /// script with capitals the next word starts with one, so a question quoted in the middle of a sentence is not its end.
    /// Never inside a quote or a bracket still open: a sentence of a quote is not one of the answer.
    /// </summary>
    /// <remarks>
    /// THE QUOTED QUESTION IS STARDUST'S OWN (2026-12-13): "...a topic titled "Do Lions Actually Purr?" but no definitive
    /// confirmation..." - a stop, a closing quote and a space, in the middle of the sentence the person was given.
    /// <para>
    /// SO IS THE OPEN ONE (StarDust, the 3.9.3 check, 2026-12-13): the answer had written ...a blog post titled "Do Lions
    /// Actually Purr? - its quote still open - and a word with a capital came next, the title going on. That was taken for the
    /// end of a sentence, and the person was given the answer to there: its quote never closed, the question never answered.
    /// </para>
    /// </remarks>
    internal static bool EndsASentence(StringBuilder answer, ReadOnlySpan<byte> next)
    {
        ArgumentNullException.ThrowIfNull(answer);
        if (Rune.DecodeFromUtf8(next, out var first, out _) != OperationStatus.Done) return false;

        var i = answer.Length - 1;
        while (i >= 0 && Closers.Contains(answer[i])) i--;
        if (i < 0) return false;
        var stop = answer[i];

        if (FullWidthStops.Contains(stop)) return (!first.IsBmp || !Closers.Contains((char)first.Value)) && !InsideAQuote(answer);
        if (!Rune.IsWhiteSpace(first) || !Stops.Contains(stop)) return false;
        if (stop == '.' && !EndsAWord(answer, i)) return false;
        return BeginsOne(next) && !InsideAQuote(answer);
    }

    /// <summary>
    /// What is still open at the end of <paramref name="text"/>'s last paragraph - a quote, a bracket - as the characters that
    /// would shut it, innermost first; empty when nothing is.
    /// </summary>
    /// <remarks>
    /// A paragraph shuts what it opened: a stray quote - the inches of 6" - holds its own paragraph open, never the rest of the
    /// answer. A closer with nothing open for it ("1)", ":)") shuts nothing; one that shuts an outer quote shuts what was opened
    /// inside it too.
    /// </remarks>
    internal static string StillOpen(ReadOnlySpan<char> text)
    {
        var open = new List<char>();
        foreach (var c in text[(text.LastIndexOf('\n') + 1)..])
        {
            var shut = Shuts.IndexOf(c);
            var at = shut < 0 ? -1 : open.LastIndexOf(Opens[shut]);
            if (at >= 0) open.RemoveRange(at, open.Count - at);
            else if (Opens.Contains(c)) open.Add(c);
        }

        var closing = new StringBuilder(open.Count);
        for (var i = open.Count - 1; i >= 0; i--) closing.Append(Shuts[Opens.IndexOf(open[i])]);
        return closing.ToString();
    }

    // Whether the answer's last paragraph has a quote or a bracket still open.
    private static bool InsideAQuote(StringBuilder answer) => StillOpen(answer.ToString()).Length > 0;

    // Whether the text after a stop and its space begins a sentence: a word that is not in small letters - a capital, a digit,
    // a script without capitals - or a new line. Only a space says nothing, and the answer goes on.
    private static bool BeginsOne(ReadOnlySpan<byte> next)
    {
        var text = Encoding.UTF8.GetString(next);
        foreach (var c in text)
            if (!char.IsWhiteSpace(c)) return !char.IsLower(c);
        return text.Contains('\n');
    }

    // Whether the full stop at `at` ends a sentence's last word, rather than a number, an initial or a title.
    private static bool EndsAWord(StringBuilder answer, int at)
    {
        if (at == 0) return false;
        var before = answer[at - 1];
        if (char.IsDigit(before) || before == '.') return false;   // the "2." of a list; the dots of "..."
        if (!char.IsLetter(before)) return true;                    // "(as above)." - a bracket, a quote, a percentage
        var start = at - 1;
        while (start > 0 && char.IsLetter(answer[start - 1])) start--;
        var length = at - start;
        if (length == 1) return false;                              // an initial: "J. Smith", "e.g.", "U.S."
        return !Titles.Contains(answer.ToString(start, length));
    }
}
