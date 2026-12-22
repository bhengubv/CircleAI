// SpokenVocabulary.cs
//
// The words a small model gets wrong are names and money, not grammar.
//
// Measured on a P30 on 2026-09-07. A four-turn meeting played through a laptop
// speaker into the phone came back with seventy-five of seventy-eight words
// exact - whole sentences of ordinary English, perfect. The three it missed:
//
//     "Thandi"  ->  "Tandy"
//     "Sipho"   ->  "Saifo"
//     "rand"    ->  "rent"
//
// Two names and the currency of the country this app is built for. Priming the
// decoder with those words fixed all three, on the same recording, with nothing
// else changed.
//
// KEYED BY LANGUAGE, NOT BAKED IN. Shipping a South African word list to every
// handset on earth is the same mistake the download plan made when it fetched
// eleven South African languages to a phone in Osaka. This follows the language
// the phone is set to, so it helps where it applies and is silent everywhere
// else.
//
// AND ONLY WHERE IT HAS BEEN MEASURED. Every entry below is a language somebody
// has actually put a recording through and compared. There is no entry for a
// language just because the app speaks it, because a prompt is a BIAS: whisper
// will occasionally emit a primed word that was never said, and guessing at a
// vocabulary for a language nobody has tested trades a known small error rate
// for an unknown one.

using System;
using System.Collections.Generic;

namespace CircleAI.Assistant;

/// <summary>Words worth priming the recogniser with, per language.</summary>
public static class SpokenVocabulary
{
    /// <summary>
    /// The primed text for each language, or nothing where none was measured.
    /// </summary>
    /// <remarks>
    /// Written as a sentence rather than a bare word list because whisper's
    /// prompt is TEXT, not a dictionary - it primes on how the words sit
    /// together, so "The capital request is in rand" pulls harder than "rand".
    /// </remarks>
    public static IReadOnlyDictionary<string, string> Phrases { get; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            // MEASURED, on the recording described in this file's header. English
            // is the language the meeting was in and the language this app falls
            // back to, and these are the words that were actually wrong - the
            // currency, and South African names - rather than a general-purpose
            // glossary somebody imagined would be useful.
            ["en"] =
                "A South African meeting. Amounts are in rand, sometimes written ZAR. "
                + "Places include Durban, Johannesburg, Pretoria, Cape Town, Soweto and Gqeberha. "
                + "Names include Thandi, Sipho, Nomsa, Bongani, Lerato, Ayanda and Naledi.",
        };

    /// <summary>The primed text for something said TO the assistant - a question or a command - where one was measured.</summary>
    /// <remarks>
    /// A MEETING'S WORDS SPOILED A COMMAND. Every turn was primed with the sentence above, which ends in a list of names, and
    /// on the P30 on 2026-12-16 "Search my memory" came back as "Sechwa, Minari." and "Such, Mai, Nemori." before it was heard.
    /// Measured that day on a PC with the same model: thirty sentences by two voices at two paces, as quiet as that one was.
    /// With the meeting's words 46 of 56 commands opened their screen and 26% of all words were wrong ("Open my CV" was heard
    /// as "Open My Sipho"); with none, 52 and 15%; with this, 52 and 15%, and the names and the rand kept their own.
    /// <para>
    /// ONE SENTENCE, NOT A LIST OF COMMANDS. Primed with the commands as short sentences, the model wrote them down by
    /// itself: "Which languages" became "Read a picture. Call Thandi or Sipho."
    /// </para>
    /// </remarks>
    public static IReadOnlyDictionary<string, string> Turns { get; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["en"] =
                "I am talking to Circle AI on my phone in South Africa, about Thandi, Sipho and two hundred rand, "
                + "and I ask it to search my memory, open translate, take notes or read a picture.",
        };

    /// <summary>What to prime a spoken turn with, for a language tag, or null for nothing. A recording takes <see cref="For"/>.</summary>
    public static string? ForATurn(string? tag) => In(Turns, tag);

    /// <summary>What to prime a recording with, for a language tag, or null for nothing.</summary>
    /// <remarks>
    /// COMPARED ON THE LANGUAGE, NOT THE TAG, so "en-ZA" and "en-GB" both find
    /// the English entry - the same rule the wake phrases and the voice rows
    /// needed, for the same reason.
    /// </remarks>
    public static string? For(string? tag) => In(Phrases, tag);

    private static string? In(IReadOnlyDictionary<string, string> primed, string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return null;
        var root = tag.Split('-', '_')[0].Trim();
        return primed.TryGetValue(root, out var words) ? words : null;
    }
}
