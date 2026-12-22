// AssistantPersona.cs
//
// The one copy of what Circle AI is and what it will do.
//
// THE PATH THAT ANSWERS HAD NO PERSONA AT ALL. This text lived as a private
// constant inside CircleAISession, which is the hybrid app's own session - and
// the app holds no model any more. Every question now travels app -> link ->
// CircleNeuronService -> AIService, built from CircleAIService's OptionsFactory,
// and that factory never set AIOptions.SystemPrompt. So the brain that actually
// replies was running on the SDK's bare default, "You are B!, a helpful
// on-device assistant" - the internal name, and nothing else.
//
// Measured on a P30 on 2026-10-02. Asked "what can you do?" it answered
//
//     "I'm Qwen3.5, the latest version of Alibaba's multimodal large language
//      model (Qwen)"
//
// and listed Qwen's abilities, part of it in Chinese. Not a model failure: no
// one had told it who it was. Every rule tuned into the text below - answer
// plainly, never invent, you are a tool and not a person - was being written for
// a code path nothing reaches.
//
// ONE OWNER, HERE, because CLAUDE.md's standing rule is that one fact with two
// owners ends up with two answers, and this is the fact the whole product speaks
// in. CircleAI.Assistant has zero project references on purpose, and a string
// needs none; both the session and the service head can see it.

namespace CircleAI.Assistant;

/// <summary>Who the assistant is, in the words it is given before every turn.</summary>
public static class AssistantPersona
{
    /// <summary>
    /// What this phone will do for you, in one sentence it always has.
    /// </summary>
    /// <remarks>
    /// A SENTENCE, NOT A RETRIEVAL. "What can you do?" is every word a stopword -
    /// SearchTerms.Significant returns nothing for it - so there is no subject to
    /// search on and no index can answer it. CircleAI's manifest only ever
    /// answered it by accident: one of its nineteen entries, self.knowledge,
    /// happens to contain that phrase word for word in its description, so a
    /// whole-query substring match found it. A phone keyboard autocorrecting "do"
    /// to "doo" was enough to drop it to nothing.
    ///
    /// AND THE ENTRY IT FOUND WAS THE WORST ONE TO FIND. self.knowledge is the
    /// meta-entry ABOUT being honest; four fifths of its body is Limits - "not
    /// yet", "partial", "NOT re-Measured". Handed that, the 0.8B answered "there
    /// isn't much useful information available for me due to technical
    /// constraints". It summarised the caveats, because the caveats were what it
    /// was given.
    ///
    /// ONLY WHAT THE APP ALREADY CLAIMS ON ITS OWN SCREENS - the three tabs (Tap
    /// n Talk, Translate, Transcribe) and the four claims on "What it can do".
    /// Nothing here that a person cannot go and use. Vision is deliberately
    /// absent: the manifest can still answer a question that actually names it,
    /// which is what retrieval is good for.
    ///
    /// ONE SENTENCE BECAUSE IT IS PREFIX-CACHED AND PAID FOR ON EVERY TURN, in
    /// front of a 0.8B with a small window.
    /// </remarks>
    public const string CanDo =
        "You run on this phone and work with no signal: you answer questions, " +
        "write and summarise, translate, transcribe what you hear, speak your " +
        "answers out loud, and remember what you are told.";

    /// <summary>The same sentence, in the words it would use to say it.</summary>
    /// <remarks>
    /// TWO FORMS BECAUSE THEY DO TWO JOBS. CanDo is addressed TO the model, in a
    /// system prompt that speaks to it as "you"; this one is the answer the
    /// person hears, so it is first person and reads aloud. Rewriting pronouns at
    /// runtime would be a clever way to get one of them subtly wrong.
    ///
    /// KEPT HONEST BY A TEST, not by discipline: AssistantPersonaTests asserts
    /// both name the same capabilities, so neither can quietly grow a claim the
    /// other does not make. That is the whole risk of a second copy, and it is
    /// the risk worth taking over pronoun surgery.
    ///
    /// AND IT IS SPOKEN, not just shown. The wake turn hands this to the voice
    /// with the screen off, so it has to be a sentence somebody can follow by
    /// ear - no markdown, no list, no ids.
    /// </remarks>
    public const string CanDoSpoken =
        "I run on this phone and work with no signal: I answer questions, " +
        "write and summarise, translate, transcribe what you hear, speak my " +
        "answers out loud, and remember what you tell me.";

