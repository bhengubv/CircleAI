// SearchTerms.cs
//
// The words in a question that are worth searching for.
//
// ONE OWNER FOR A LIST THAT WAS ABOUT TO HAVE TWO. The skill store learned, on
// a P30, that OR-matching every word of a question against a corpus turns "no
// match" into "junk match": "Name three colours" hit 1,082 of 1,378 skills
// because "name" is everywhere, and the phone was handed web-design skills for
// a question about colours. It grew a private stopword list to stop that.
//
// Then the SAME failure turned up in the memory store, from the other side:
// a lone fact - "Never deploy with -t:Install..." - was offered for "What is
// the capital of France" and "What is 12 times 8", because its text shares the
// words "the" and "time(s)" with them, and the atom store's term splitter
// filtered nothing shorter than two letters. Measured 2026-09-14; the answer
// rambled and the user reported accuracy as very low.
//
// Two stores, one problem, one list. It lives here, in the assembly both
// already reference, rather than being copied - a copied stopword list is a
// second owner that drifts, which is the exact defect this codebase keeps
// finding. It does not do linguistics: it exists to stop a common word
// standing in for a match, and dropping a genuine word costs one term of an OR.

namespace CircleAI.Core;

/// <summary>Turning a question into the terms worth matching on.</summary>
public static class SearchTerms
{
    /// <summary>
    /// English function words that carry no subject and must not stand in for a
    /// match.
    /// </summary>
    /// <remarks>
    /// SMALL AND ENGLISH-ONLY ON PURPOSE. A query made only of these matches
    /// nothing, deliberately - the caller's no-match path is better than a match
    /// on "do you". It is not a linguistics project; it is the words that were
    /// actually seen causing spurious matches on a phone, plus their obvious
    /// neighbours.
    /// <para>
    /// "QUESTION" AND "HELP" JOINED ON 2026-10-17, from the P30's quality run. "I have
    /// a health question" was answered out of "Looking after your animals", because
    /// that skill is tagged both animal-health AND question - the only skill matching
    /// two of the two words, so it outranked the clinic. "Help" sits in the tags of
    /// four unrelated skills. Neither word names what somebody is asking about.
    /// </para>
    /// </remarks>
    public static readonly IReadOnlySet<string> Stopwords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "a", "an", "and", "any", "are", "as", "at", "be", "by", "can", "could",
        "did", "do", "does", "for", "from", "get", "give", "had", "has", "have",
        "help", "how", "i", "if", "in", "is", "it", "its", "make", "may", "me", "my", "of",
        "on", "or", "please", "question", "questions", "should", "show", "so", "some",
        "tell", "that", "the", "their", "them", "then", "there", "these", "they", "this",
        "to", "us", "was", "we", "were", "what", "when", "where", "which", "who", "why",
        "will", "with", "would", "you", "your",
    };

    /// <summary>
    /// Words that say how to answer, not what the question is about: what a skill is chosen by
    /// (<see cref="Subject"/>) leaves them out, while every other search keeps them.
    /// </summary>
    /// <remarks>
    /// "EXPLAIN" CAME OUT OF A SKILL'S NOTE ON 2026-12-12, from StarDust. "explain rain" reduced
    /// to {explain, rain}; no skill mentions rain, and "Money markets and avoiding scams" is
    /// tagged with the bare verb "explain" - so the only match was on the word that says HOW to
    /// answer, the skill's opening paragraphs about the JSE and inflation went in front of a
    /// question about the weather, and on a watch reading a token every two and a half seconds
    /// those 536 characters were most of the prompt that never finished being read. Its
    /// neighbours that ask for the same thing in other words - describe, define, summarise -
    /// go with it. EffortRouter treats "explain" as a cue about the answer's depth, never a
    /// subject.
    /// <para>
    /// NOT A STOPWORD, which is where they were put first: then "Can you explain?" had no
    /// significant word left and OverviewQuestion answered it with what the assistant can do.
    /// A word that says how to answer is still a word of the question; it is only no subject.
    /// </para>
    /// </remarks>
    public static readonly IReadOnlySet<string> AnswerForm = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "define", "describe", "explain", "summarise", "summarize",
    };

    /// <summary>
    /// The verbs a "how does it ..." question ends on when they are what its subject does - "How do vaccines work?" - not
    /// what the question is about.
    /// </summary>
    /// <remarks>
    /// "WORK" WAS A SUBJECT IT WAS NEVER ASKED ABOUT (StarDust, 2026-12-12). "How do vaccines work?"
    /// reduced to {vaccines, work}; no skill mentions vaccines, and four are tagged "work" - rights
    /// at work, unfair dismissal, the building trade, a CV - so a question about medicine was
    /// read with 504 characters on employment in front of it, on a watch where they were minutes.
    /// Their neighbours that ask the same about anything - function, operate - go with them.
    /// </remarks>
    private static readonly HashSet<string> HowItGoes = new(StringComparer.OrdinalIgnoreCase)
    {
        "work", "works", "function", "functions", "operate", "operates",
    };

    // After "how": the helper a question about what something does is asked with.
    private static readonly HashSet<string> Helpers = new(StringComparer.OrdinalIgnoreCase) { "do", "does", "did" };

    // "How do I find work?" - the one asking is the one working: the verb is what they want, not what a subject does.
    private static readonly HashSet<string> Askers = new(StringComparer.OrdinalIgnoreCase) { "i", "we" };

    // "...look for work", "...find work": the word before it makes "work" a thing to have, which is a subject.
    private static readonly HashSet<string> TakesWork = new(StringComparer.OrdinalIgnoreCase)
    {
        "find", "finding", "get", "getting", "look", "looking", "for", "need", "want", "seek", "seeking", "start", "starting",
        "more", "any", "some", "no", "at", "from", "off", "back",
    };

    /// <summary>The characters a question is split on before matching.</summary>
    public static readonly char[] Separators =
        [' ', '\t', '\n', '\r', ',', '.', ';', ':', '?', '!', '(', ')', '"', '*', '\''];

    /// <summary>
    /// The searchable words of <paramref name="query"/>: split, trimmed, longer
    /// than one letter, and not a stopword.
    /// </summary>
    /// <remarks>
    /// Order is preserved and duplicates are kept, because a ranker downstream
    /// may weight repetition; de-duplicating is the caller's business if it
    /// wants to. Capped by <paramref name="max"/> so one pasted paragraph cannot
    /// build a hundred-term OR.
    /// </remarks>
    public static List<string> Significant(string? query, int max = 8)
    {
        if (string.IsNullOrWhiteSpace(query)) return [];

        return [.. query
            .Split(Separators, System.StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.Trim())
            .Where(t => t.Length > 1 && !Stopwords.Contains(t))
            .Take(max)];
    }

    /// <summary>
    /// The words of <paramref name="query"/> that say what it is ABOUT: its <see cref="Significant"/> words less those that
    /// say how to answer (<see cref="AnswerForm"/>) and the verb a "how does it work?" question ends on. What a skill is
    /// chosen by; any other search keeps them.
    /// </summary>
    public static List<string> Subject(string? query, int max = 8)
    {
        if (string.IsNullOrWhiteSpace(query)) return [];

        var words = query
            .Split(Separators, System.StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.Trim())
            .Where(t => t.Length > 0)
            .ToList();
        var verb = HowItGoesAt(words);
        return [.. words
            .Where((t, i) => i != verb && t.Length > 1 && !Stopwords.Contains(t) && !AnswerForm.Contains(t))
            .Take(max)];
    }

    // Where a "how does it ..." question's own verb is - "How do vaccines work?", "explain how loans work" - or -1: its last
    // word, one of HowItGoes, after "how" (and a helper) and a subject that is not the one asking, and not after a word that
    // makes it a thing to have ("How do people find work?").
    private static int HowItGoesAt(List<string> words)
    {
        var last = words.Count - 1;
        if (last < 2 || !HowItGoes.Contains(words[last])) return -1;
        var how = words.FindLastIndex(last - 1, w => string.Equals(w, "how", System.StringComparison.OrdinalIgnoreCase));
        if (how < 0) return -1;
        var subject = how + 1;
        if (subject < last && Helpers.Contains(words[subject])) subject++;
        if (subject >= last || Askers.Contains(words[subject]) || TakesWork.Contains(words[last - 1])) return -1;
        return last;
    }
}
