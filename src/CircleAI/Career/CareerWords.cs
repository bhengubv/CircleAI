#nullable enable

// CareerWords.cs
//
// Whether something somebody said about themselves is named in a text: an advert, or what they did in a job.
//
// BY WORDS, NOT BY MEANING, and good at that much: "Budgeting and forecasting" is named by "own the operating budget", and
// "Labour relations" is not named by "people skills". What it means is the brain's to judge; this is what can be said at once,
// on any phone, and shown to somebody who asks why.

using System;
using System.Collections.Generic;
using System.Linq;

namespace CircleAI.Career;

/// <summary>Finds what a person said in a text, by its words.</summary>
internal static class CareerWords
{
    /// <summary>The words that say something, in order: no "and", no "of the".</summary>
    public static List<string> Of(string text)
    {
        var words = new List<string>();
        var from = -1;
        for (var i = 0; i <= text.Length; i++)
        {
            if (i < text.Length && char.IsLetterOrDigit(text[i])) { if (from < 0) from = i; continue; }
            if (from >= 0 && i - from > 1 && text[from..i].ToLowerInvariant() is var word && !Small.Contains(word)) words.Add(word);
            from = -1;
        }
        return words;
    }

    /// <summary>
    /// Where in <paramref name="text"/> <paramref name="said"/> is first named, or null when it is not: half of its words are
    /// enough, so that "Budgeting and forecasting" answers "own the operating budget".
    /// </summary>
    public static int? Named(string said, IReadOnlyList<string> text)
    {
        var words = Of(said);
        if (words.Count == 0) return null;
        int found = 0, first = int.MaxValue;
        foreach (var word in words)
            for (var i = 0; i < text.Count; i++)
                if (Same(text[i], word)) { found++; first = Math.Min(first, i); break; }
        return found * 2 >= words.Count ? first : null;
    }

    private static readonly HashSet<string> Small = new(StringComparer.Ordinal)
        { "and", "or", "the", "of", "in", "on", "at", "to", "for", "with", "an", "is", "are", "be", "you", "your", "we", "our", "my", "as", "by", "from" };

    /// <summary>The same word, or the same word with another ending: "leading" and "lead", "budgeting" and "budget".</summary>
    private static bool Same(string a, string b)
    {
        if (a == b) return true;
        var (shorter, longer) = a.Length <= b.Length ? (a, b) : (b, a);
        return shorter.Length >= 4 && longer.StartsWith(shorter, StringComparison.Ordinal)
            || shorter.Length >= 6 && longer.StartsWith(shorter[..^1], StringComparison.Ordinal);
    }
}

/// <summary>How large each skill is drawn in the skills cloud, from 1 to 3.</summary>
internal static class SkillCloud
{
    /// <summary>
    /// By how much of the rest of the CV shows it: a skill that is in two jobs and the headline is larger than one that is
    /// only on the list; its years count too. Equal ones are in the order they were said.
    /// </summary>
    /// <remarks>
    /// EVIDENCE, NOT ADJECTIVES, as ProfileSkill puts it. A cloud where somebody sets the sizes is a claim; this one can be
    /// asked about in an interview, because what made a word large is printed above it.
    /// </remarks>
    public static IReadOnlyList<int> Weigh(IReadOnlyList<ProfileSkill> skills, CareerProfile profile)
    {
        var told = profile.History.SelectMany(h => (h.Achievements ?? []).Prepend(h.Role))
            .Append(profile.Identity.Headline).Append(profile.Identity.Summary ?? "")
            .Concat(profile.Education.Select(e => e.Qualification)).Concat(profile.Certifications.Select(c => c.Name))
            .Select(CareerWords.Of).Where(t => t.Count > 0).ToList();

        var sizes = new int[skills.Count];
        var rank = skills.Select((s, i) => (Index: i, Score: told.Count(t => CareerWords.Named(s.Name, t) is not null) + (s.Years ?? 0) / 2))
                         .OrderByDescending(s => s.Score).ThenBy(s => s.Index).Select(s => s.Index).ToList();
        var by = Steps(skills.Count);
        for (var place = 0; place < rank.Count; place++) sizes[rank[place]] = by[place];
        return sizes;
    }

    /// <summary>
    /// The skills in the shape of a cloud: the largest in the middle, the next ones to either side of them, the smallest at the
    /// ends. How large it is says how much it counts; where it stands does not.
    /// </summary>
    public static IReadOnlyList<(string Name, int Weight)> Shape(IReadOnlyList<(string Name, int Weight)> skills)
    {
        var cloud = new LinkedList<(string Name, int Weight)>();
        var right = true;
        foreach (var skill in skills.OrderByDescending(s => s.Weight))          // a stable sort: equals stay in their own order
        {
            if (right) cloud.AddLast(skill); else cloud.AddFirst(skill);
            right = cloud.Count == 1 || !right;
        }
        return cloud.ToList();
    }

    /// <summary>For skills that are in the order that matters already, as they are for an advert: a third large, a third less, the rest small.</summary>
    public static IReadOnlyList<int> Steps(int count)
    {
        var large = (count + 2) / 3;
        var middle = (count - large + 1) / 2;
        return Enumerable.Range(0, count).Select(i => i < large ? 3 : i < large + middle ? 2 : 1).ToList();
    }
}