    /// <summary>What it says the moment it hears its name.</summary>
    /// <remarks>
    /// A TONE IS NOT AN ANSWER. Waking already played one - 345 ms of beep, measured
    /// on a P30 on 2026-10-03 - and a person who said "Hey B" to that phone still had
    /// no idea whether they had been heard. They waited, which is exactly right,
    /// because that is how every assistant they have ever used behaves: you say the
    /// name, it answers, THEN you ask. The turn meanwhile sat for fifteen seconds
    /// waiting for a question, collected 0.32 seconds of speech, timed out and said
    /// nothing. The model was backwards - it wanted the question before it had told
    /// anybody it was listening.
    ///
    /// SPOKEN, NOT BEEPED, because the screen is off. There is no light ring and no
    /// waveform on a locked phone; the voice is the whole interface, so the
    /// acknowledgement has to be in it. The tone stays as well - it is instant and
    /// costs nothing, and it covers the gap while this is synthesised.
    ///
    /// ONE WORD, because it is paid for in latency on every single wake, and a
    /// greeting that takes a second to speak is worse than the beep it replaced.
    /// </remarks>
    public const string Greeting = "Hi.";

    /// <summary>The other ways it says hello, in turn with <see cref="Greeting"/>.</summary>
    public static readonly string[] OtherGreetings = ["Yes?", "I'm listening."];

    /// <summary>What it says to a timer or an alarm it cannot set.</summary>
    public const string NoTimersYet = "I can't set timers or alarms yet.";

    /// <summary>What it says to a reminder it cannot keep.</summary>
    public const string NoRemindersYet = "I can't set reminders yet.";

    /// <summary>What it says when asked to play something.</summary>
    public const string NoMusicYet = "I can't play music yet.";

    /// <summary>What it says when asked to call or message somebody.</summary>
    public const string NoMessagesYet = "I can't make calls or send messages yet.";

    /// <summary>What it says when asked to change something on the phone.</summary>
    public const string NoSettingsYet = "I can't change the phone's settings yet.";

    /// <summary>What it says to "stop" and "never mind".</summary>
    public const string LeftIt = "Okay.";

    /// <summary>What it says to thanks.</summary>
    public const string Welcome = "You're welcome.";

    /// <summary>What it says in place of code, which it has written but will not read out.</summary>
    public const string CodeLeftOut = "That's code, so it won't read well out loud.";

    /// <summary>What it says when the answer was something it cannot do from here.</summary>
    public const string CannotDoThatYet = "I can't do that from here yet.";

    /// <summary>What it says when it greeted somebody and heard nothing back.</summary>
    /// <remarks>
    /// THE SECOND HALF OF THE SAME DEFECT. Saying hello and then going silent for
    /// fifteen seconds leaves a person exactly where the tone left them - unsure
    /// whether it is still listening, gave up, or broke. It closes the turn out loud.
    /// </remarks>
    public const string NothingHeard = "I did not catch that.";

    /// <summary>What it says when what it heard was a sound, not words.</summary>
    /// <remarks>
    /// "(Bell)" WAS PUT TO THE MODEL AS A QUESTION. Whisper writes the sounds it hears
    /// as annotations - (Bell), [Music], *laughs* - and on the P30 the brain answered
    /// "(Bell)" with "I am ready for further questions when prompted." A sound is not
    /// a question; asking again is the only honest reply.
    /// </remarks>
    public const string DidNotCatchThat = "Sorry, I didn't catch that. Could you say it again?";

