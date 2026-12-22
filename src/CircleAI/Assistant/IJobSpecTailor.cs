// IJobSpecTailor.cs
//
// Rearranging a CV to face a particular advert.

namespace CircleAI.Assistant;

/// <summary>What the tailoring produced, for the screen to show.</summary>
/// <param name="Ok">Whether it ran.</param>
/// <param name="Text">
/// The reasoning and the result, in the person's own interest. THEY ARE ABOUT TO
/// PUT THEIR NAME ON IT, so what changed and why is shown to them rather than
/// logged for us.
/// </param>
public sealed record TailorResult(bool Ok, string Text);

/// <summary>Aims an existing CV at a job advert.</summary>
/// <remarks>
/// NOTHING IS INVENTED. The model is asked which of the facts already in the
/// profile to lead with - it chooses ids, not words - so the output can only ever
/// be a reordering of what somebody actually said about themselves. A CV that
/// improves itself is a CV that lies in an interview.
/// </remarks>
public interface IJobSpecTailor
{
    /// <summary>
    /// What can be said about the advert at once, by its words alone; null when there is nothing to show before
    /// <see cref="TailorAsync"/> has run.
    /// </summary>
    Task<TailorResult?> FirstLookAsync(string advert, CancellationToken ct = default) => Task.FromResult<TailorResult?>(null);

    /// <summary>Read the advert and rearrange the CV behind it.</summary>
    /// <param name="advert">The pasted or shared job advert.</param>
    /// <param name="progress">Called with what it is doing, for the button.</param>
    Task<TailorResult> TailorAsync(
        string advert, IProgress<string>? progress = null, CancellationToken ct = default);

    /// <summary>Write out the CV as it was last aimed, offer to send it, and say where it went.</summary>
    /// <remarks>
    /// The screen said the CV would be rearranged and then only described the rearranged one: there was nothing to send
    /// (2026-12-17).
    /// </remarks>
    Task<string> SaveAsync(CancellationToken ct = default) => Task.FromResult("");

    /// <summary>
    /// The body of a cover letter for the job the CV was last aimed at, from what the person has told: paragraphs with a blank
    /// line between them, for them to read and change. Null when there is nothing to write one from.
    /// </summary>
    Task<string?> LetterAsync(CancellationToken ct = default) => Task.FromResult<string?>(null);

    /// <summary>The same letter in a brain's words, for the person to take or leave; null when it has nothing better.</summary>
    Task<string?> WordLetterAsync(string letter, CancellationToken ct = default) => Task.FromResult<string?>(null);

    /// <summary>Write out the aimed CV and the letter as the person left it, offer to send the two together, and say where they went.</summary>
    Task<string> SaveWithLetterAsync(string letter, CancellationToken ct = default) => Task.FromResult("");
}
