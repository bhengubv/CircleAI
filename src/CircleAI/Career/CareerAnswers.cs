#nullable enable

// CareerAnswers.cs
//
// What somebody said, as the pieces a CV is made of. No model involved.
//
// WHOLE, OR LEFT ALONE. Every answer was cut at each comma and each "and", so a manager's "I cut stock losses from
// R1,200,000 to R480,000 and brought overtime down" came out as bullets reading "000" and "000 to R480" (found 2026-12-17).
// A sentence is one thing somebody did; a comma inside a figure or inside brackets is not the end of anything; and where it
// is not sure what a phrase is, it prints what was said. The screen shows the result as it is typed, so a person always sees
// what became of their words.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace CircleAI.Career;

/// <summary>Takes an answer apart the way it was meant. It never adds a word.</summary>
internal static partial class CareerAnswers
{
    // ---- one line ----

    /// <summary>A name, a place, a number: one line, without the full stop dictation puts after everything.</summary>
    public static string Fact(string text) => Tidy(text, capital: false);

    /// <summary>The name, without "my name is".</summary>
    public static string Name(string text) => Tidy(MyNameIs().Replace(Fact(text), ""), capital: false);

    /// <summary>The place, without "I live in".</summary>
    public static string Place(string text) => Tidy(ILiveIn().Replace(Fact(text), ""));

    /// <summary>The work, without "I was a".</summary>
    public static string Role(string text) => Tidy(IWorkAs().Replace(Fact(text), ""));

    /// <summary>Who it was for, without "for" - or nothing, when somebody worked for themselves.</summary>
    public static string Employer(string text)
    {
        var said = Tidy(ItWasFor().Replace(Fact(text), ""));
        return Myself().IsMatch(said) ? "" : said;
    }

    /// <summary>The address out of "my email is ...", typed or dictated ("thandi at example dot com").</summary>
    public static string Email(string text)
    {
        var said = Fact(text);
        if (Address().Match(said) is { Success: true } typed) return typed.Value;
        var spoken = Regex.Replace(Regex.Replace(said, @"\s+(?:at)\s+", "@", RegexOptions.IgnoreCase), @"\s+dot\s+", ".", RegexOptions.IgnoreCase);
        return Address().Match(spoken) is { Success: true } dictated ? dictated.Value.ToLowerInvariant() : said;
    }

    // ---- lists ----

    /// <summary>What they did: one entry a sentence or a line.</summary>
    public static IReadOnlyList<string> Sentences(string text)
    {
        var said = new List<string>();
        foreach (var line in (text ?? "").Split(['\n', '\r'], StringSplitOptions.RemoveEmptyEntries))
        {
            var from = 0;
            for (var i = 0; i < line.Length; i++)
            {
                if (!EndsHere(line, i)) continue;
                said.Add(line[from..(i + 1)]);
                from = i + 1;
            }
            said.Add(line[from..]);
        }
        return said.Select(s => Tidy(s)).Where(s => s.Length > 1).ToList();
    }

