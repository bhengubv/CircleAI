// WebQuery.cs
//
// WHAT LEAVES THE PHONE WHEN THE WEB IS SEARCHED: THE THING TO LOOK UP, AND NOTHING ELSE.
//
// WebSearch promises that in its header - "the search words, and nothing else. Not the
// conversation, not the memory" - and searches whatever it is handed. On the older of the two ways
// an app asks, what it was handed still had the app's remembered facts in front of the question
// (Recalling.Ask), so looking up a forecast could have carried where somebody lives to a search
// engine. Found by reading the path on 2026-12-16, not by seeing it happen. The app and the link
// hand the question over on its own now; this is the last door, and it does not rely on them.
//
// AND THE ORDER IS NOT PART OF IT. "Search the web: do lions purr?" was looked up word for word and
// read back as: Web results for "Search the web: do lions purr?".

using System;
using System.Text.RegularExpressions;

namespace CircleAI.Assistant;

/// <summary>Takes the words to look up out of a question that asks for the web.</summary>
public static partial class WebQuery
{
    // "Search the web for ...", "Please do a web search: ...", "Can you search online and tell me ...".
    [GeneratedRegex(@"^(?:(?:please|can\s+you|could\s+you|will\s+you|would\s+you)\s+)*(?:do\s+a\s+)?(?:web\s+search|look\s+it\s+up\s+online|search\s+(?:the\s+)?(?:web|internet|online))\b(?:\s+(?:and|to)\s+(?:tell\s+me|find(?:\s+out)?|see|check))?(?:\s+(?:for|about)\b)?[\s:,.\-–—]*",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Order();

    // "Who won the match? Search the web", "... and look it up online".
    [GeneratedRegex(@"[\s,.;\-–—]+(?:(?:and|please)\s+)*(?:look\s+it\s+up\s+online|search\s+(?:the\s+)?(?:web|internet|online)(?:\s+for\s+(?:it|that|me))?)(?:\s+please)?[\s.!?]*$",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OrderAtTheEnd();

    // A line with nothing on it: what every composed prompt here puts between its parts.
    [GeneratedRegex(@"\r?\n[ \t]*\r?\n", RegexOptions.CultureInvariant)]
    private static partial Regex BlankLine();

    /// <summary>The question alone, out of a prompt something may have been put in front of.</summary>
    /// <remarks>
    /// THE LAST PARAGRAPH, WHATEVER STOOD BEFORE IT. Everything that composes a prompt in this
    /// product - remembered facts, a subject's framing - puts the question last, after a blank line,
    /// and the box it is typed into holds one line.
    /// <para>
    /// WHETHER A QUESTION NEEDS THE WEB IS READ FROM THIS TOO, not only what is looked up: "I read the
    /// news every morning", remembered, would otherwise send whatever was asked after it to a search
    /// engine.
    /// </para>
    /// </remarks>
    public static string Alone(string? composed)
    {
        var asked = Recalling.Question(composed).Trim();
        var parts = BlankLine().Split(asked);
        for (var i = parts.Length - 1; i >= 0; i--)
            if (!string.IsNullOrWhiteSpace(parts[i])) return parts[i].Trim();
        return asked;
    }

    /// <summary>The words to look up for <paramref name="question"/>.</summary>
    /// <remarks>
    /// A longer text somebody pasted loses words from its search (<see cref="Alone"/>), which is the
    /// mistake that costs nobody anything.
    /// </remarks>
    public static string From(string? question)
    {
        var asked = Alone(question);

        // An order with nothing after it ("Search the web") is all there is to look up.
        var words = OrderAtTheEnd().Replace(Order().Replace(asked, string.Empty), string.Empty).Trim();
        return words.Length == 0 ? asked : words;
    }
}
