// LinkVerbs.cs
//
// The structured verbs a linked app can call beyond chat, and the scope each one
// needs. Kept next to the grant + turn types, portable and desktop-tested, so the
// client library and the CircleAI service share ONE definition of what a verb is
// and what it costs in trust.
//
// CHAT IS THE FLOOR; THESE ARE OPT-IN. Recall and remember reach the person's
// long-term memory (LinkScope.Memory); skills reach the full library
// (LinkScope.Skills). Discovery is the exception — it reads the honest capability
// manifest, which is the same for everyone and carries nothing private, so it
// rides the chat floor. The scope a verb needs is declared HERE, in one place, so
// the service can never under-ask by accident.

using System;
using System.Collections.Generic;

namespace CircleAI.Linking;

/// <summary>A structured request a linked app makes of the shared brain, beyond a chat turn.</summary>
public enum LinkVerb
{
    /// <summary>Read the person's long-term memory for a situation. Needs <see cref="LinkScope.Memory"/>.</summary>
    Recall,

    /// <summary>Hand the person's long-term memory what they said, for it to keep what is worth keeping. Needs <see cref="LinkScope.Memory"/>.</summary>
    Remember,

    /// <summary>Search or list the skill library. Needs <see cref="LinkScope.Skills"/>.</summary>
    Skills,

    /// <summary>List what Circle AI can do (the honest manifest). The chat floor is enough.</summary>
    Capabilities,

    // -- SETTING THE SERVICE UP, FROM THE APP -----------------------------------
    //
    // CircleAI has no screens. Every decision a person makes about it - which
    // models it holds, whether it can see as well as hear - has to arrive from an
    // app they can actually open. These five are that road.
    //
    // THE CHAT FLOOR IS ENOUGH FOR ALL OF THEM, deliberately. Three are pure
    // reads, and the two that act are driven by a person tapping "set it up" in an
    // app they have already approved; the service still applies its own metered-
    // connection rules to the download itself. A separate scope would mean a
    // second biometric sheet for something they just asked for by name.

    /// <summary>Whether the service can hold a conversation yet, and what it is waiting for.</summary>
    SetupReadiness,

    /// <summary>What still has to be fetched for full use, and how big each piece is.</summary>
    SetupPlan,

    /// <summary>What the service already holds, so a person can see what they have.</summary>
    SetupCensus,

    /// <summary>
    /// Begin fetching what <see cref="SetupPlan"/> lists. Returns at once.
    /// </summary>
    /// <remarks>
    /// IT CANNOT BLOCK AND IT MUST NOT TRY. A binder transaction is request and
    /// response on one thread, and this work runs for minutes over a phone network.
    /// So this starts it and answers immediately; <see cref="SetupProgress"/> is how
    /// the caller follows along. Pretending to stream would deadlock the binder
    /// thread for the whole download.
    /// </remarks>
    SetupStart,

    /// <summary>Where the run started by <see cref="SetupStart"/> has got to.</summary>
    SetupProgress,

    // -- THE SERVICE'S OWN SETTINGS ---------------------------------------------
    //
    // SAYING "OPEN CIRCLEAI" IS NOT AN ANSWER WHEN CIRCLEAI HAS NO LAUNCHER ICON.
    // The wake-phrase row told a person to open an app they cannot open - honest
    // about where the setting lives and useless as advice. A service with no screens
    // can only be configured from an app that has some, so its settings come across
    // the wire like everything else.

    /// <summary>The wake phrases for a language, each row [text, chosen, builtIn, quality, advice].</summary>
    WakePhrasesFor,

    /// <summary>Judge a typed phrase without adding it: one row of [added, quality, advice].</summary>
    WakePhraseCheck,

    /// <summary>Add a phrase for a language, unless it cannot work at all.</summary>
    WakePhraseAdd,

    /// <summary>Listen for this phrase from now on.</summary>
    WakePhraseChoose,

    /// <summary>Remove a phrase the person added. Built-in phrases stay.</summary>
    WakePhraseRemove,

    // -- LISTENING, AND WHAT THE SERVICE HOLDS ----------------------------------
    //
    // The last two rows that reported instead of controlling. "Answer to its name"
    // told the person to open CircleAI to turn listening on - the same unreachable
    // advice the wake phrase gave - and the abilities read "Nothing for this yet"
    // because the client, having no models, truthfully had nothing. Both answers
    // are about the SERVICE, so both come from it.

