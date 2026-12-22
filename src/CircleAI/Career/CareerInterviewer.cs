#nullable enable

// CareerInterviewer.cs
//
// The interview over one person's record: what to ask now, where an answer goes, and how the CV stands.
//
// IN THE LIBRARY, AND NOT IN THE APP'S ANDROID HALF. It lived in a class only a phone could run, so no test had ever answered
// a question or looked at the CV that came out, and "skip", a second job and a comma in an amount had all been wrong since it
// was written (found 2026-12-17, by answering it as a manager with four years behind them). What a phone adds is a folder and
// a share sheet; everything that decides what is on the page is here, for any app to use and for a test to read.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CircleAI.Assistant;
using CircleAI.Documents;

namespace CircleAI.Career;

/// <summary>Asks, keeps the answers, and lays out the CV they make.</summary>
public sealed class CareerInterviewer
{
    private readonly string _path;

    // The section somebody asked to add to, until that one question has been answered.
    private volatile string? _about;

    /// <summary>Over the record at <paramref name="databasePath"/>, which is made when it is not there.</summary>
    public CareerInterviewer(string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        _path = databasePath;
    }

    /// <summary>
    /// Asks about one section next, whatever has been answered: "history", "skill", "education", "certification",
    /// "language" or "referee". Null goes back to the interview's own order.
    /// </summary>
    public void About(string? section) => _about = section;

    /// <summary>The question to ask now, or the closing line.</summary>
    public CareerStep Step()
    {
        using var store = Open();
        return Asking(store.Load()) is { } q
            ? new CareerStep(q.Ask, q.Why, q.Verify, Done: false) { Long = q.Long }
            // OUT OF QUESTIONS IS NOT THE END OF THE SCREEN. The document is the point, so the closing lines keep the person on it.
            : new CareerStep("That is everything I need", "Your CV is below. You can change it under You. Aim it at a job and there is a cover letter to go with it.", Verify: false, Done: true);
    }

    /// <summary>The question being answered now, or null when there is none.</summary>
    public InterviewQuestion? Question()
    {
        using var store = Open();
        return Asking(store.Load());
    }

    private InterviewQuestion? Asking(CareerProfile profile) => CareerInterview.About(_about, profile) ?? CareerInterview.Next(profile);

    /// <summary>
    /// Keeps an answer to the question being asked. "Skip", "none" and the like move on without keeping anything. What was
    /// kept is returned when its wording is worth helping with (<see cref="SkillArticulation.Applies"/>).
    /// </summary>
    public KeptAnswer? Answer(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;

        using var store = Open();
        var profile = store.Load();
        if (Asking(profile) is not { } q) return null;

        var job = q.Field is ProfileField.WorkOrganisation or ProfileField.WorkWhen or ProfileField.WorkDid ? CareerInterview.Unfinished(profile) : null;
        var declined = CareerInterview.IsDecline(text);
        if (declined) Pass(store, q.Field, job);
        else Keep(store, profile, q.Field, job, text);
        _about = null;
        return declined || !SkillArticulation.Applies(q.Field) ? null : new KeptAnswer(q.Ask, text.Trim(), CareerInterview.Key(q.Field, job));
    }

    /// <summary>Puts <paramref name="better"/> in place of an answer that was kept, because the person chose it.</summary>
    public void Reword(KeptAnswer kept, string better)
    {
        ArgumentNullException.ThrowIfNull(kept);
        if (string.IsNullOrWhiteSpace(better)) return;

        using var store = Open();
        var profile = store.Load();
        switch (FieldOf(kept))
        {
            case ProfileField.Headline: store.SaveIdentity(profile.Identity with { Headline = CareerAnswers.Role(better) }); break;
            case ProfileField.Summary:  store.SaveIdentity(profile.Identity with { Summary = better.Trim() }); break;
            case ProfileField.WorkDid:
                // Of the job it was said about, if that job is still there.
                if (profile.History.FirstOrDefault(h => CareerInterview.Key(ProfileField.WorkDid, h) == kept.Place) is { } job)
                    store.UpdateHistory(job with { Achievements = CareerAnswers.Sentences(better) });
                break;
            case ProfileField.Skills:
                // What that answer brought goes, and what it says now comes; the rest of the list is somebody else's answer.
                var before = CareerAnswers.Things(kept.Said);
                var rest = profile.Skills.Where(s => !before.Contains(s.Name, StringComparer.OrdinalIgnoreCase)).ToList();
                foreach (var gone in profile.Skills.Except(rest)) store.Remove("skill", gone.Id);
                foreach (var s in New(CareerAnswers.Things(better), rest.Select(s => s.Name))) store.AddSkill(new ProfileSkill(s));
                break;
        }
    }

