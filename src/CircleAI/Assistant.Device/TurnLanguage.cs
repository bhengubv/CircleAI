// TurnLanguage.cs
//
// WHICH LANGUAGE A SPOKEN TURN IS HEARD IN AND ANSWERED IN - one rule for both heads (2026-12-12).
//
// The in-process turn had this inline (DeviceConversation) and the linked turn did not have it at
// all: the sample sent no language with what it recorded and none with what it asked, so the
// service guessed both - and a small model guesses English. On the phone whose whole point is
// answering isiZulu in isiZulu, that is the turn failing. Lifted here so the two heads read one
// rule and cannot drift into two answers again.

using System;

namespace CircleAI.Assistant.Device;

/// <summary>The language a spoken turn expects, the one it answers in, and the words that ask for it.</summary>
public static class TurnLanguage
{
    /// <summary>What the recogniser is told to expect: the language the person fixed, or the one they speak.</summary>
    /// <remarks>
    /// THE HINT IS THE DECODER'S, NOT THE ANSWER'S. Transcribe passes the spoken language and
    /// Translate passes each side's, and both were reported working well on real material, while
    /// the turn that decoded on auto-detect was reported completely broken - and it is the screen
    /// the wake word opens into. The reply language is still decided from what was actually heard
    /// (<see cref="Of"/>), so somebody who switches language mid-conversation is answered in the
    /// one they used.
    /// </remarks>
    public static string Expect(AppSettings settings, ISpokenLanguage spoken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(spoken);
        return settings.Policy == LanguagePolicy.Fixed && settings.FixedLanguage is { } fixedLanguage
            ? fixedLanguage
            : spoken.Current;
    }

    /// <summary>What the turn is answered in: the language the person fixed, or the one the words were in.</summary>
    /// <remarks>
    /// REPORTED RATHER THAN CHOSEN. A person who fixed a language in Settings keeps it; otherwise
    /// every turn is answered in the language it was asked in, read from the words themselves
    /// (LanguageGuess), because audio detection on a small model cannot tell the Nguni languages
    /// apart and text detection can.
    /// </remarks>
    public static string Of(AppSettings settings, string heard, ISpokenLanguage spoken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(spoken);
        return settings.Policy == LanguagePolicy.Fixed && settings.FixedLanguage is { } fixedLanguage
            ? fixedLanguage
            : LanguageGuess.Detect(heard ?? string.Empty) ?? spoken.Current;
    }

    /// <summary>The words, with the brain told which language to reply in.</summary>
    /// <remarks>
    /// THE VOICE ALONE IS NOT ENOUGH. Setting only the voice produces English words spoken with Zulu
    /// phonetics, which is worse than either; the model has to be told, after the words, in the
    /// language's own name. Unchanged for a tag nothing can name, rather than an instruction with a
    /// code in it that a small model would read as a word.
    /// </remarks>
    public static string Instruct(string asked, string tag)
    {
        ArgumentNullException.ThrowIfNull(asked);
        return CircleAI.Assistant.Voice.CircleAISpeaker.NameForLanguage(tag) is { } name
            ? asked + Environment.NewLine + Environment.NewLine + $"(Reply only in {name}.)"
            : asked;
    }
}