    /// <summary>What it says when asked for something live it cannot see.</summary>
    /// <remarks>
    /// IT INVENTED THE WEATHER. Asked the temperature in Tokushima, the 0.8B said
    /// "twenty five degrees" - a number with nothing behind it, said with the same
    /// confidence as a fact. This phone has no weather source; saying so is the answer.
    /// </remarks>
    public const string NoLiveData = "I can't see live weather or news from this phone, so I can't tell you that right now.";

    /// <summary>What it says to somebody who has a question but has not asked it yet.</summary>
    /// <param name="kind">"health" in "I have a health question", or null.</param>
    /// <param name="about">What it is about, already said back in the second person, or null.</param>
    public static string AskForIt(string? kind, string? about) =>
        !string.IsNullOrWhiteSpace(about) ? $"Sure. What's your question about {about}?"
        : !string.IsNullOrWhiteSpace(kind) ? $"Sure. What's your {kind} question?"
        : "Sure. What's your question?";

    /// <summary>What it says to "Help me deal with a government office": ask what it is.</summary>
    /// <param name="what">The thing they need help with, already said back ("the government office").</param>
    public static string AskWhatTheyNeed(string what) => $"Sure. What do you need to sort out with {what}?";

    /// <summary>What it says to "Help me plan a trip": a plan starts with where and when.</summary>
    public const string AskWhereAndWhen = "Sure. Where do you want to go, and when?";

    /// <summary>What it says to "Help me with something at home": ask what the something is.</summary>
    /// <param name="where">Where it is, already said back ("at home"); empty when they did not say.</param>
    public static string AskWhatTheyNeedHelpWith(string where) =>
        string.IsNullOrWhiteSpace(where) ? "Sure. What do you need help with?" : $"Sure. What do you need help with {where}?";

    /// <summary>What it says once what it was asked to remember is written down.</summary>
    /// <param name="fact">The fact, already said back in the second person.</param>
    public static string WillRemember(string fact) => $"OK, I'll remember that {fact}.";

    /// <summary>What it says when the save did not happen.</summary>
    /// <remarks>
    /// NEVER "OK" UNLESS IT IS WRITTEN DOWN. Somebody who hears it will rely on it.
    /// </remarks>
    public const string CouldNotRemember = "I couldn't save that just now.";

    /// <summary>What it says when asked about something it was told.</summary>
    /// <param name="fact">What it was told, already said back in the second person.</param>
    public static string YouToldMe(string fact) => $"You told me {fact}.";

    // ── What it says about itself ────────────────────────────────────────────
    //
    // VOICE IS THE PRIMARY SURFACE, so these are heard and not read. That rules out
    // model ids, gigabyte figures and decimals - aether-surface-dishes-not-test-tubes
    // says ship the dish, and nobody wants "Qwen3.6-35B-A3B-MNN requires 30.3
    // gigabytes" spoken at them. A person has a big brain and a small one.
    //
    // AND THEY ARE SAID WITH THE MODEL DOWN, which is the point of them existing at
    // all: the state worth asking about is "it did not come up", and a sentence that
    // needs the model to produce it is a sentence nobody hears when it matters.

    /// <summary>What it says when it is running the model it meant to.</summary>
    public const string RunningWell = "I am ready.";

    /// <summary>What it says when it is up, but not on the model somebody expected.</summary>
    /// <remarks>
    /// THE HONEST VERSION OF A SILENT DOWNGRADE. A Circle OS device ran a 2 B for
    /// three days while the 22.8 GB model its owner had chosen sat half-downloaded,
    /// and said nothing at all. Being on the smaller one is fine; not saying so is
    /// not.
    /// </remarks>
    public const string OnTheSmallerBrain =
        "I am using the smaller brain. The big one stopped this phone, so I left it alone.";

    /// <summary>What it says when the brain has not come up at all.</summary>
    public const string NotUpYet = "My brain is still coming up. Give me a moment.";

