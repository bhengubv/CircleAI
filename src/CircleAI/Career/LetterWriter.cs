#nullable enable

// LetterWriter.cs
//
// The letter that goes with the CV, for one advert. No model needed.
//
// EVERY SENTENCE IS SOMETHING THEY SAID, put where a letter wants it: what they do now, what they did there, which of the
// things the advert asks for they have, and their own closing words. Nothing is claimed for them - not that they are
// "passionate", not that they are "the ideal candidate" - because it is their name under it, and an employer who asks about a
// line gets the person it came from. That is also why it is there at once on any phone: putting known facts in order needs no
// brain. A brain may offer to word it better (BuildPrompt, Parse), and then the same rule holds as everywhere on the CV: it
// keeps every figure, and nothing it wrote is used until somebody says so.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using CircleAI.Documents;

namespace CircleAI.Career;

/// <summary>Writes a cover letter out of a profile and an advert.</summary>
public static partial class LetterWriter
{
    /// <summary>The letter for <paramref name="spec"/>, from what <paramref name="profile"/> holds, dated <paramref name="day"/>.</summary>
    public static CoverLetter Compose(CareerProfile profile, JobSpec spec, DateOnly day)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(spec);

        var id = profile.Identity;
        var cv = ProfileToCv.Render(profile, ProfileTailoring.ByWords(profile, spec));
        var job = ProfileTailoring.ShortTitle(spec.Title);
        var contact = Person().Match(spec.Text) is { Success: true } named ? named.Groups["who"].Value.Trim() : null;
        var company = Company().Match(spec.Text) is { Success: true } firm ? firm.Value.Trim() : spec.Employer;

        var body = new List<string> { Opening(job, cv) };
        if (cv.Experience.FirstOrDefault(e => e.Highlights.Count > 0) is { } work)
            body.Add(string.Join(" ", work.Highlights.Select(Sentence)));
        if (Answers(profile, spec) is { Length: > 0 } answers) body.Add(answers);
        if (!string.IsNullOrWhiteSpace(id.Summary)) body.Add(Ended(id.Summary));
        body.Add(Closing(cv.Contact));

