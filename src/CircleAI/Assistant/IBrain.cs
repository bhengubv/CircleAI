// IBrain.cs
//
// The thing that answers.

namespace CircleAI.Assistant;

/// <summary>One line of a conversation.</summary>
/// <param name="Mine">True when the person said it, false when the phone did.</param>
/// <param name="Text">What was said.</param>
public sealed record Utterance(bool Mine, string Text);

/// <summary>Whether this head can answer, and why not when it cannot.</summary>
/// <param name="Ready">True when a turn can actually be run.</param>
/// <param name="Detail">
/// What is missing, in a sentence a person can act on. "Answering needs a 548 MB
/// model" tells somebody what to do; "not ready" does not.
/// </param>
public sealed record BrainState(bool Ready, string Detail);

/// <summary>Runs a turn of conversation on whichever head is hosting the UI.</summary>
/// <remarks>
/// ONE SESSION, NOT ONE PER SCREEN. Loading a model is expensive enough that a
/// screen which builds its own and disposes it afterwards spends a full load and
/// unload on every question - which is what the job-spec screen used to do, on the
/// screen where somebody is waiting. The answer to two copies is one copy, not a
/// copy loaded and thrown away each time.
/// </remarks>
public interface IBrain
{
    /// <summary>Whether a turn can be run right now.</summary>
    Task<BrainState> StateAsync(CancellationToken ct = default);

    /// <summary>
    /// Ask, and stream the answer as it arrives.
    /// </summary>
    /// <param name="prompt">What to ask.</param>
    /// <param name="token">
    /// Called with each fragment as it is produced. STREAMING IS NOT DECORATION:
    /// on a phone the first word can be seconds away and the whole answer much
    /// longer, and a screen that shows nothing until the end is indistinguishable
    /// from one that has hung.
    /// </param>
    Task<string> AskAsync(
        string prompt, Action<string>? token = null, CancellationToken ct = default);

    /// <summary>
    /// Ask, with the question the person asked given apart from <paramref name="prompt"/>, which may
    /// carry more than it.
    /// </summary>
    /// <param name="prompt">What the model reads: the question, and anything this app put in front of it.</param>
    /// <param name="question">The question alone, as the person asked it; null when the prompt is only that.</param>
    /// <param name="token">Called with each fragment as it is produced.</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>
    /// THE FRAMING IS NOT THE QUESTION (2026-12-16). A Services tile puts its subject's paragraph in
    /// front of what somebody types, and that whole text was all the service was given. On the P30
    /// "I have a health question" arrived as 449 characters: it was weighed as a hard one, thought
    /// about, and answered after 75 seconds with a sentence about safety guidelines - where the
    /// service, shown the question, asks for it at once.
    /// <para>
    /// A DEFAULT that ignores the question, so a head that has nothing to do with it - and every
    /// test fake - needs no change; the linked brain hands it to the service.
    /// </para>
    /// </remarks>
    Task<string> AskAsync(string prompt, string? question, Action<string>? token = null, CancellationToken ct = default)
        => AskAsync(prompt, token, ct);

    /// <summary>
    /// A piece of work with words that this app needs done - a line worded better, a choice from a list - and that is no part
    /// of the conversation. Throws when it could not be done.
    /// </summary>
    /// <param name="prompt">The whole request, as the model reads it.</param>
    /// <param name="about">What it is about, in a few words, for how hard it is to be judged by. Never shown to anybody.</param>
    /// <param name="ct">Takes it back.</param>
    /// <remarks>
    /// NOBODY SAID IT, SO IT IS NOT IN THE CHAT (2026-12-17). The CV's requests went the way a typed question goes: in the same
    /// conversation, and remembered as something the person was still owed an answer to. On AngelDust the next thing the chat
    /// showed was "You help someone put THEIR OWN words onto a CV. Rules: ...", in the person's own bubble. And a refusal is
    /// thrown, not returned: "CircleAI could not answer." is not a clearer way to say what somebody did for a living.
    /// <para>
    /// A DEFAULT that asks as any question is asked, for a head with no conversation to keep it out of, and every test fake.
    /// </para>
    /// </remarks>
    Task<string> WorkAsync(string prompt, string about, CancellationToken ct = default) => AskAsync(prompt, about, token: null, ct);

    /// <summary>Answer a question about an image.</summary>
    /// <remarks>
    /// Its own method rather than a flag on <see cref="AskAsync(string, Action{string}?, CancellationToken)"/>, because
    /// whether the phone can SEE is a separate selection decision from whether it
    /// can answer - a device may have a chat model and no vision model, and that
    /// has to be reportable rather than discovered by catching an exception thrown
    /// deep inside a session.
    /// </remarks>
    Task<string> SeeAsync(
        string question, byte[] image,
        Action<string>? token = null, CancellationToken ct = default);