    /// <summary>What the resident listener is doing: one row of [state, status, hint].</summary>
    ResidentStatus,

    /// <summary>Start listening for the wake phrase. Same row shape as <see cref="ResidentStatus"/>.</summary>
    ResidentStart,

    /// <summary>Stop listening. Same row shape.</summary>
    ResidentStop,

    /// <summary>
    /// Start listening ONLY IF the owner had it on. Same row shape as
    /// <see cref="ResidentStatus"/>; returns Off without touching the microphone when
    /// they had it off.
    /// </summary>
    /// <remarks>
    /// THERE WAS NO RESUME VERB, SO EVERY LAUNCH OF THE APP SWITCHED LISTENING BACK
    /// ON. IResidentAssistant.ResumeAsync is documented to restore a choice and not
    /// make one - and the linked client had only <see cref="ResidentStart"/> to send,
    /// which reads no preference and writes "the owner wants this" on its way out. So
    /// MainLayout's first render, which calls ResumeAsync on every cold start, turned
    /// an explicit off back on; the Waking checkbox went on showing off, because it
    /// reads the stored setting, and the microphone was open behind it.
    /// <para>
    /// A verb of its own rather than a flag on ResidentStart, so a client that does
    /// not know it gets an unknown-verb failure it can fall back from, instead of a
    /// start it did not mean.
    /// </para>
    /// </remarks>
    ResidentResume,

    /// <summary>What this device can actually do: [title, blurb, state, bytes].</summary>
    Abilities,

    /// <summary>What Circle AI holds here: [label, size, regenerable], then a totals row.</summary>
    Footprint,

    /// <summary>
    /// What CircleAI is allowed to do here: [title, why, granted, runtime].
    /// </summary>
    /// <remarks>
    /// THE HOST HAS NO SCREENS, so nothing could ever show this. It holds the
    /// microphone, the foreground service and the biometric prompt, and the only
    /// place any of that was visible was Android's own app list - which a person
    /// has no reason to open for an app that never appears in a launcher.
    /// </remarks>
    Permissions,

    /// <summary>
    /// The last thing this device decided for itself, and a sequence number.
    /// </summary>
    /// <remarks>
    /// APPENDED, NEVER INSERTED. The verb is sent as its integer value, so a
    /// client built before this one keeps the meaning of every verb it knows -
    /// the same rule the census row's fifth field was added under.
    ///
    /// Two columns: the sequence number, then the sentence. A client speaks the
    /// sentence when the number it reads is higher than the number it last
    /// spoke, which is how a poll cannot miss a decision and cannot repeat one.
    ///
    /// Empty rows mean this run has decided nothing worth saying, which is the
    /// normal state of a phone that is simply working.
    /// </remarks>
    Verdict,

    // -- QUESTIONS AS RECORDS, AND THE SERVICE SAYING WHAT IT IS DOING ----------
    //
    // APPENDED, AND THEY TRAVEL BY NAME. LinkVerbCodec sends a verb as its enum
    // name (the remark on Verdict says integer; the codec has always sent the
    // name), so an older service answers "unknown verb" for every one of these -
    // which is exactly how a newer client learns to fall back to the blocking Ask.
    // Hello is the probe a client makes first.

    /// <summary>
    /// The handshake: one row [hello, protocol, versionCode, bootId, pid, verbs].
    /// Answered before authorisation - it says what this service speaks and nothing private.
    /// </summary>
    Hello,

    /// <summary>
    /// Accept a question. Returns at once with one ask row; the answer is followed with
    /// <see cref="AskStatus"/>. The same client request id from the same caller is the same ask.
    /// </summary>
    AskSubmit,

    /// <summary>One of this caller's asks: one ask row, with the answer text from the offset asked for.</summary>
    AskStatus,

    /// <summary>Withdraw one of this caller's asks: one ask row.</summary>
    AskCancel,

    /// <summary>This caller's recent asks, newest first: ask rows without their text.</summary>
    AskList,

    /// <summary>
    /// Readiness: the brain and every component, recent failures and the supported
    /// settings - or one [unchanged, seq] row when nothing changed since the caller's seq.
    /// </summary>
    Status,

    /// <summary>The service's own health, as [health, key, value] rows.</summary>
    Health,

    /// <summary>First party only: put the recorded questions to the brain and report each verdict.</summary>
    QualityRun,

