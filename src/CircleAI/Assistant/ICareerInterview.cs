// ICareerInterview.cs
//
// The CV interview: one question at a time, and the document it builds.

namespace CircleAI.Assistant;

/// <summary>Where the interview has got to.</summary>
/// <param name="Question">What to ask now, or the closing line when done.</param>
/// <param name="Why">
/// Why it is being asked. Anything that asks about your employment deserves a
/// reason.
/// </param>
/// <param name="Verify">
/// Whether the answer must be read back before it is kept - names, numbers and
/// places, where mishearing does real damage. A mis-heard surname is worse than a
/// blank one.
/// </param>
/// <param name="Done">
/// True when the script is finished. NOT the end of the screen: the document is
/// the point, so the screen stays on it and offers what comes next.
/// </param>
public sealed record CareerStep(string Question, string Why, bool Verify, bool Done)
{
    /// <summary>Whether the answer is more than a line, so that the box for it has room to read what was written.</summary>
    public bool Long { get; init; }
}

/// <summary>An answer that has been kept, and whose wording may still be helped with.</summary>
/// <param name="Question">The question it answered.</param>
/// <param name="Said">The person's own words.</param>
/// <param name="Place">Where it was put, for <see cref="ICareerInterview.RewordAsync"/>. Nothing a screen shows.</param>
public sealed record KeptAnswer(string Question, string Said, string Place);

/// <summary>How a line of the rendered CV should be set.</summary>
public enum CvLineKind
{
    /// <summary>The person's name, at the top.</summary>
    Name,

    /// <summary>The one-line headline under the name.</summary>
    Headline,

    /// <summary>Contact details, or any small print.</summary>
    Small,

    /// <summary>A section heading - WORK, SKILLS, EDUCATION.</summary>
    Section,

    /// <summary>A job title or qualification.</summary>
    Entry,

    /// <summary>Ordinary text.</summary>
    Body,

    /// <summary>Vertical space between sections.</summary>
    Gap,

    /// <summary>The skills, each as large as it counts (<see cref="CvLine.Words"/>).</summary>
    Cloud,
}

/// <summary>One line of the CV preview.</summary>
public sealed record CvLine(string Text, CvLineKind Kind)
{
    /// <summary>The words of a <see cref="CvLineKind.Cloud"/>, with how large each is drawn; empty for every other line.</summary>
    public IReadOnlyList<CvWord> Words { get; init; } = [];
}

/// <summary>One word of the skills cloud.</summary>
/// <param name="Text">The skill.</param>
/// <param name="Weight">How large it is drawn, from 1 to 3.</param>
public sealed record CvWord(string Text, int Weight);

/// <summary>Runs the CV interview and renders the document it produces.</summary>
public interface ICareerInterview
{
    /// <summary>
    /// Ask about one section next, whatever has been answered: "history", "skill", "education", "certification",
    /// "language" or "referee". Null goes back to the interview's own order.
    /// </summary>
    Task AboutAsync(string? section, CancellationToken ct = default) => Task.CompletedTask;

    /// <summary>The question to ask now.</summary>
    Task<CareerStep> StepAsync(CancellationToken ct = default);

    /// <summary>
    /// Store an answer and move on. A declined answer advances without storing.
    /// </summary>
    Task AnswerAsync(string text, CancellationToken ct = default);

    /// <summary>
    /// Store an answer and move on, as <see cref="AnswerAsync"/> does. What was kept comes back when its wording is worth
    /// helping with; null for a fact - a name, a number, a date - and for an answer that was declined.
    /// </summary>
    async Task<KeptAnswer?> KeepAsync(string text, CancellationToken ct = default)
    {
        await AnswerAsync(text, ct).ConfigureAwait(false);
        return null;
    }

    /// <summary>Put other words in place of an answer that was kept, because the person chose them.</summary>
    Task RewordAsync(KeptAnswer kept, string better, CancellationToken ct = default) => Task.CompletedTask;

    /// <summary>The CV as it currently stands, ready to lay out.</summary>
    Task<IReadOnlyList<CvLine>> PreviewAsync(CancellationToken ct = default);

    /// <summary>How far along the CV is, in the screen's own words.</summary>
    Task<string> ProgressAsync(CancellationToken ct = default);

    /// <summary>Write the CV out, and say where it went.</summary>
    Task<string> SaveAsync(CancellationToken ct = default);
}