    /// <summary>Skills, certificates: one entry between commas.</summary>
    /// <remarks>
    /// "AND" STAYS WHERE IT IS. "Health and safety" is one skill, and "SAP and Excel" reads as well on a CV as two entries
    /// do. Only a list spoken without a comma in it - "driving and packing and cleaning" - is cut there.
    /// </remarks>
    public static IReadOnlyList<string> Things(string text)
    {
        var things = Sentences(text).SelectMany(Commas).ToList();
        if (things.Count == 1 && And().Count(things[0]) >= 2) things = And().Split(things[0]).ToList();
        return things.Select(t => Tidy(LeadingAnd().Replace(t.Trim(), ""))).Where(t => t.Length > 1)
                     .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Languages: no language has "and" in its name, so these are cut there too.</summary>
    public static IReadOnlyList<string> Tongues(string text) =>
        Things(ISpeak().Replace((text ?? "").Trim(), "")).SelectMany(t => And().Split(t)).Select(t => Tidy(t)).Where(t => t.Length > 1)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    // ---- people to ask ----

    /// <summary>Each person somebody named to be asked about them: who, how they know each other, and how to reach them.</summary>
    /// <remarks>
    /// A NUMBER ENDS ONE PERSON AND THE NEXT BEGINS, when more than one is given: "Thandi Mokoena, my manager, 082 555 0188
    /// and Peter Nkosi, 083 555 0199".
    /// </remarks>
    public static IReadOnlyList<ProfileReference> Referees(string text)
    {
        var people = new List<ProfileReference>();
        foreach (var line in (text ?? "").Split(['\n', '\r', ';'], StringSplitOptions.RemoveEmptyEntries))
        {
            var numbers = Telephone().Matches(line);
            if (numbers.Count < 2) { if (Referee(line) is { } one) people.Add(one); continue; }

            var from = 0;
            for (var i = 0; i < numbers.Count; i++)
            {
                var to = i == numbers.Count - 1 ? line.Length : numbers[i].Index + numbers[i].Length;
                if (Referee(line[from..to]) is { } person) people.Add(person);
                from = to;
            }
        }
        return people;
    }

    private static ProfileReference? Referee(string said)
    {
        var rest = " " + said + " ";
        var email = Address().Match(rest) is { Success: true } address ? address.Value : null;
        if (email is not null) rest = rest.Replace(email, " ");
        var phone = Telephone().Match(rest) is { Success: true } number ? Spaces().Replace(number.Value.Trim(), " ") : null;
        if (phone is not null) rest = rest.Replace(Telephone().Match(rest).Value, " ");

        var parts = Commas(rest).Select(p => Tidy(ReachThem().Replace(LeadingAnd().Replace(p.Trim(), "").Trim(), "")))
                                .Where(p => p.Length > 1).ToList();
        if (parts.Count == 0) return null;

        // "MY MANAGER THANDI MOKOENA" names the relation first: the name is what has capitals at the end of it.
        var (name, relation) = (parts[0], string.Join(", ", parts.Skip(1)));
        if (MineThenName().Match(parts[0]) is { Success: true } m)
            (name, relation) = (m.Groups["name"].Value, string.Join(", ", parts.Skip(1).Prepend(m.Groups["how"].Value)));
        relation = Tidy(TheyAreMy().Replace(relation, ""));
        return new ProfileReference(name, relation.Length > 0 ? relation : null, phone, email?.TrimEnd('.'));
    }

    // ---- dates ----

    /// <summary>
    /// When a job began and ended. <c>End</c> is null for "still there", and empty when what was said is not two dates:
    /// then <c>Start</c> holds it as it was said ("about two years, until last winter").
    /// </summary>
    public static (string Start, string? End) When(string text)
    {
        var said = Tidy(text);
        var dates = Date().Matches(said).Select(m => Tidy(m.Value)).ToList();
        var still = Still().IsMatch(said);
        // "SINCE" MEANS STILL THERE; "from 2021" does too, unless it says for how long or until when.
        var open = !Until().IsMatch(said) && (Since().IsMatch(said) || Began().IsMatch(said) && !ForAWhile().IsMatch(said));
        return dates.Count switch
        {
            1 when still || open => (dates[0], null),
            1 when string.Equals(dates[0], said, StringComparison.OrdinalIgnoreCase) => (dates[0], ""),
            2 when !still => (dates[0], dates[1]),
            _ => (said, ""),
        };
    }

    /// <summary>The month a job began or ended in, for putting jobs in order; null when no year was given.</summary>
    internal static int? Month(string? date)
    {
        var m = Date().Match(date ?? "");
        if (!m.Success) return null;
        var year = int.Parse(Year().Match(m.Value).Value, System.Globalization.CultureInfo.InvariantCulture);
        var month = Array.FindIndex(Months, n => m.Value.StartsWith(n, StringComparison.OrdinalIgnoreCase));
        if (month < 0 && m.Value.IndexOf('/') is > 0 and var slash && int.TryParse(m.Value[..slash], out var number)) month = number - 1;
        return year * 12 + Math.Max(0, month);
    }

    private static readonly string[] Months = ["jan", "feb", "mar", "apr", "may", "jun", "jul", "aug", "sep", "oct", "nov", "dec"];

    // ---- school ----

    /// <summary>Each thing that was studied, with where and when pulled apart when the answer says them.</summary>
    public static IReadOnlyList<ProfileEducation> Schooling(string text)
    {
        var all = new List<ProfileEducation>();
        foreach (var sentence in Sentences(text))
        {
            var entry = new List<string>();
            foreach (var part in Commas(sentence).Select(p => LeadingAnd().Replace(p.Trim(), "")))
            {
                // A YEAR CLOSES ONE AND THE NEXT BEGINS: "BCom, University of Johannesburg, 2019, Matric, 2014", or
                // "Matric in 2014 and a BCom in 2019".
                var halves = And().Split(part);
                if (halves.Length > 1 && halves.All(h => Year().IsMatch(h)))
                {
                    foreach (var half in halves) { entry.Add(half); all.Add(Study(entry)); entry = []; }
                    continue;
                }
                entry.Add(part);
                if (entry.Count > 1 && YearSaid().Replace(part, "").Trim(' ', '.', '(', ')').Length == 0) { all.Add(Study(entry)); entry = []; }
            }
            if (entry.Count > 0) all.Add(Study(entry));
        }
        return all;
    }

    private static ProfileEducation Study(List<string> parts)
    {
        var said = string.Join(", ", parts);
        var year = Year().Matches(said).LastOrDefault()?.Value;
        var unfinished = Unfinished().IsMatch(said);
        var rest = parts.Select(p => Named(YearSaid().Replace(Unfinished().Replace(p, ""), "").Replace("()", ""))).Where(p => p.Length > 1).ToList();
        if (rest.Count == 1 && AtOrFrom().Split(rest[0], 2) is { Length: 2 } both) rest = both.Select(Named).ToList();
        return rest.Count == 0
            ? new ProfileEducation(Tidy(said))
            : new ProfileEducation(rest[0], rest.Count > 1 ? string.Join(", ", rest.Skip(1)) : null, year, !unfinished);
    }

    private static string Named(string text) => Tidy(Article().Replace(text.Trim(), ""));

    // ---- the cuts ----

    /// <summary>At a comma, unless it is inside brackets or inside a figure.</summary>
    private static IEnumerable<string> Commas(string s)
    {
        int from = 0, depth = 0;
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] is '(' or '[') depth++;
            else if (s[i] is ')' or ']') depth = Math.Max(0, depth - 1);
            else if (s[i] is ',' or '،' or '、' or '，' && depth == 0
                     && !(i > 0 && char.IsDigit(s[i - 1]) && i + 1 < s.Length && char.IsDigit(s[i + 1])))
            {
                yield return s[from..i];
                from = i + 1;
            }
        }
        yield return s[from..];
    }

    private static bool EndsHere(string line, int i)
    {
        if (line[i] is ';' or '。' or '！' or '？' or '।' or '።' or '؟') return true;
        if (line[i] is not ('.' or '!' or '?') || i + 1 >= line.Length || !char.IsWhiteSpace(line[i + 1])) return false;
        if (line[i] != '.') return true;

        // NOT AFTER "Dr.", "e.g." OR AN INITIAL: that full stop ends a word and not a sentence.
        var from = i;
        while (from > 0 && !char.IsWhiteSpace(line[from - 1])) from--;
        var word = line[from..i].TrimStart('(', '"', '\'');
        return (word.Length > 1 || word.Length == 1 && char.IsDigit(word[0])) && !word.Contains('.') && !Shortened.Contains(word);
    }

    private static readonly HashSet<string> Shortened = new(StringComparer.OrdinalIgnoreCase)
        { "mr", "mrs", "ms", "dr", "prof", "st", "no", "nr", "approx", "ca", "vs", "dept", "est", "inc", "ltd", "pty", "co", "incl", "excl", "max", "min", "avg" };

    /// <summary>One line, no list mark in front, no full stop behind, and a capital unless the word brings its own ("isiZulu").</summary>
    private static string Tidy(string text, bool capital = true)
    {
        var s = Spaces().Replace((text ?? "").Trim(), " ");
        s = ListMark().Replace(s, "").Trim().Trim('"', '“', '”');
        s = s.TrimEnd(',', ';', ':', '。', ' ');
        if (s.EndsWith('.') && !s.EndsWith("..", StringComparison.Ordinal) && !Shortened.Contains(s[(s.LastIndexOf(' ') + 1)..^1])) s = s[..^1].TrimEnd();
        if (!capital || s.Length == 0 || !char.IsLower(s[0])) return s;
        var word = s.Split(' ', 2)[0];
        return word.Any(char.IsUpper) ? s : char.ToUpperInvariant(s[0]) + s[1..];
    }

    private const RegexOptions Loose = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    [GeneratedRegex(@"\s+")] private static partial Regex Spaces();
    [GeneratedRegex(@"^(?:[-–—*•·▪]+|\(?\d{1,2}[.)])\s+")] private static partial Regex ListMark();
    [GeneratedRegex(@"\s+(?:and|&)\s+", Loose)] private static partial Regex And();
    [GeneratedRegex(@"^(?:and|&)\s+", Loose)] private static partial Regex LeadingAnd();
    [GeneratedRegex(@"^(?:hi,?\s+)?(?:my\s+(?:full\s+)?name\s+is|my\s+name's|i\s+am|i'm|it'?s|it\s+is)\s+", Loose)] private static partial Regex MyNameIs();
    [GeneratedRegex(@"^(?:i\s+(?:live|stay|am)\s+(?:in|at)|i'm\s+(?:in|at|from)|in)\s+", Loose)] private static partial Regex ILiveIn();
    [GeneratedRegex(@"^(?:i\s+work(?:ed)?\s+as|(?:i\s+am|i'm|i\s+was|i(?:'ve|\s+have)\s+been)(?:\s+working\s+as)?|as)\s+(?:an?\s+|the\s+)?", Loose)] private static partial Regex IWorkAs();
    [GeneratedRegex(@"^(?:it\s+was\s+)?(?:for|at)\s+", Loose)] private static partial Regex ItWasFor();
    [GeneratedRegex(@"^(?:(?:for\s+|i\s+worked\s+for\s+)?my\s?self|self[-\s]?employed|my\s+own\s+(?:business|company|boss))$", Loose)] private static partial Regex Myself();
    [GeneratedRegex(@"^i\s+(?:can\s+)?(?:also\s+)?speak\s+", Loose)] private static partial Regex ISpeak();
    [GeneratedRegex(@"[^\s@,;<>()]+@[^\s@,;<>()]+\.[^\s@,;<>().]+(?:\.[^\s@,;<>().]+)*")] private static partial Regex Address();
    [GeneratedRegex(@"\b(?:(?:early|mid|late)[-\s]+|(?:jan|feb|mar|maa|apr|may|mei|jun|jul|aug|sep|oct|okt|nov|dec|des)[a-z]*\.?,?\s+(?:of\s+)?|\d{1,2}/)?(?:19|20)\d{2}\b", Loose)] private static partial Regex Date();
    [GeneratedRegex(@"\b(?:19|20)\d{2}\b")] private static partial Regex Year();
    [GeneratedRegex(@"(?:\b(?:which\s+)?(?:i\s+)?(?:finished|completed|graduated|obtained|passed|done)\b\s*)?(?:\b(?:in|since)\s+)?\b(?:19|20)\d{2}\b", Loose)] private static partial Regex YearSaid();
    [GeneratedRegex(@"\b(?:still|now|present|presently|current|currently|today|to\s+date|nou|tans|manje|namanje|ngoku|joale|jaanong)\b", Loose)] private static partial Regex Still();
    [GeneratedRegex(@"\bsince\b", Loose)] private static partial Regex Since();
    [GeneratedRegex(@"\b(?:from|started|joined|began)\b", Loose)] private static partial Regex Began();
    [GeneratedRegex(@"\bfor\b", Loose)] private static partial Regex ForAWhile();
    [GeneratedRegex(@"\b(?:until|till|to|left|ended)\b", Loose)] private static partial Regex Until();
    [GeneratedRegex(@"\(?\b(?:(?:but\s+)?(?:i\s+)?(?:did\s+not|didn'?t|never)\s+finish(?:ed)?(?:\s+it)?|not\s+(?:finished|completed)|incomplete|(?:i\s+am\s+|i'm\s+)?still\s+(?:studying|busy)(?:\s+with)?(?:\s+(?:my|an?)\b)?|dropped\s+out)\b\)?", Loose)] private static partial Regex Unfinished();
    [GeneratedRegex(@"\s+(?:at|from|through)\s+(?:the\s+)?", Loose)] private static partial Regex AtOrFrom();
    [GeneratedRegex(@"^(?:an?|my)\s+", Loose)] private static partial Regex Article();
    [GeneratedRegex(@"\+?\d[\d\s()-]{7,}\d")] private static partial Regex Telephone();
    [GeneratedRegex(@"\s*\b(?:(?:and\s+)?(?:(?:his|her|their|the)\s+)?(?:cell|phone|number|tel|email)(?:\s+(?:number|address))?(?:\s+is)?|you\s+can\s+(?:call|reach)\s+(?:him|her|them)(?:\s+(?:on|at))?|on|at)[\s:.]*$", Loose)] private static partial Regex ReachThem();
    [GeneratedRegex(@"^(?:[Mm]y|[Oo]ur)\s+(?<how>.+?)\s+(?<name>(?:\p{Lu}[\p{L}'’-]*\s+)+\p{Lu}[\p{L}'’-]*)$")] private static partial Regex MineThenName();
    [GeneratedRegex(@"^(?:(?:she|he|they)\s+(?:is|was|are|were)\s+|(?:she|he)'s\s+|they're\s+|who\s+(?:is|was)\s+)?(?:my|our)\s+", Loose)] private static partial Regex TheyAreMy();
}