    /// <summary>Stop the setup run started by <see cref="SetupStart"/>. Downloaded bytes are kept.</summary>
    SetupCancel,

    /// <summary>
    /// The vector for <see cref="LinkVerbRequest.Text"/> from the service's embedding model, as one
    /// <see cref="LinkEmbedRows"/> row (OPEN-GAPS A7): the model lives where the models live, and
    /// the app searches its own transcripts with what comes back.
    /// </summary>
    Embed,

    /// <summary>
    /// <see cref="LinkVerbRequest.Text"/> in another language, by the translation engine on the
    /// service's own brain: one <see cref="LinkTranslateRows"/> row. Arguments
    /// <see cref="LinkTranslateRows.ArgFrom"/> (optional) and <see cref="LinkTranslateRows.ArgTo"/>.
    /// </summary>
    /// <remarks>
    /// THE APP HAD NO WAY TO TRANSLATE. Its brain is the service's, and the link carried chat
    /// turns and nothing that said "these are words to translate" - so the Translate screen,
    /// on the phone, answered "Translating is not available in this app yet". This runs
    /// LlmTranslationEngine on the service's brain as a plain ask: queued like any question,
    /// with no persona and no notes in front of the engine's prompt.
    /// </remarks>
    Translate,

    // -- WOLVERINE, SEEN FROM AN APP (S6) ----------------------------------------
    //
    // The healing loop runs in the service, which has no screens, so what it fixed, what is
    // turned down and what waits for a person reached nobody: the sample's Wolverine screen
    // said "self-healing runs in CircleAI" and could show nothing more, for want of a verb.

    /// <summary>
    /// How the service is healing itself, as <see cref="LinkHealingRows"/>: one summary row, a row
    /// per switch, a row per knob in force, then the newest healing records - text-free of
    /// anything a person said.
    /// </summary>
    Healing,

    /// <summary>
    /// Change how the service heals itself, by named arguments (<see cref="LinkHealingRows"/>):
    /// the autonomy dial, the WolverineAPI reports on or off, one record marked handled, a
    /// self-check run, or - our own apps only - where reports are sent. Answers with the summary row.
    /// </summary>
    HealingSet,

    // -- SETTINGS, PREFERENCES AND WHAT IT CAN DO NOW (Step 4) ------------------
    //
    // THEIR OWN SCOPE, LinkScope.Settings, and a test fails if any verb falls through to the
    // chat floor by default: a setting changes what the service downloads and runs for every
    // app on the device, which is more than asking it a question.

    /// <summary>Every preference: rows of <see cref="LinkSettingsRows.Setting"/>.</summary>
    SettingsGet,

    /// <summary>
    /// Set one preference: <see cref="LinkVerbRequest.Query"/> is the key, <see cref="LinkVerbRequest.Text"/>
    /// the value. Answers with the preference's new row, or a failure saying why the value means nothing.
    /// </summary>
    SettingsSet,

    /// <summary>
    /// Switch one ability on or off: <see cref="LinkVerbRequest.Query"/> is its title (as the
    /// Abilities verb names it), <see cref="LinkVerbRequest.Text"/> "on" or "off". Returns at once
    /// with the ability's <see cref="LinkSettingsRows.CanDo"/> row; a download it starts is followed
    /// with <see cref="SetupProgress"/>.
    /// </summary>
    AbilitySet,

    /// <summary>
    /// What it can do right now, live: one <see cref="LinkSettingsRows.CanDo"/> row per ability, then
    /// a summary row with an empty title whose detail is the sentence to say.
    /// </summary>
    CanDoNow,

    /// <summary>
    /// First party only: the person has just passed the device lock in a foreground
    /// screen, so the brain's answers may leave the phone again this session. Carries
    /// nothing and reads nothing; it flips the <see cref="PersonGate"/> the egress verbs
    /// are held behind.
    /// </summary>
    /// <remarks>
    /// THE SERVICE CANNOT RAISE THE LOCK SCREEN ITSELF — a biometric sheet needs a
    /// foreground Activity — so the app head (or an app-link approval) does the proving
    /// and sends this. Appended, so an older service answers "unknown verb" and a newer
    /// client learns it is an older one; first party only, because a third-party app
    /// cannot vouch that the person is present.
    /// </remarks>
    Unlock,