    /// <summary>What it says when it is up and the answer is taking a while.</summary>
    /// <remarks>
    /// A DIFFERENT SENTENCE FROM <see cref="NotUpYet"/>, AND THE DIFFERENCE IS
    /// TRUTH. "My brain is still coming up" said while the brain is up and
    /// generating is a lie about its own state, and the state it lies about is one
    /// a person can check by asking again. One line per cause.
    /// <para>
    /// SHORT, because this is the one that plays on an ordinary turn. The P30
    /// generates for 5 to 13 seconds with the brain already resident, and before
    /// this that was 5 to 13 seconds of nothing at all. Two words buy all of it.
    /// </para>
    /// </remarks>
    public const string Thinking = "Let me think.";

    /// <summary>What it says when the brain never came up and the question is lost.</summary>
    /// <remarks>
    /// THE SENTENCE THAT WAS MISSING, AND SILENCE WAS STANDING IN FOR IT. Measured
    /// on a P30 on 2026-10-10: a screen-off turn heard its name, said hello, heard
    /// the question, played the earcon - and then WakeTurn found the brain not
    /// resident, logged "brain is not ready - nothing to ask", returned null, and
    /// the turn ended without a sound. From across the room that is a phone
    /// ignoring you, which is exactly what was reported: "Voice still doesn't
    /// respond to me."
    /// <para>
    /// IT SAYS WHAT TO DO, because "something went wrong" leaves a person holding
    /// the problem. Asking again is the one thing that actually helps - the load
    /// that failed under pressure usually succeeds a minute later, which is why
    /// a single kill is not a verdict.
    /// </para>
    /// </remarks>
    public const string CouldNotStart =
        "I could not get my brain started. Ask me again in a moment.";

    /// <summary>What it says when nothing it can run is on the phone.</summary>
    public const string NothingItCanRun =
        "There is no brain on this phone I can run yet.";

    /// <summary>What it says after being told to use a model it had refused.</summary>
    /// <remarks>
    /// ANNOUNCED, NOT CONFIRMED. announce-dont-confirm-the-instruction-is-the-auth:
    /// somebody who says "try the big one again" has already decided, and asking
    /// them whether they are sure is asking the same question twice. It says what it
    /// did and what the risk is, in one breath, and does it.
    /// </remarks>
    public const string WillTryAgain =
        "Alright, I will try the big brain again next time I start. "
        + "If it stops the phone again I will go back to the smaller one.";

    /// <summary>What it says when told to try again and there is nothing refused.</summary>
    public const string NothingToTryAgain = "There is nothing I have given up on.";

    /// <summary>What it says about a model that is here and cannot be run.</summary>
    /// <remarks>
    /// THE OFFER, NOT THE DELETION. feedback_never_delete_without_asking, and 22 GB
    /// is a lot of somebody's data to reclaim on a hunch. It states the fact and
    /// waits.
    /// </remarks>
    /// <remarks>
    /// IT SAYS WHICH WORD, because "say the word" did not and the offer was
    /// therefore unanswerable. Reported 2026-10-10: "I have been responding but
    /// nothing happens." Of course it did nothing - the sentence asked for a
    /// word it never named, and the matcher wanted an exact utterance from a
    /// fixed list that did not include "yes".
    ///
    /// An offer a person cannot answer is worse than no offer: it looks like the
    /// assistant is ignoring them.
    /// </remarks>
    public static string DeadWeight(string size)
        => $"There is a brain here this phone cannot run, taking up {size}. "
         + "Say “clear it” and I will.";

