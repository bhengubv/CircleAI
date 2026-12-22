// CareerInterviewHost.cs
//
// The CV interview on this device: CircleAI.Career's interviewer over this phone's own file, and the phone's share sheet.
//
// NOTHING IS DECIDED HERE. What to ask, where an answer goes and what the CV says are CareerInterviewer's, which runs - and is
// tested - on any machine. Deciding any of it here gave two apps two interviews, and no test either of them.

using CircleAI.Career;

namespace CircleAI.Assistant.Device;

/// <inheritdoc />
public sealed class CareerInterviewHost : ICareerInterview
{
    /// <summary>The one record this phone keeps of somebody's work, which the profile screen reads and corrects too.</summary>
    internal static string StorePath => Path.Combine(AppPaths.Data, "CircleAI", "career.db");

    private readonly CareerInterviewer _interviewer = new(StorePath);

    /// <inheritdoc />
    public Task AboutAsync(string? section, CancellationToken ct = default)
    {
        _interviewer.About(section);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<CareerStep> StepAsync(CancellationToken ct = default) => Task.Run(_interviewer.Step, ct);

    /// <inheritdoc />
    public Task AnswerAsync(string text, CancellationToken ct = default) => KeepAsync(text, ct);

    /// <inheritdoc />
    public Task<KeptAnswer?> KeepAsync(string text, CancellationToken ct = default) => Task.Run(() => _interviewer.Answer(text), ct);

    /// <inheritdoc />
    public Task RewordAsync(KeptAnswer kept, string better, CancellationToken ct = default) => Task.Run(() => _interviewer.Reword(kept, better), ct);

    /// <inheritdoc />
    public Task<IReadOnlyList<CvLine>> PreviewAsync(CancellationToken ct = default) =>
        Task.Run(() => ProfileToCv.Lines(_interviewer.Cv()), ct);

    /// <inheritdoc />
    public Task<string> ProgressAsync(CancellationToken ct = default) => Task.Run(_interviewer.Progress, ct);

    /// <inheritdoc />
    public Task<string> SaveAsync(CancellationToken ct = default) => Task.Run(async () =>
    {
        var cv = _interviewer.Cv();
        var pdf = await CvFile.RenderAsync(cv, ct).ConfigureAwait(false);

        // RECORDED, so the CV that was sent is the one that can be shown again.
        using (var store = new SqliteCareerStore(StorePath)) store.Approve(specId: null, pdf, []);

        return await CvFile.SendAsync("Your CV", [(CvFile.NameOf(cv), pdf)], ct).ConfigureAwait(false);
    }, ct);
}