    // -- WHAT AN APP COULD NOT REACH (2026-12-12) -------------------------------
    //
    // Found by reading the sample against the service: the service could free its scratch, list
    // its voices, fetch one, and write down a whole recording, and an app had no way to ask for
    // any of them - so "Free up space" freed nothing, the languages screen was empty, "Hear it"
    // refused, and every recording somebody picked came back "Nothing was said in that
    // recording". Appended, so an older service answers "unknown verb" and a newer app can say
    // what it cannot do there.

    /// <summary>Free the regenerable scratch: one row, the sentence saying what came back.</summary>
    Reclaim,

    /// <summary>Every voice this device could speak in: <see cref="LinkVoiceRows.Voice"/> rows of [tag, bytes, installed].</summary>
    Voices,

    /// <summary>
    /// Make sure the voice for <see cref="LinkVerbRequest.Query"/> (a language tag) is on the phone
    /// and opens, fetching it when it is not. Returns at once with one
    /// <see cref="LinkVoiceRows.Fetch"/> row; asking again is how the caller follows it.
    /// </summary>
    VoiceFetch,

    /// <summary>
    /// A recording sent with <see cref="LinkIpc.TransactRecording"/>, by its job id in
    /// <see cref="LinkVerbRequest.Query"/>: the job row, then - once it is written down - the text
    /// and the timed lines (<see cref="LinkRecordingRows"/>).
    /// </summary>
    RecordingStatus,

    /// <summary>Stop writing down a recording, by its job id: the job row.</summary>
    RecordingCancel,

    /// <summary>
    /// "Forget me" (2026-12-16): forget everything held about the person, for good - what they told the assistant, every
    /// question and answer, the pictures and recordings they sent, the words they taught it to say, and the conversation the
    /// brain is carrying on. One row for each thing that could not be deleted, as a person would say it; none when all of it is
    /// gone.
    /// </summary>
    /// <remarks>
    /// THE PERSON'S OWN APP ONLY, AND PAST THE DEVICE LOCK. There is one memory for every app on the phone, so this takes what
    /// was told through any of them. Appended: an older service answers "unknown verb", and the app says it could not.
    /// </remarks>
    Forget,
}

/// <summary>One structured call across the link. Flat and string-shaped for the Bundle hop.</summary>
/// <param name="Verb">Which verb.</param>
/// <param name="Query">Recall: the situation text. Skills: the search text (null lists all).</param>
/// <param name="Text">Remember: what was said.</param>
/// <param name="Subject">Remember: the situation key to file it under (optional).</param>
/// <param name="Limit">Recall: the most atoms to return.</param>
/// <param name="Args">
/// Named arguments for the verbs that need more than the four fields above (an ask's
/// request id, session, lane...). Travel as extra map keys, so an older side ignores
/// them. Keys are in <see cref="LinkAskRows"/>.
/// </param>
public sealed record LinkVerbRequest(
    LinkVerb Verb,
    string? Query = null,
    string? Text = null,
    string? Subject = null,
    int Limit = 5,
    IReadOnlyDictionary<string, string>? Args = null)
{
    /// <summary>One named argument, or null.</summary>
    public string? Arg(string key) =>
        Args is not null && Args.TryGetValue(key, out var value) ? value : null;
}

/// <summary>A row-shaped answer: zero or more rows, each a few string fields.</summary>
/// <remarks>
/// One reply type for every verb, so the wire has one shape to marshal and test.
/// The columns depend on the verb: recall = [text]; skills = [id, name];
/// capabilities = [id, status, summary]; remember returns Ok with no rows.
/// </remarks>
public sealed record LinkRowsReply(bool Ok, IReadOnlyList<IReadOnlyList<string>> Rows, string? Error, string? Reason = null)
{
    /// <summary>A successful reply carrying <paramref name="rows"/> (possibly empty).</summary>
    public static LinkRowsReply Success(IReadOnlyList<IReadOnlyList<string>> rows) => new(true, rows, null);

    /// <summary>A failed reply. <paramref name="error"/> says why.</summary>
    public static LinkRowsReply Failure(string error) =>
        new(false, Array.Empty<IReadOnlyList<string>>(), error);