    /// <summary>Which part of the CV a kept answer went to; null for a place this version does not know.</summary>
    internal static ProfileField? FieldOf(KeptAnswer kept) =>
        Enum.TryParse<ProfileField>(kept.Place.Split(':')[0], out var field) ? field : null;

    private void Pass(SqliteCareerStore store, ProfileField field, ProfileHistory? job)
    {
        if (_about is not null) return;                       // they changed their mind about adding one
        switch (field)
        {
            case ProfileField.FullName: return;               // a CV without a name is not one: this is the one thing it asks again
            case ProfileField.WorkOrganisation when job is not null:
                store.UpdateHistory(job with { Organisation = "", Formal = false }); return;   // "say skip if you worked for yourself"
            default: store.PassOver(CareerInterview.Key(field, job)); return;
        }
    }

    private static void Keep(SqliteCareerStore store, CareerProfile profile, ProfileField field, ProfileHistory? job, string text)
    {
        var id = profile.Identity;
        switch (field)
        {
            case ProfileField.FullName: store.SaveIdentity(id with { FullName = CareerAnswers.Name(text) }); break;
            case ProfileField.Phone:    store.SaveIdentity(id with { Phone = CareerAnswers.Fact(text) }); break;
            case ProfileField.Email:    store.SaveIdentity(id with { Email = CareerAnswers.Email(text) }); break;
            case ProfileField.Headline: store.SaveIdentity(id with { Headline = CareerAnswers.Role(text) }); break;
            case ProfileField.Location: store.SaveIdentity(id with { Location = CareerAnswers.Place(text) }); break;
            case ProfileField.Summary:  store.SaveIdentity(id with { Summary = text.Trim() }); break;

            case ProfileField.WorkRole:
                store.AddHistory(new ProfileHistory(CareerAnswers.Role(text)));
                // STARTED OVER: "that is all" was said about jobs that are no longer there.
                if (profile.History.Count == 0) store.AskAgain(nameof(ProfileField.WorkBefore));
                break;
            case ProfileField.WorkBefore:
                store.AddEarlierHistory(new ProfileHistory(CareerAnswers.Role(text)));
                break;
            case ProfileField.WorkOrganisation when job is not null:
                var employer = CareerAnswers.Employer(text);
                store.UpdateHistory(job with { Organisation = employer, Formal = employer.Length > 0 });
                break;
            case ProfileField.WorkWhen when job is not null:
                var (start, end) = CareerAnswers.When(text);
                store.UpdateHistory(job with { Start = start, End = end });
                break;
            case ProfileField.WorkDid when job is not null:
                store.UpdateHistory(job with { Achievements = CareerAnswers.Sentences(text) });
                break;

            case ProfileField.Skills:
                foreach (var s in New(CareerAnswers.Things(text), profile.Skills.Select(s => s.Name))) store.AddSkill(new ProfileSkill(s));
                break;
            case ProfileField.Certification:
                foreach (var c in New(CareerAnswers.Things(text), profile.Certifications.Select(c => c.Name))) store.AddCertification(new ProfileCertification(c));
                break;
            case ProfileField.Languages:
                foreach (var l in New(CareerAnswers.Tongues(text), profile.Languages.Select(l => l.Name))) store.AddLanguage(new ProfileLanguage(l));
                break;
            case ProfileField.Education:
                foreach (var e in CareerAnswers.Schooling(text)) store.AddEducation(e);
                break;
            case ProfileField.Reference:
            case ProfileField.AnotherReference:
                foreach (var r in CareerAnswers.Referees(text).Where(r => !profile.References.Any(h => h.Name.Equals(r.Name, StringComparison.OrdinalIgnoreCase))))
                    store.AddReference(r);
                // STARTED OVER, AS WITH THE JOBS: "nobody else" was said about people who are no longer there (AngelDust,
                // 2026-12-18 - her referees taken out under You, one given again, and a second never asked for).
                if (profile.References.Count == 0) store.AskAgain(nameof(ProfileField.AnotherReference));
                break;
        }
    }

    /// <summary>What is not there yet: said twice, it is still one skill.</summary>
    private static IEnumerable<string> New(IEnumerable<string> said, IEnumerable<string> have) =>
        said.Except(have, StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>The CV as it stands.</summary>
    public CvDocument Cv()
    {
        using var store = Open();
        return ProfileToCv.Render(store.Load());
    }

    /// <summary>How far along it is, in the screen's own words.</summary>
    public string Progress()
    {
        using var store = Open();
        var profile = store.Load();
        return CareerInterview.Next(profile) is null ? "Your CV is ready" : $"Your CV is {profile.Completeness() * 100:0}% there";
    }

    private SqliteCareerStore Open()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
        return new SqliteCareerStore(_path);
    }
}