    /// <summary>The answer to "which brain are you using?".</summary>
    /// <param name="ready">Whether the brain is up and answering.</param>
    /// <param name="running">Whether anything was chosen to run at all.</param>
    /// <param name="gaveUpOnSomething">
    /// Whether this device has refused a model after it stopped the phone.
    /// </param>
    /// <remarks>
    /// PRIMITIVES, NOT A CATALOGUE, because this project has zero project references
    /// on purpose - a WebAssembly client loads it, so it holds data, interfaces and
    /// pure decisions and nothing that touches a file. The caller reads the facts and
    /// passes them in; the wording lives here with the rest of the persona, per
    /// persona-must-live-where-the-answer-is-built.
    ///
    /// NO MODEL ID IN ANY BRANCH. A person asking which brain it is using is not
    /// asking for a quantisation suffix.
    /// </remarks>
    /// <param name="deadWeightSize">
    /// How much room a model it cannot run is taking, already formatted, or null.
    /// </param>
    public static string WhichBrain(
        bool ready, bool running, bool gaveUpOnSomething, string? deadWeightSize = null)
    {
        var state = !running          ? NothingItCanRun
                  : !ready            ? NotUpYet
                  : gaveUpOnSomething ? OnTheSmallerBrain
                  :                     RunningWell;

        // AND THE OFFER RIDES ALONG WITH IT, because this is the moment somebody is
        // already asking about the brain and there is no unprompted channel to the
        // speaker - the binder is request/response and CircleNeuronLinkService says
        // so outright. Twenty-two gigabytes of unusable model existed only in a
        // dumpsys reading before this; a person asking what it is running is the
        // natural moment to be told what is sitting there for nothing.
        return string.IsNullOrWhiteSpace(deadWeightSize)
            ? state
            : state + " " + DeadWeight(deadWeightSize!);
    }

    /// <summary>The answer to "try the big one again".</summary>
    public static string TryAgain(bool somethingWasRefused)
        => somethingWasRefused ? WillTryAgain : NothingToTryAgain;

    /// <summary>What it says when there is nothing taking up room for nothing.</summary>
    public const string NothingToClear = "There is nothing here I cannot use.";

    /// <summary>What it says after clearing the space.</summary>
    public static string Cleared(string size)
        => $"Done. That is {size} back.";

    /// <summary>The answer to "clear it".</summary>
    /// <param name="freedSize">
    /// How much came back, already formatted, or null when there was nothing to do.
    /// </param>
    public static string ClearIt(string? freedSize)
        => string.IsNullOrWhiteSpace(freedSize) ? NothingToClear : Cleared(freedSize!);

    // THE OLD NAME WAS IN THE MODEL'S OWN IDENTITY. Every reply came from an
    // assistant told it was "IT!", on a product called Circle AI.
    //
    // AND THE LENGTH RULE WAS ALREADY HERE, AND IGNORED. "One or two short
    // sentences" produced 175 characters about cryptocurrency on 2026-09-09 -
    // in answer to thirteen characters of noise. A small model treats a length
    // request as a suggestion; what it does obey better is a rule about what
    // NOT to do.
    //
    // THE CLARIFICATION RULE THEN OVER-FIRED, AND IT MADE THE APP WORTHLESS.
    // "If the question is unclear, garbled, or looks mis-heard, do not answer
    // it: ask what they meant" was written for garbled VOICE, but a 0.6B applied
    // it to CLEAR questions. Measured on a P30 2026-09-14 with a completely empty
    // enrichment (nothing but this prompt and the question): "What is the capital
    // of France" came back "What did you mean?" - not "Paris". Every version
    // showed the same tell ("Which capital is being asked?", "I need
    // clarification"). An assistant that will not answer a plain question is
    // worth nothing, whatever else is clean underneath.
    //
    // So answering is now the DEFAULT and stated first, and clarification is
    // scoped to genuinely garbled or empty input - the case it was actually for.
    // The invention guard (never make up a law, price, date, fact) stays: that
    // is the one a person cannot un-hear.
    //
    // AND A PERMISSION CLAUSE DOES NOT UNDO A PROHIBITION. Tested 2026-10-04 on the
    // P30's 0.8B: one sentence added after the invention guard - "Making something up
    // IS the answer when somebody asks for a joke, a story or a message" - and three
    // runs of "Tell me a joke":
    //
    //   "It seems we're chatting again. Do you have any other requests?"
    //   "I'm sorry. I cannot create jokes as requested by my instructions."
    //   "No joke, as I'm a machine."
    //
    // No better, and the last two name the culprit: the model is quoting this prompt
    // back. "as requested by my instructions" is the invention guard; "as I'm a
    // machine" is the not-a-person clause directly below. Both earn their place -
    // one stops invented prices and dates, the other stops faked personhood - and a
    // small model reads the pair as a blanket no.
    //
    // Reverted. The lesson is not a fourth wording: adding text has now failed three
    // times (the directive block, the reworded directive, this). If a joke matters it
    // belongs where the greeting and the capability answer went - answered by the
    // app, which cannot be talked out of it.
    //
    // AND A LIST OF RULES IS NOT A LIST OF CAPABILITIES. An earlier attempt added
    // a block of directives for small models on top of this, and it got steadily
    // worse at every step - measured over eight runs, the same question went from
    // a clean answer to "I can't tell jokes." to a 273-character refusal citing
    // rules that forbade nothing of the sort. Given prohibitions and a capability
    // list together, an 0.8B reads the capability list as a list of permissions.
    // That attempt was deleted, not retried. CanDo below is one sentence of plain
    // fact and sits with the identity, not with the rules.