    /// <summary>A failed reply carrying the typed <paramref name="reason"/> (an <see cref="EgressDenial"/> name).</summary>
    /// <remarks>
    /// A SEPARATE OVERLOAD, NOT AN OPTIONAL PARAMETER — <c>Failure</c> is passed as a method group
    /// (<c>Func&lt;string, LinkRowsReply&gt;</c>) to the transact helper, and that conversion binds
    /// only to a one-parameter member; the one-arg overload above preserves it.
    /// </remarks>
    public static LinkRowsReply Failure(string error, string? reason) =>
        new(false, Array.Empty<IReadOnlyList<string>>(), error, reason);
}

/// <summary>Where a verb's required scope is decided — once, so the service can't under-ask.</summary>
public static class LinkVerbs
{
    /// <summary>The scope a caller must hold for <paramref name="verb"/>.</summary>
    /// <remarks>
    /// THE CHAT FLOOR IS STILL THE ANSWER FOR A VERB THIS BUILD DOES NOT DECLARE - a client newer
    /// than the service - but every verb this build knows is declared below, and
    /// <c>LinkScopeGuardTests</c> fails the build of one that is not: a new verb that fell through
    /// to Chat would hand a setting to any app that may ask a question (Step 4).
    /// </remarks>
    public static LinkScope RequiredScope(LinkVerb verb) => DeclaredScope(verb) ?? LinkScope.Chat;

    /// <summary>The scope declared for <paramref name="verb"/>, or null when it has none.</summary>
    public static LinkScope? DeclaredScope(LinkVerb verb) => verb switch
    {
        LinkVerb.Recall       => LinkScope.Memory,
        LinkVerb.Remember     => LinkScope.Memory,
        LinkVerb.Skills       => LinkScope.Skills,
        LinkVerb.Capabilities => LinkScope.Chat,   // the manifest is not private

        // CHAT, AND NOT A HIGHER BAR ON PURPOSE. This says what the HOST is allowed
        // to do, not what the caller may do - refusing to answer it would leave a
        // person unable to see what is holding their microphone, which is the
        // opposite of protecting them.
        LinkVerb.Permissions  => LinkScope.Chat,

        // READING THE SETUP IS USING IT; STARTING IT SPENDS DATA. The three reads stay
        // on the chat floor. Starting and stopping a download is Setup, which our own
        // apps get without asking (same signing key) and a third party has to be
        // granted - "setup and model administration are first party" was the rule
        // stated for this service, and a Chat grant was enough to start gigabytes.
        LinkVerb.SetupReadiness => LinkScope.Chat,
        LinkVerb.SetupPlan      => LinkScope.Chat,
        LinkVerb.SetupCensus    => LinkScope.Chat,
        LinkVerb.SetupStart     => LinkScope.Setup,
        LinkVerb.SetupProgress  => LinkScope.Chat,
        LinkVerb.SetupCancel    => LinkScope.Setup,

        // Questions and the service's state are the chat floor: they are what "may
        // ask the assistant" means. Hello is answered before authorisation at all.
        LinkVerb.Hello      => LinkScope.None,
        LinkVerb.AskSubmit  => LinkScope.Chat,
        LinkVerb.AskStatus  => LinkScope.Chat,
        LinkVerb.AskCancel  => LinkScope.Chat,
        LinkVerb.AskList    => LinkScope.Chat,
        LinkVerb.Status     => LinkScope.Chat,
        LinkVerb.Health     => LinkScope.Chat,
        LinkVerb.QualityRun => LinkScope.ModelAdmin,

        // THE WAKE PHRASE IS WHAT THE MICROPHONE LISTENS FOR, so it is gated on Voice
        // rather than the chat floor: changing it changes what the service does with
        // an open microphone, which is a bigger thing than asking it a question.
        LinkVerb.WakePhrasesFor   => LinkScope.Voice,
        LinkVerb.WakePhraseCheck  => LinkScope.Voice,
        LinkVerb.WakePhraseAdd    => LinkScope.Voice,
        LinkVerb.WakePhraseChoose => LinkScope.Voice,
        LinkVerb.WakePhraseRemove => LinkScope.Voice,

        // Listening is the microphone, so it is Voice. What the service HOLDS is not
        // private - it is the same list the setup census gives - so the chat floor
        // covers reading it.
        LinkVerb.ResidentStatus => LinkScope.Voice,
        LinkVerb.ResidentStart  => LinkScope.Voice,
        LinkVerb.ResidentStop   => LinkScope.Voice,
        LinkVerb.ResidentResume => LinkScope.Voice,
        LinkVerb.Abilities      => LinkScope.Chat,
        LinkVerb.Footprint      => LinkScope.Chat,
        // The chat floor: it computes on text the caller sends and reads nothing of the person's.
        LinkVerb.Embed          => LinkScope.Chat,
        // The chat floor, and for the same reason: it asks the brain about the caller's own
        // text and reads nothing of the person's - which is what "may ask the assistant" means.
        LinkVerb.Translate      => LinkScope.Chat,

        // READING HOW THE SERVICE HEALS ITSELF is the chat floor, like Health: it is about the
        // service, and its rows carry nothing a person said. CHANGING IT administers the brain -
        // the dial decides whether it may step its own brain down - so it is ModelAdmin, and
        // first party only besides (FirstPartyOnly).
        LinkVerb.Healing        => LinkScope.Chat,
        LinkVerb.HealingSet     => LinkScope.ModelAdmin,

        // ONE SENTENCE THIS DEVICE WROTE ABOUT ITS OWN MODELS, cheap to poll: the chat floor, as it
        // always was - now said rather than reached by falling through.
        LinkVerb.Verdict        => LinkScope.Chat,

        // STEP 4: settings, preferences, an ability on or off, and what it can do right now.
        LinkVerb.SettingsGet    => LinkScope.Settings,
        LinkVerb.SettingsSet    => LinkScope.Settings,
        LinkVerb.AbilitySet     => LinkScope.Settings,
        LinkVerb.CanDoNow       => LinkScope.Settings,

        // THE PROOF THAT THE PERSON IS PRESENT, not a reach for their data. First party
        // only (FirstPartyOnly), otherwise the chat floor: it carries nothing and reads
        // nothing; it only re-opens the egress gate for this session.
        LinkVerb.Unlock         => LinkScope.Chat,

        // WHAT AN APP COULD NOT REACH (2026-12-12). Freeing the scratch changes what the service
        // holds for every app, as a setting does. Listing voices reads nothing private, as Abilities
        // does. Fetching a voice spends data, as setup does. A recording is the caller's own audio,
        // as the audio transaction is: Voice.
        LinkVerb.Reclaim         => LinkScope.Settings,
        LinkVerb.Voices          => LinkScope.Chat,
        LinkVerb.VoiceFetch      => LinkScope.Setup,
        LinkVerb.RecordingStatus => LinkScope.Voice,
        LinkVerb.RecordingCancel => LinkScope.Voice,

        // It empties what Recall reads and Remember writes. First party only besides (FirstPartyOnly).
        LinkVerb.Forget          => LinkScope.Memory,

        _                       => null,
    };