    /// <summary>
    /// The longest edge a picture should have before it is handed to SeeAsync.
    /// </summary>
    /// <summary>
    /// Answer a question that needs a tool, running the tool and answering from
    /// its result.
    /// </summary>
    /// <remarks>
    /// THE SECOND PASS, AND WITHOUT IT THE PHONE READS JSON ALOUD.
    /// <para>
    /// AskAsync streams from the raw generator, which does NOT execute tools - so
    /// when the model decides to search, the call arrives as ordinary text and is
    /// spoken verbatim. Somebody asked for the weather and heard a line of JSON.
    /// </para>
    /// <para>
    /// Streaming is still right for the great majority of turns, which need no
    /// tool at all: it is what gets sound out early. So the caller streams,
    /// notices a tool call with <see cref="ToolCall.Looks(string)"/>, says none of
    /// it, and re-runs the turn through here. Two passes, but only for the turns
    /// that genuinely reach the world.
    /// </para>
    /// <para>
    /// NOT STREAMED, deliberately: the tool has to run before there is anything
    /// true to say, so there is nothing to emit early.
    /// </para>
    /// <para>
    /// A head with no tools may return the empty string, which tells the caller
    /// to keep whatever the first pass produced.
    /// </para>
    /// </remarks>
    Task<string> AskWithToolsAsync(string prompt, CancellationToken ct = default);

    /// <summary>
    /// The tool pass, told the RAW question (not the composed prompt) so the engine
    /// can run a tool the 0.6B will not ask for itself — a battery or live-web
    /// question, recognised by <see cref="ToolIntent"/>.
    /// </summary>
    /// <remarks>
    /// A DEFAULT that ignores the question and behaves exactly like the pass above,
    /// so a head that does not route deterministically — and every test fake —
    /// needs no change; the phone (DeviceBrain) overrides it.
    /// </remarks>
    Task<string> AskWithToolsAsync(string prompt, string? question, CancellationToken ct = default)
        => AskWithToolsAsync(prompt, ct);

    /// <summary>
    /// Say <paramref name="text"/> in another language: the translation only, no preamble.
    /// </summary>
    /// <param name="text">What was said.</param>
    /// <param name="fromTag">BCP-47 of its language; empty or "auto" when not known.</param>
    /// <param name="toTag">BCP-47 of the language it should come back in.</param>
    /// <param name="ct">Cancels the translation.</param>
    /// <remarks>
    /// THE ENGINE'S PROMPT, ON THIS BRAIN - never one a capability writes for itself. A DEFAULT
    /// that runs LlmTranslationEngine over this brain (<see cref="BrainTranslation"/>), so every
    /// head and every test fake translates without change; the linked brain overrides it with
    /// the service's translate verb, which runs the same engine on the service's brain as a
    /// plain ask - no persona, no notes - where this default can only ask a turn.
    /// </remarks>
    Task<string> TranslateAsync(string text, string? fromTag, string toTag, CancellationToken ct = default)
        => BrainTranslation.TranslateAsync(this, text, fromTag, toTag, ct);

    /// <remarks>
    /// ASKED, NOT ASSUMED, BECAUSE A SECOND COPY OF THIS NUMBER IS THE BUG THIS
    /// REPO KEEPS FINDING. The value belongs to the inference side - MNN logs the
    /// bundle's own <c>image_size</c> when it loads one - and the shared UI cannot
    /// reference that assembly: CircleAI.Assistant has zero project references
    /// on purpose, because a browser loads it.
    /// <para>
    /// So the contract carries the question and each head answers from what it
    /// actually has. A screen that resizes to a number typed into its own markup
    /// is a screen that will still be sending 1024 the day the models want 512.
    /// </para>
    /// <para>
    /// A head with no vision may return 0, which means "do not resize" - there is
    /// nothing to resize FOR.
    /// </para>
    /// </remarks>
    int MaxImageEdge { get; }

    /// <summary>
    /// Questions this app asked whose answers arrived while nobody was watching - the
    /// screen was left, the app was closed, the service restarted - each once.
    /// </summary>
    /// <remarks>
    /// A DEFAULT OF NONE, so an in-process brain (which loses nothing it was not
    /// already holding) and every test fake need no change. The linked brain answers
    /// from the service, where an accepted question is a record that outlives the app.
    /// </remarks>
    Task<IReadOnlyList<(string Question, string Answer)>> CollectUnseenAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<(string Question, string Answer)>>(Array.Empty<(string, string)>());
}
