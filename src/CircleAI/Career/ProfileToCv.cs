#nullable enable

// ProfileToCv.cs
//
// The profile, laid out as a CV. No model involved.
//
// THIS IS WHAT MAKES THE WAIT VISIBLE. Every answer during the interview
// produces a new document, rendered from whatever facts exist so far, so a
// person watches their CV assemble in front of them as they speak instead of
// watching a progress bar. That is the difference between showing value and
// promising it — and it works in the first two minutes, before any brain has
// finished downloading, because laying out known facts needs arithmetic and a
// template, not intelligence.
//
// The model's job comes later and is different: choosing WHICH facts to lead
// with for a particular job, and phrasing them in the advert's own words where
// that is honestly true. That is tailoring, and it is in ProfileTailoring. This
// file only ever arranges what is already there.
//
// NOTHING HERE INVENTS. Not a summary it wrote, not a skill it inferred, not a
// date it guessed. If a field is empty it stays empty and the template handles
// the gap. The guarantee that a CV contains only what its owner said is worth
// more than any sentence a generator could add to it.

using System;
using System.Collections.Generic;
using System.Linq;
using CircleAI.Assistant;
using CircleAI.Documents;

namespace CircleAI.Career;

/// <summary>Turns a stored profile into the document type the renderer takes.</summary>
public static class ProfileToCv
{
    /// <summary>Lays out everything known, in a sensible order.</summary>
    /// <param name="profile">The facts.</param>
    /// <param name="only">
    /// When given, the history and skill ids to include — how a tailored version
    /// narrows the document without touching the profile it came from.
    /// </param>
    [Obsolete("Jobs and skills are numbered separately, so one list of numbers keeps the wrong ones. Pass the TailoringChoice.")]
    public static CvDocument Render(CareerProfile profile, IReadOnlyCollection<long>? only)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var kept = profile.Skills.Where(s => only is null || only.Contains(s.Id)).ToList();
        return Lay(profile, profile.History.Where(h => only is null || only.Contains(h.Id)), kept, SkillCloud.Weigh(kept, profile));
    }

    /// <summary>Lays out everything known, in a sensible order.</summary>
    public static CvDocument Render(CareerProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return Lay(profile, InOrder(profile.History), profile.Skills, SkillCloud.Weigh(profile.Skills, profile));
    }

    /// <summary>The CV for one advert: the skills it asks for first, and only the work that counts towards it.</summary>
    /// <remarks>
    /// A JOB IS LEFT OUT ONLY WHEN THERE ARE MANY, AND NEVER THE LATEST. An employer reads a missing job as a year nobody
    /// will talk about; with three or fewer there is nothing to gain by hiding one. They stay in the order of time, because
    /// that is how an employer reads them - it is the skills that are put in the advert's order.
    /// </remarks>
    public static CvDocument Render(CareerProfile profile, TailoringChoice choice)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(choice);

        var jobs = InOrder(profile.History);
        var skills = choice.SkillIds.Distinct().Select(id => profile.Skills.FirstOrDefault(s => s.Id == id)).OfType<ProfileSkill>().ToList();

        // THE ONES THEY ASK FOR ARE THE LARGEST: the choice is in that order already.
        return Lay(profile, jobs.Where((h, i) => i == 0 || jobs.Count <= 3 || choice.HistoryIds.Contains(h.Id)), skills, SkillCloud.Steps(skills.Count));
    }

    /// <summary>The newest first, by the dates given; as they were told when any of them has none.</summary>
    internal static IReadOnlyList<ProfileHistory> InOrder(IReadOnlyList<ProfileHistory> jobs)
    {
        var dated = jobs.Select(h => (Job: h, From: CareerAnswers.Month(h.Start), To: h.End is null ? int.MaxValue : CareerAnswers.Month(h.End) ?? CareerAnswers.Month(h.Start))).ToList();
        return dated.Any(d => d.From is null || d.To is null)
            ? jobs
            : dated.OrderByDescending(d => d.To).ThenByDescending(d => d.From).Select(d => d.Job).ToList();
    }

    private static CvDocument Lay(CareerProfile profile, IEnumerable<ProfileHistory> jobs, IEnumerable<ProfileSkill> known, IReadOnlyList<int> sizes)
    {
        var id = profile.Identity;

        // A NAME IS REQUIRED AND EVERYTHING ELSE IS NOT. The renderer needs
        // something at the top; an unnamed CV is not a document. Before the
        // first answer this reads "Your name" so the page looks like a CV
        // waiting for one rather than like an error.
        var name = string.IsNullOrWhiteSpace(id.FullName) ? "Your name" : id.FullName.Trim();

        var headline = string.IsNullOrWhiteSpace(id.Headline)
            ? MostRecentRole(profile) ?? ""
            : id.Headline.Trim();

        var history = jobs.Select(ToExperience).ToList();
        var skills = known.Select(FormatSkill).ToList();

        return new CvDocument(
            FullName:   name,
            Headline:   headline,
            Contact:    new CvContact(
                            Email:    Blank(id.Email),
                            Phone:    Blank(id.Phone),
                            Location: Blank(id.Location)),
            Summary:    Blank(id.Summary),
            Experience: history,
            Education:  profile.Education.Select(ToEducation).ToList(),
            Skills:     skills,
            Certifications: profile.Certifications.Count == 0
                            ? null
                            : profile.Certifications
                                .Select(c => new CvCertification(c.Name, c.Issuer, c.Year))
                                .ToList(),
            Languages:  profile.Languages.Count == 0
                            ? null
                            : profile.Languages
                                .Select(l => l.Level is null ? l.Name : $"{l.Name} ({l.Level})")
                                .ToList())
        {
            Cloud      = SkillCloud.Shape(skills.Select((name, i) => (name, sizes[i])).ToList()).Select(s => new CvSkill(s.Name, s.Weight)).ToList(),
            References = profile.References.Select(r => new CvReference(r.Name, Blank(r.Relation), Blank(r.Phone), Blank(r.Email))).ToList(),
        };
    }

    /// <summary>
    /// A period of work, written as work rather than as employment.
    /// </summary>
    /// <remarks>
    /// SELF-EMPLOYED IS NOT A BLANK. A history row with no organisation is
    /// somebody who worked for themselves, and printing an empty line there
    /// makes a CV look unfinished — which is the opposite of the truth about
    /// somebody who ran their own stall. It says so instead.
    /// </remarks>
    private static CvExperience ToExperience(ProfileHistory h) =>
        new(Title:        h.Role,
            Organisation: string.IsNullOrWhiteSpace(h.Organisation)
                            ? (h.Formal ? "" : "Self-employed")
                            : h.Organisation!,
            Location:     null,
            StartDate:    h.Start ?? "",
            EndDate:      h.End,
            Highlights:   h.Achievements ?? Array.Empty<string>());

    private static CvEducation ToEducation(ProfileEducation e) =>
        new(Qualification: e.Completed ? e.Qualification : e.Qualification + " (not completed)",
            Institution:   e.Institution ?? "",
            Location:      null,
            StartDate:     null,
            EndDate:       e.Year);

    /// <summary>A skill, with its years when they were given.</summary>
    private static string FormatSkill(ProfileSkill s) =>
        s.Years is > 0
            ? $"{s.Name} ({s.Years:0.#} yr{(s.Years >= 2 ? "s" : "")})"
            : s.Name;

    /// <summary>The most recent role, used as a headline when none was given.</summary>
    private static string? MostRecentRole(CareerProfile p) =>
        p.History.Count > 0 ? p.History[0].Role : null;

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    /// <summary>The CV as lines for a screen: the sections of the printed page, in its order and with its words.</summary>
    /// <remarks>
    /// WHAT SOMEBODY SEES IS WHAT THEY SEND. The screen laid the same CV out by rules of its own: other headings, another
    /// order, and no languages at all, so the page that came out was not the one that had been checked.
    /// </remarks>
    public static IReadOnlyList<CvLine> Lines(CvDocument cv)
    {
        ArgumentNullException.ThrowIfNull(cv);
        var lines = new List<CvLine>();

        void Add(string? text, CvLineKind kind)
        {
            if (!string.IsNullOrWhiteSpace(text)) lines.Add(new CvLine(text, kind));
        }
        void Section(string title) { lines.Add(new CvLine("", CvLineKind.Gap)); Add(title, CvLineKind.Section); }
        static string With(string title, string? where) => string.IsNullOrWhiteSpace(where) ? title : $"{title} — {where}";

        Add(cv.FullName, CvLineKind.Name);
        Add(cv.Headline, CvLineKind.Headline);
        Add(string.Join("  •  ", new[] { cv.Contact.Location, cv.Contact.Phone, cv.Contact.Email }.Where(s => !string.IsNullOrWhiteSpace(s))), CvLineKind.Small);

        if (!string.IsNullOrWhiteSpace(cv.Summary)) { Section("SUMMARY"); Add(cv.Summary.Trim(), CvLineKind.Body); }
        if (cv.Experience.Count > 0)
        {
            Section("EXPERIENCE");
            foreach (var job in cv.Experience)
            {
                Add(With(job.Title, job.Organisation), CvLineKind.Entry);
                Add(job.Period, CvLineKind.Small);
                foreach (var did in job.Highlights) Add("•  " + did.Trim(), CvLineKind.Small);
            }
        }
        if (cv.Education.Count > 0)
        {
            Section("EDUCATION");
            foreach (var e in cv.Education)
            {
                Add(With(e.Qualification, e.Institution), CvLineKind.Entry);
                Add(e.EndDate, CvLineKind.Small);
            }
        }
        if (cv.Skills.Count > 0)
        {
            Section("SKILLS");
            lines.Add(new CvLine(string.Join("  •  ", cv.Cloud.Count > 0 ? cv.Cloud.Select(s => s.Name) : cv.Skills), CvLineKind.Cloud)
                { Words = cv.Cloud.Select(s => new CvWord(s.Name, s.Weight)).ToList() });
        }
        if (cv.Certifications is { Count: > 0 })
        {
            Section("CERTIFICATIONS");
            foreach (var c in cv.Certifications)
                Add("•  " + string.Join(" — ", new[] { c.Name, c.Issuer, c.Year }.Where(s => !string.IsNullOrWhiteSpace(s))), CvLineKind.Small);
        }
        if (cv.Languages is { Count: > 0 }) { Section("LANGUAGES"); Add(string.Join("  •  ", cv.Languages), CvLineKind.Small); }
        if (cv.References.Count > 0)
        {
            Section("REFERENCES");
            foreach (var r in cv.References)
            {
                Add(With(r.Name, r.Relation), CvLineKind.Entry);
                Add(string.Join("  •  ", new[] { r.Phone, r.Email }.Where(s => !string.IsNullOrWhiteSpace(s))), CvLineKind.Small);
            }
        }
        return lines;
    }
}