    /// <summary>
    /// Verbs only an app signed with the service's own key may call, whatever it was granted.
    /// </summary>
    /// <remarks>
    /// The quality run puts a fixed set of questions to the brain back to back; it is
    /// a test instrument, not a feature, and a third party has no business occupying
    /// the brain with it.
    /// </remarks>
    public static bool FirstPartyOnly(LinkVerb verb) =>
        verb is LinkVerb.QualityRun or LinkVerb.HealingSet or LinkVerb.Unlock or LinkVerb.Forget;

    /// <summary>
    /// Whether a verb produces an ANSWER or reads the person's own data — the output the
    /// <see cref="PersonGate"/> holds back until the person has passed the device lock.
    /// Setup, status, listening control, translating or embedding the caller's own text,
    /// writing down a recording the caller sent, the voices and the honest manifest are
    /// NOT egress: the engine's upkeep must run with nobody there to authenticate, and
    /// what comes back from the caller's own input is not the person's data leaving.
    /// DELETING THE PERSON'S DATA is held back the same way: nobody but them may do it.
    /// </summary>
    public static bool IsEgress(LinkVerb verb) => verb switch
    {
        LinkVerb.AskSubmit or LinkVerb.AskStatus or LinkVerb.AskList or LinkVerb.AskCancel => true,
        LinkVerb.Recall or LinkVerb.Forget => true,
        _ => false,
    };
}

/// <summary>The translate verb's arguments and its one row: <c>[translation, from, to]</c>.</summary>
public static class LinkTranslateRows
{
    /// <summary>Argument: BCP-47 of the text's language; absent or "auto" when not known.</summary>
    public const string ArgFrom = "from";

    /// <summary>Argument: BCP-47 of the language the text should come back in.</summary>
    public const string ArgTo = "to";