        return new CoverLetter(
            SenderName: cv.FullName,
            SenderContact: cv.Contact,
            Date: day.ToString("d MMMM yyyy", CultureInfo.InvariantCulture),
            RecipientName: contact,
            RecipientTitle: null,
            RecipientCompany: company ?? "",
            RecipientAddress: null,
            Subject: $"Application for {job}",
            Greeting: contact is null ? "Dear Hiring Manager," : $"Dear {Greeted(contact)},",
            Body: body,
            Closing: contact is null ? "Yours faithfully," : "Yours sincerely,");
    }

    // "I am applying for the position of Regional Operations Manager. I am a warehouse operations manager at Bluegum, where I
    // have worked since January 2023."
    private static string Opening(string job, CvDocument cv)
    {
        var first = $"I am applying for the position of {job}.";
        if (cv.Experience.FirstOrDefault() is not { } now) return first;

        var role = now.Title.StartsWith("I ", StringComparison.Ordinal) ? null : Small(now.Title);
        var where = now.Organisation is { Length: > 0 } and not "Self-employed" ? $" at {now.Organisation}" : "";
        if (role is null) return $"{first} {Ended(now.Title)}";                          // told as a sentence: "I sold fruit at the rank"
        if (now.EndDate is null)
            return $"{first} I work as {Article(role)}{role}{where}" + (now.StartDate.Length > 0 ? $", and have done since {now.StartDate}." : ".");
        var when = now.EndDate.Length > 0 && now.StartDate.Length > 0 ? $", from {now.StartDate} to {now.EndDate}" : "";
        return $"{first} I worked as {Article(role)}{role}{where}{when}.";
    }

    // What the advert names that they have: skills, papers, languages. Said as theirs, because they said so.
    private static string Answers(CareerProfile profile, JobSpec spec)
    {
        var advert = CareerWords.Of(spec.Title + " " + spec.Text);
        IReadOnlyList<string> Asked(IEnumerable<string> have) =>
            have.Select((name, i) => (Name: name, Order: i, At: CareerWords.Named(name, advert))).Where(m => m.At is not null)
                .OrderBy(m => m.At).ThenBy(m => m.Order).Select(m => m.Name).ToList();

        var said = new List<string>();
        var skills = Asked(profile.Skills.Select(s => s.Name));
        if (skills.Count > 0) said.Add($"You ask for {ProfileTailoring.Listed(skills)}: {(skills.Count == 1 ? "that is" : "those are")} among the things I do well.");

        var studied = profile.Education.Where(e => e.Completed && CareerWords.Named(e.Qualification, advert) is not null)
                             .Select(e => $"{Article(e.Qualification)}{e.Qualification}" + (string.IsNullOrWhiteSpace(e.Institution) ? "" : $" from {The(e.Institution!)}{e.Institution}")
                                          + (string.IsNullOrWhiteSpace(e.Year) ? "" : $" ({e.Year})")).ToList();
        var papers = Asked(profile.Certifications.Select(c => c.Name)).Select(c => $"{Article(c)}{c}").ToList();
        if (studied.Count + papers.Count > 0) said.Add($"I have {Join(studied.Concat(papers).ToList())}.");

        if (Asked(profile.Languages.Select(l => l.Name)).Count > 0) said.Add($"I speak {Join(profile.Languages.Select(l => l.Name).ToList())}.");
        return string.Join(" ", said);
    }

    private static string Closing(CvContact contact)
    {
        var reach = new List<string>();
        if (!string.IsNullOrWhiteSpace(contact.Phone)) reach.Add($"on {contact.Phone}");
        if (!string.IsNullOrWhiteSpace(contact.Email)) reach.Add($"at {contact.Email}");
        return "My CV is attached. I would be glad to come and tell you more."
             + (reach.Count > 0 ? $" You can reach me {string.Join(" or ", reach)}." : "");
    }

    /// <summary>What somebody did, as a sentence in a letter: "Led 12 pickers" is "I led 12 pickers."</summary>
    private static string Sentence(string did)
    {
        var said = did.Trim();
        if (said.StartsWith("I ", StringComparison.Ordinal) || said.StartsWith("I'", StringComparison.Ordinal)
            || said.StartsWith("My ", StringComparison.Ordinal) || said.StartsWith("We ", StringComparison.Ordinal)) return Ended(said);
        var first = said.Split(' ', 2)[0].ToLowerInvariant();
        // LONG ENOUGH TO BE A VERB: "Bed making" and "Feed for the chickens" are things, not what somebody did.
        var verb = Done.Contains(first) || first.Length > 4 && first is not ("speed" or "breed") && first.EndsWith("ed", StringComparison.Ordinal);
        return Ended(verb ? $"I {Small(said)}" : $"My work there: {Small(said)}");
    }

    // Verbs a CV line begins with that do not end in "ed", or are too short to tell.
    private static readonly HashSet<string> Done = new(StringComparer.Ordinal)
    {
        "led", "ran", "built", "kept", "made", "sold", "taught", "drove", "wrote", "won", "grew", "cut", "set", "held", "took", "did", "met", "saw",
        "oversaw", "brought", "bought", "paid", "put", "sent", "found", "gave", "got", "dealt", "spoke", "began", "used", "fed", "run", "lead", "manage", "keep",
        "handle", "train", "plan", "count", "check", "drive", "sell", "teach", "write", "supervise", "oversee", "look", "work", "worked", "help",
    };

    // ---- small words ----

    private static string Ended(string s) => s.Trim() is { Length: > 0 } t && !".!?".Contains(t[^1]) ? t + "." : s.Trim();

    // "SAP trainer" keeps its capitals, "Warehouse operations manager" does not need its own inside a sentence.
    private static string Small(string s) => s.Length > 1 && char.IsUpper(s[0]) && !char.IsUpper(s[1]) ? char.ToLowerInvariant(s[0]) + s[1..] : s;

    private static string Article(string name) =>
        // "Repairs" is several; "a Diploma in Logistics" is one, whatever it ends in.
        name.Length == 0 || name.EndsWith('s') && !name.Contains(' ') || Level().IsMatch(name) ? "" : "AEIOUaeiou".Contains(name[0]) ? "an " : "a ";

    private static string The(string place) => place.StartsWith("University of", StringComparison.OrdinalIgnoreCase) ? "the " : "";

    private static string Join(IReadOnlyList<string> names) =>
        names.Count < 2 ? string.Concat(names) : string.Join(", ", names.Take(names.Count - 1)) + " and " + names[^1];

    // "Ms Nomsa Dlamini" is greeted "Ms Dlamini".
    private static string Greeted(string person)
    {
        var words = person.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return words.Length > 2 ? $"{words[0]} {words[^1]}" : person;
    }

    // "Contact: Ms Nomsa Dlamini". The title and the name have their capitals; the word before them may be written either way.
    [GeneratedRegex(@"(?i:contact|attention|attn|dear|speak\s+to|c/o)\s*:?\s+(?<who>(?:Mr|Mrs|Ms|Miss|Dr|Prof|Adv)\.?\s+\p{Lu}[\p{L}'’-]+(?:\s+\p{Lu}[\p{L}'’-]+)?)")]
    private static partial Regex Person();

    [GeneratedRegex(@"\p{Lu}[\p{L}\p{N}&'’.-]*(?:\s+(?:\p{Lu}[\p{L}\p{N}&'’.-]*|and|&|of))*\s+(?:\(Pty\)\s+)?(?:Ltd|Limited|Inc|CC|NPC)\b\.?")]
    private static partial Regex Company();

    [GeneratedRegex(@"^(?:First Aid|Matric|Grade|Code|PSIRA|SAMTRAC)\b(?!.*\b(?:licence|license|certificate|grade)\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Level();

    // ---- what a person edits, and what comes back ----

    /// <summary>The paragraphs, as one text to read and change: a blank line between them.</summary>
    public static string TextOf(CoverLetter letter)
    {
        ArgumentNullException.ThrowIfNull(letter);
        return string.Join("\n\n", letter.Body);
    }

    /// <summary>The same letter with the paragraphs as somebody left them.</summary>
    public static CoverLetter WithText(CoverLetter letter, string text)
    {
        ArgumentNullException.ThrowIfNull(letter);
        return letter with { Body = Paragraphs(text) };
    }

    private static List<string> Paragraphs(string? text) =>
        (text ?? "").ReplaceLineEndings("\n").Split("\n\n", StringSplitOptions.RemoveEmptyEntries)
            .Select(p => string.Join(" ", p.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()))).Where(p => p.Length > 0).ToList();

    /// <summary>What a brain is asked, to word the letter better and change nothing it says.</summary>
    /// <remarks>
    /// ASKED FOR NEW WORDS, IN SO MANY WORDS. Told only to be faithful, the 9B on AngelDust took five and a half minutes to send
    /// the same letter back, sentence for sentence (2026-12-17). And asked for the paragraphs it was given, because each one is
    /// held to its own figures (<see cref="Parse"/>).
    /// </remarks>
    public static string BuildPrompt(string letter, string job) =>
        "Below is a cover letter for the job of " + job + ". It is true, and it reads like a list.\n"
        + "Rewrite it so that it reads well: join short sentences, vary how they begin, and make it warm and sure of itself. "
        + "Say it in new words; do not copy its sentences.\n"
        + "\n"
        + "Rules:\n"
        + "- Say only what it says. No new skills, jobs, places, numbers or results.\n"
        + "- Every number, name, phone number and email address stays exactly as it is.\n"
        + $"- Keep its {Paragraphs(letter).Count} paragraphs, in the same order, with a blank line between them.\n"
        + "- No greeting, no signature, no headings, no notes.\n"
        + "\n"
        + letter;

    /// <summary>A brain's wording when it can be offered, or null: every figure kept and none added, nothing left to fill in.</summary>
    /// <remarks>
    /// EACH PARAGRAPH IS HELD TO ITS OWN FIGURES. A phone works for minutes on a letter, and one number gone from one sentence
    /// is no reason to throw the rest of that away: a paragraph that lost a figure, or brought one, or left something to fill
    /// in, stays as the person had it, and the others are offered. The greeting and the signature are on the letter already:
    /// a second one is taken off.
    /// </remarks>
    public static string? Parse(string? reply, string letter)
    {
        var hers = Paragraphs(letter);
        var said = Said(reply);

        List<string> offered;
        if (said.Count == hers.Count) offered = hers.Zip(said, (mine, better) => Holds(mine, better) ? better : mine).ToList();
        else if (said.Count > 0 && Holds(string.Join(" ", hers), string.Join(" ", said))) offered = said;
        else return null;

        var text = string.Join("\n\n", offered);
        return SkillArticulation.SameWords(text, letter) ? null : text;
    }

    /// <summary>What somebody is told when a brain's words could not be offered and were not the letter back.</summary>
    public const string CouldNotWordIt = "Circle AI could not word it better this time, so the letter stays as you wrote it.";

    /// <summary>
    /// Whether a brain's reply is the letter back, in the same words: the one case in which "it is good as it is" is true.
    /// </summary>
    /// <remarks>
    /// A REPLY THAT CANNOT BE OFFERED IS NOT A VERDICT ON THE LETTER (AngelDust, 2026-12-18). The service let the 9B write 53
    /// tokens of a letter that needs about 250, at a fifth of a word a second, and cut it off; the screen then said "It is good
    /// as it is" of a letter nobody had finished rewording. <see cref="Parse"/> gives null for both, and only this tells them apart.
    /// </remarks>
    public static bool SaidTheSame(string? reply, string letter) =>
        Said(reply) is { Count: > 0 } said && SkillArticulation.SameWords(string.Join("\n\n", said), letter);

    // The reply's paragraphs, less what the letter has already: "Here is the letter:", then "Dear Hiring Manager,", either or
    // both, and a signature.
    private static List<string> Said(string? reply)
    {
        var said = Paragraphs((reply ?? "").Trim().Trim('"', '“', '”'));
        while (said.Count > 0)
        {
            var first = Greeting().Replace(said[0], "").Trim();
            if (first.Length > 0 && !first.EndsWith(':')) { said[0] = first; break; }
            said.RemoveAt(0);
        }
        while (said.Count > 0 && Signed().IsMatch(said[^1])) said.RemoveAt(said.Count - 1);
        return said;
    }

    private static bool Holds(string mine, string better) =>
        !better.Contains('[') && better.Length > mine.Length / 3 && better.Length < mine.Length * 2 + 80 && SkillArticulation.SameFigures(mine, better);

    [GeneratedRegex(@"^(?:dear|to)\s[^,:.]{2,60}[,:]\s*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Greeting();

    // "Yours sincerely, Naledi Khumalo", "Kind regards", or a name alone.
    [GeneratedRegex(@"^(?:(?i:yours|sincerely|(?:kind|best|warm)\s+regards|regards)\b.{0,60}|\p{Lu}[\p{L}'’-]+(?:\s+\p{Lu}[\p{L}'’-]+){1,3})$")]
    private static partial Regex Signed();
}
