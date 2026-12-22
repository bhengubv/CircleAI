// JobSpecTailor.cs
//
// Aims the stored CV at a pasted advert, using the shared brain.

using CircleAI.Career;

namespace CircleAI.Assistant.Device;

/// <inheritdoc />
public sealed class JobSpecTailor : IJobSpecTailor
{
    private readonly IBrain _brain;

    /// <summary>Takes the app's one brain rather than loading its own.</summary>
    /// <remarks>
    /// The native screen used to build a session per advert and dispose it
    /// afterwards - a full model load and unload on the screen where somebody is
    /// waiting to see their CV rearranged.
    /// </remarks>
    public JobSpecTailor(IBrain brain) => _brain = brain;

    private static string StorePath => CareerInterviewHost.StorePath;

    // The CV as it was last aimed, for SaveAsync: what was read on the screen is what is sent.
    private volatile Aimed? _aimed;

    private sealed record Aimed(Documents.CvDocument Cv, long? SpecId, JobSpec Spec, IReadOnlyList<long> Facts)
    {
        public string Job => Spec.Title;
    }

    /// <summary>The advert's first line is the title unless it says otherwise - enough to tell two applications apart.</summary>
    private static JobSpec Read(string text)
    {
        var title = text.Split('\n')[0].Trim();
        return new JobSpec(title.Length > 60 ? title[..60] : title, null, text, Source: "typed");
    }

    // WHAT CHANGED AND WHY, in the person's own interest. They are about to put their name on it, so the reasoning is shown to
    // them rather than logged for us.
    private TailorResult Aim(CareerProfile profile, TailoringChoice choice, JobSpec spec, long? specId)
    {
        var cv = ProfileToCv.Render(profile, choice);
        _aimed = new Aimed(cv, specId, spec, ProfileTailoring.SelectedFacts(choice));
        return new TailorResult(true, string.Join("\n",
            choice.Reasoning,
            "",
            $"Work shown: {string.Join(", ", cv.Experience.Select(e => e.Title))}",
            $"Skills, the ones they ask for first: {string.Join(", ", cv.Skills)}",
            "",
            "Nothing here was invented — every line came from what you told me."));
    }

    /// <inheritdoc />
    public Task<TailorResult?> FirstLookAsync(string advert, CancellationToken ct = default) => Task.Run<TailorResult?>(() =>
    {
        var text = advert.Trim();
        if (text.Length < 20) return null;
        using var store = new SqliteCareerStore(StorePath);
        var profile = store.Load();
        if (profile.History.Count == 0) return null;
        var spec = Read(text);
        return Aim(profile, ProfileTailoring.ByWords(profile, spec), spec, specId: null);
    }, ct);

    /// <inheritdoc />
    public async Task<TailorResult> TailorAsync(
        string advert, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var text = advert.Trim();
        if (text.Length < 20)
            return new TailorResult(false, "Paste a bit more of the advert.");

        Directory.CreateDirectory(Path.GetDirectoryName(StorePath)!);
        using var store = new SqliteCareerStore(StorePath);
        var profile = store.Load();

        if (profile.History.Count == 0)
        {
            return new TailorResult(false,
                "Tell me about your work first — then I can aim it at a job.");
        }

        try
        {
            progress?.Report("Reading the advert…");

            var spec = Read(text);
            var specId = store.AddSpec(spec);

            // The question apart from the request, so that the service does not take a page of advert for something to think
            // over first (CareerArticulator).
            var prompt = ProfileTailoring.BuildPrompt(profile, spec with { Id = specId });
            var answer = await _brain.WorkAsync(prompt, $"Which of my skills does this job ask for: {spec.Title}", ct).ConfigureAwait(false);
            return Aim(profile, ProfileTailoring.Parse(answer, profile, spec), spec, specId);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return new TailorResult(false, $"Could not read that advert. {Trouble.Say(ex)}");
        }
    }

    /// <inheritdoc />
    public Task<string> SaveAsync(CancellationToken ct = default) => Task.Run(async () =>
    {
        if (_aimed is not { } aimed) return "Aim it at a job first.";
        var pdf = await CvFile.RenderAsync(aimed.Cv, ct).ConfigureAwait(false);
        using (var store = new SqliteCareerStore(StorePath)) store.Approve(aimed.SpecId, pdf, aimed.Facts);
        return await CvFile.SendAsync("Your CV", [(CvFile.NameOf(aimed.Cv, aimed.Job), pdf)], ct).ConfigureAwait(false);
    }, ct);

    // Who it is to, what it is about and how it is signed; the paragraphs are the person's to change.
    private static Documents.CoverLetter Letter(JobSpec spec)
    {
        using var store = new SqliteCareerStore(StorePath);
        return LetterWriter.Compose(store.Load(), spec, DateOnly.FromDateTime(DateTime.Now));
    }

    /// <inheritdoc />
    public Task<string?> LetterAsync(CancellationToken ct = default) =>
        Task.Run(() => _aimed is { } aimed ? LetterWriter.TextOf(Letter(aimed.Spec)) : null, ct);

    /// <inheritdoc />
    /// <remarks>
    /// A FAILURE IS NOT HIDDEN HERE, as it is for an offer nobody asked for (CareerArticulator): somebody pressed a button for
    /// this, and "it is good as it is" would not be true of a letter no brain has read.
    /// </remarks>
    public async Task<string?> WordLetterAsync(string letter, CancellationToken ct = default)
    {
        if (_aimed is not { } aimed || string.IsNullOrWhiteSpace(letter)) return null;
        var job = ProfileTailoring.ShortTitle(aimed.Job);
        var reply = await _brain.WorkAsync(LetterWriter.BuildPrompt(letter, job), $"Clearer words for my letter about: {job}", ct).ConfigureAwait(false);

        // NULL ONLY WHEN THE LETTER CAME BACK AS IT WAS: then "it is good as it is" is true. Words that cannot be offered - cut
        // off, half a letter, every figure changed - are a failure, and the screen says so (LetterWriter.SaidTheSame).
        if (LetterWriter.Parse(reply, letter) is { } better) return better;
        if (LetterWriter.SaidTheSame(reply, letter)) return null;
        throw new InvalidOperationException(LetterWriter.CouldNotWordIt);
    }

    /// <inheritdoc />
    public Task<string> SaveWithLetterAsync(string letter, CancellationToken ct = default) => Task.Run(async () =>
    {
        if (_aimed is not { } aimed) return "Aim it at a job first.";
        var pdf = await CvFile.RenderAsync(aimed.Cv, ct).ConfigureAwait(false);
        var page = await CvFile.RenderAsync(LetterWriter.WithText(Letter(aimed.Spec), letter), ct).ConfigureAwait(false);
        using (var store = new SqliteCareerStore(StorePath)) store.Approve(aimed.SpecId, pdf, aimed.Facts);
        return await CvFile.SendAsync("Your CV and cover letter",
            [(CvFile.NameOf(aimed.Cv, aimed.Job), pdf), (CvFile.LetterNameOf(aimed.Cv, aimed.Job), page)], ct).ConfigureAwait(false);
    }, ct);
}