    /// <summary>The row for a translation.</summary>
    public static IReadOnlyList<string> Row(string translation, string? from, string to) =>
        new[] { translation ?? string.Empty, from ?? string.Empty, to ?? string.Empty };

    /// <summary>The translation a reply carries; empty when it carries none.</summary>
    public static string Translation(IReadOnlyList<IReadOnlyList<string>> rows) =>
        rows is { Count: > 0 } && rows[0] is { Count: > 0 } row ? row[0] ?? string.Empty : string.Empty;
}

/// <summary>A vector across the wire: one row of <c>[width, base64 of little-endian float32]</c>.</summary>
/// <remarks>
/// THE WIDTH TRAVELS WITH IT. A row of text with no width would decode a truncated vector as a
/// shorter one without complaint, and a search would then compare it against vectors of the
/// right length and fail somewhere far from here.
/// </remarks>
public static class LinkEmbedRows
{
    /// <summary>The row for a vector.</summary>
    public static IReadOnlyList<string> Row(ReadOnlySpan<float> vector)
    {
        var bytes = new byte[vector.Length * sizeof(float)];
        for (var i = 0; i < vector.Length; i++)
            System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(i * sizeof(float)), vector[i]);
        return new[] { vector.Length.ToString(System.Globalization.CultureInfo.InvariantCulture), Convert.ToBase64String(bytes) };
    }

    /// <summary>The vector a row carries; throws when the row and its width disagree.</summary>
    public static float[] Vector(IReadOnlyList<string> row)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (row.Count < 2 || !int.TryParse(row[0], System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var width))
            throw new FormatException("An embedding row is [width, base64].");
        var bytes = Convert.FromBase64String(row[1]);
        if (bytes.Length != width * sizeof(float))
            throw new FormatException($"An embedding row says {width} floats and carries {bytes.Length} bytes.");
        var vector = new float[width];
        for (var i = 0; i < width; i++)
            vector[i] = System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(i * sizeof(float)));
        return vector;
    }
}

/// <summary>
/// The wire shape of a setup row, in both directions.
/// </summary>
/// <remarks>
/// ONE REPLY TYPE, ROWS OF STRINGS, because that is what a Bundle carries cheaply
/// and what every other verb already uses. These helpers keep the column order in
/// ONE place: a service that writes [title, bytes] and a client that reads
/// [bytes, title] is a bug that compiles, ships, and shows somebody a 0-byte
/// download called "4831838208".
/// </remarks>
public static class LinkSetupRows
{
    /// <summary>Readiness: a single row of [stage, headline, caption, canTalk].</summary>
    public static IReadOnlyList<string> Readiness(
        string stage, string headline, string caption, bool canTalk)
        => new[] { stage, headline, caption, canTalk ? "1" : "0" };

    /// <summary>One plan item: [title, bytes].</summary>
    public static IReadOnlyList<string> PlanItem(string title, long bytes)
        => new[] { title, bytes.ToString(System.Globalization.CultureInfo.InvariantCulture) };

    /// <summary>One census row: [title, present, bytes, detail].</summary>
    /// <param name="have">
    /// Bytes already on disk. The FIFTH FIELD, added 2026-10-04 because a download
    /// that stopped halfway had nowhere to say so: a 22.8 GB model with 1.1 GB down
    /// crossed this link reporting present=0 and bytes=22.8 GB, identical to one
    /// nobody had ever started. The service measured it and could not send it.
    /// Appended rather than inserted, so an older reader simply ignores it.
    /// </param>
    public static IReadOnlyList<string> CensusRow(
        string title, bool present, long bytes, string detail, long have = 0)
        => new[]
        {
            title,
            present ? "1" : "0",
            bytes.ToString(System.Globalization.CultureInfo.InvariantCulture),
            detail,
            have.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };

    /// <summary>Progress: a single row of [index, count, title, fraction, remainingSeconds, phase].</summary>
    public static IReadOnlyList<string> Progress(
        int index, int count, string title, double fraction, double remainingSeconds, string phase)
        => new[]
        {
            index.ToString(System.Globalization.CultureInfo.InvariantCulture),
            count.ToString(System.Globalization.CultureInfo.InvariantCulture),
            title,
            fraction.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
            remainingSeconds.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
            phase,
        };

    /// <summary>One wake phrase: [text, chosen, builtIn, quality, advice].</summary>
    public static IReadOnlyList<string> WakePhrase(
        string text, bool chosen, bool builtIn, string quality, string advice)
        => new[] { text, chosen ? "1" : "0", builtIn ? "1" : "0", quality, advice };