    /// <summary>The system turn given to the model, every turn, on every path.</summary>
    // EVERY CHARACTER HERE IS PAID FOR ON EVERY TURN, AND THE OLD COMMENT SAID
    // OTHERWISE. It used to describe this prompt as "prefix-cached". It is not:
    // MNN's prefix cache was fixed to stop crashing, filled 25 MB, and measured no
    // faster (cold 5,559 ms, warm 4,951 ms), because this model's
    // CPULinearAttention cannot replay it - see ServiceApplication. So the whole
    // prompt is prefilled from scratch for every question, and on the P30 that is
    // about 29 tokens a second: measured 2026-10-16, 192 tokens took 6,648 ms of an
    // 8,279 ms answer. This text was 722 characters, the larger part of that.
    //
    // TRIMMED WITHOUT DROPPING A RULE. Every instruction the old wording gave is
    // still here - who it is, what it can do, answer briefly and out loud, answer
    // every clear question, ask only when garbled, never invent, not a person, say
    // no to "are you alive" - in fewer words and with the duplicated "runs on this
    // phone" said once.
    //
    // STILL PLAIN SENTENCES, ON PURPOSE. Shortening tempts towards terse
    // directives, and that has been measured to break a small model: given
    // prohibitions and a capability list together, a 0.8B read the capabilities as
    // permissions and started refusing jokes. See
    // The_persona_is_one_block_of_plain_sentences_not_a_list_of_rules.
    //
    // CanDo is untouched and stays verbatim: it is pinned, and it is the one source
    // for what the app says it can do.
    //
    // AND IT IS NO LONGER IN THE TURN. On 2026-10-20 the persona reached the P30's model
    // for the first time since the template change (it had been set where MNN never read
    // it), and with the capability sentence in every turn the model played a service desk:
    // a garble got "I am ready to assist you! Please provide the content you need", a topic
    // got "I can assist with threat modeling...". It was also ~40 tokens - 1.5 s at the
    // measured 37 ms a token - on every answer. "What can you do?" never reaches the model:
    // the host's OverviewAnswer gives CanDoSpoken for it.
    public const string Prompt =
        // CAPABILITY-HONEST, NOT SELF-AWARE. It reports what it can do; it never
        // claims to BE anything. A warm, memory-rich assistant must not drift into
        // faking personhood - so the line it will not cross comes first.
        //
        // THE LAST INSTRUCTION IS THE ONE A SMALL MODEL OBEYS. This ended "If asked
        // whether you are alive or human, say no." - and on the P30 on 2026-10-17 the
        // 0.8B answered "What is the capital of South Africa?" with "No.", and "What is
        // the capital of Kenya?" with "No, I am not alive or human." Recency wins on a
        // sub-billion model, so the line it must follow every time comes last, and the
        // not-a-person line is said once, plainly, at the start.
        "You are Circle AI, an assistant on this phone - not a person. " +
        "If you are not sure of a fact, say so instead of guessing. " +
        "If a message is garbled, ask briefly what they meant. " +
        // "THE WAY YOU WOULD SAY THEM OUT LOUD" CAME BACK OUT: "Here is how I would say
        // that out loud: ..." - so the instruction is plain, and says nothing to quote.
        "Otherwise answer the question directly, in one or two short, plain sentences.";
}