    /// <summary>A verdict on a phrase: [added, quality, advice].</summary>
    public static IReadOnlyList<string> WakeVerdict(bool added, string quality, string advice)
        => new[] { added ? "1" : "0", quality, advice };

    /// <summary>The resident listener: [state, status, hint, heard].</summary>
    /// <remarks>
    /// HEARD IS A COUNTER, NOT AN EVENT, BECAUSE A BINDER CANNOT PUSH. The wake
    /// phrase fires in the service's process and there is no verb that calls back, so
    /// a client watching the wake screen had no way to learn it had been heard — the
    /// one thing somebody opens that screen to find out. A monotonic count turns the
    /// event into state: a client that sees the number go up knows it woke, without
    /// the service having to reach into it.
    /// </remarks>
    public static IReadOnlyList<string> Resident(
        string state, string status, string hint, int heard = 0)
        => new[]
        {
            state, status, hint,
            heard.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };

    /// <summary>One ability: [title, blurb, state, bytes, route].</summary>
    /// <remarks>
    /// THE ROUTE IS WHAT MAKES THE ROW DO ANYTHING, AND IT WAS DROPPED HERE.
    /// AbilityRow.TryRoute is how a screen tells "turn this on" from "fetch this":
    /// the Waking row is the one ability whose button starts a listener rather than
    /// a download, and the screen decides which by reading the route. Four columns
    /// left it null on the far side, so a linked client sent every Waking tap down
    /// the download path — a 548 MB setup run for a bundle already on the phone,
    /// after which the row still read "Turn on" because nothing had been started.
    /// <para>
    /// Empty for an ability the serving head has no screen for, which is already
    /// what TryRoute means — see IDeviceFacts: "a row that looks tappable and does
    /// nothing is worse than a plain one".
    /// </para>
    /// <para>
    /// SWITCHABLE IS THE SIXTH COLUMN, APPENDED (2026-12-12): whether the person may switch the
    /// ability off. The service knows - the brain's own abilities stay on, and an ability that
    /// needs no model has nothing to stop fetching - and an app that guessed would draw a
    /// "Turn off" that always comes back refused. An older service sends five columns, which
    /// reads as not switchable: no button, rather than a dead one.
    /// </para>
    /// </remarks>
    public static IReadOnlyList<string> Ability(
        string title, string blurb, string state, long? bytes, string? route = null, bool switchable = false)
        => new[]
        {
            title, blurb, state,
            bytes?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty,
            route ?? string.Empty,
            switchable ? "1" : "0",
        };

    /// <summary>One permission: [title, why, granted, runtime].</summary>
    public static IReadOnlyList<string> Permission(
        string title, string why, bool granted, bool runtime)
        => new[] { title, why, granted ? "1" : "0", runtime ? "1" : "0" };

    /// <summary>One storage line: [label, size, regenerable].</summary>
    public static IReadOnlyList<string> Storage(string label, string size, bool regenerable)
        => new[] { label, size, regenerable ? "1" : "0" };

    /// <summary>Read a column, or a default when the row is short or the text will not parse.</summary>
    /// <remarks>
    /// A SHORT ROW IS A VERSION SKEW, NOT A CRASH. The two apps are installed and
    /// updated separately, so an older service will one day answer a newer client.
    /// Every read here tolerates a missing column rather than throwing across the
    /// link, because a setup screen that cannot render is worse than one missing a
    /// number.
    /// </remarks>
    public static string Text(IReadOnlyList<string> row, int at, string fallback = "")
        => row is not null && at < row.Count && row[at] is not null ? row[at] : fallback;

    /// <summary>Read a column as a long.</summary>
    public static long Number(IReadOnlyList<string> row, int at, long fallback = 0)
        => long.TryParse(Text(row, at), System.Globalization.NumberStyles.Integer,
                         System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : fallback;

    /// <summary>Read a column as a double.</summary>
    public static double Fraction(IReadOnlyList<string> row, int at, double fallback = 0)
        => double.TryParse(Text(row, at), System.Globalization.NumberStyles.Float,
                           System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : fallback;

    /// <summary>Read a column as a flag: "1" is true and everything else is false.</summary>
    public static bool Flag(IReadOnlyList<string> row, int at)
        => Text(row, at) == "1";
}
