// TranslationPromptTests.cs
//
// What the translation engine actually asks the model.
//
// THE ENGINE HAD ZERO CONSUMERS AND SO NOTHING EVER READ ITS PROMPT. It was
// written, it compiled, it was never called - the Translate screen built its own
// against the raw brain - so the one thing that decides whether a translation is
// any good went unexamined for as long as the class existed. When the screen was
// finally pointed at the engine, the engine's prompt turned out to be the WORSE
// of the two.
//
// These pin the two things that were wrong, and the one thing that must not be
// lost from the version that worked.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CircleAI.Inference;
using CircleAI.Languages.Translation;
using Xunit;

namespace CircleAI.Tests;

public class TranslationPromptTests
{
    [Fact]
    public async Task The_languages_are_named_not_tagged()
    {
        // THE DEFECT. "Translate from en to ja" asks a 0.6B model to reason
        // about two tokens it has mostly seen as ordinary words - "ja" is the
        // German for yes - where "from English to Japanese" is a sentence it has
        // seen a great many times. The screen got this right before the engine
        // did, which is why the engine now uses the screen's wording.
        var spy = new PromptSpy();
        await new LlmTranslationEngine(spy, Names).TranslateAsync(
            new TranslationRequest("hello", "en", "ja"));

        Assert.Contains("English", spy.Last);
        Assert.Contains("Japanese", spy.Last);
        Assert.DoesNotContain("from en to", spy.Last);
    }

    [Fact]
    public async Task The_engines_own_table_now_knows_japanese_too()
    {
        // THIS TEST USED TO ASSERT THE OPPOSITE, AND THAT WAS THE DEFECT.
        // KnownLanguages held twenty languages while the app offered
        // seventy-eight, so reaching for it - which is the natural thing to do,
        // since it is the table this assembly can see - silently degraded
        // translation for most of the catalogue. Japanese was not among the
        // twenty, on a product carrying a whole Open JTalk prosody stack for
        // Japanese, so the prompt came out as "from English to ja".
        //
        // The table has since been filled: all seventy-eight, with script and
        // direction derived from Unicode and ICU rather than typed. The default
        // is no longer the poor answer, so the assertion flips.
        var withDefault = new PromptSpy();
        await new LlmTranslationEngine(withDefault).TranslateAsync(
            new TranslationRequest("hello", "en", "ja"));

        Assert.Contains("Japanese", withDefault.Last);
    }

    [Fact]
    public async Task The_lookup_is_still_an_argument_so_a_host_is_never_forced_onto_our_table()
    {
        // The reason it is a parameter survives the table being filled: an
        // assembly cannot know which languages somebody else's app offers, and
        // a host that names them differently - or offers one we do not - must
        // be able to say so without editing this library.
        var spy = new PromptSpy();
        await new LlmTranslationEngine(spy, _ => "Klingon").TranslateAsync(
            new TranslationRequest("hello", "en", "ja"));

        Assert.Contains("Klingon", spy.Last);
        Assert.DoesNotContain("Japanese", spy.Last);
    }

    /// <summary>Stands in for the app's own language table.</summary>
    private static string Names(string tag) => tag switch
    {
        "en" or "en-GB" => "English",
        "ja" => "Japanese",
        "pt" or "pt-BR" => "Portuguese",
        "zu" => "isiZulu",
        "fr" => "French",
        _ => tag,
    };

    [Fact]
    public async Task A_regional_tag_still_finds_its_language()
    {
        // "pt-BR" and "pt" are the same language to a model being asked to
        // translate into it, and a lookup that misses would silently fall back
        // to printing the raw tag.
        var spy = new PromptSpy();
        await new LlmTranslationEngine(spy, Names).TranslateAsync(
            new TranslationRequest("hello", "en-GB", "pt-BR"));

        Assert.Contains("English", spy.Last);
        Assert.Contains("Portuguese", spy.Last);
    }

    [Fact]
    public async Task A_language_we_do_not_ship_falls_back_to_its_tag()
    {
        // Better than nothing, and honest about what is known. Silently
        // dropping the language would ask for a translation into nowhere.
        var spy = new PromptSpy();
        await new LlmTranslationEngine(spy).TranslateAsync(
            new TranslationRequest("hello", "en", "qq"));

        Assert.Contains("qq", spy.Last);
    }

    [Fact]
    public async Task It_still_says_to_give_only_the_translation()
    {
        // THE CLAUSE THAT MUST SURVIVE EVERY REWRITE. Without it the model
        // ANSWERS the sentence rather than translating it - so "where is the
        // toilet" comes back as directions, in front of somebody at a hospital
        // desk who needed the words to say.
        var spy = new PromptSpy();
        await new LlmTranslationEngine(spy).TranslateAsync(
            new TranslationRequest("where is the toilet", "en", "zu"));

        Assert.Contains("only the translation", spy.Last, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task The_text_is_last_so_nothing_after_it_can_be_read_as_instruction()
    {
        var spy = new PromptSpy();
        await new LlmTranslationEngine(spy).TranslateAsync(
            new TranslationRequest("the sentence itself", "en", "fr"));

        Assert.EndsWith("the sentence itself", spy.Last, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_African_language_is_named_the_way_its_speakers_name_it()
    {
        // isiZulu, not "Zulu". The table already spells these properly and a
        // prompt that does not is the app telling somebody their language has a
        // shorter name than it does.
        var spy = new PromptSpy();
        await new LlmTranslationEngine(spy, Names).TranslateAsync(
            new TranslationRequest("hello", "en", "zu"));

        Assert.Contains("isiZulu", spy.Last);
    }

    [Fact]
    public async Task The_translation_comes_back_trimmed_and_paired_with_its_original()
    {
        var spy = new PromptSpy { Reply = "  Sawubona  " };
        var result = await new LlmTranslationEngine(spy).TranslateAsync(
            new TranslationRequest("hello", "en", "zu"));

        Assert.Equal("Sawubona", result.TranslatedText);
        Assert.Equal("hello", result.OriginalText);
        Assert.Equal("zu", result.TargetBcpTag);
    }

    // -- A language in another script is named in it too ---------------------
    //
    // MEASURED ON THE P30 ON 2026-12-12. A translation into Japanese came back in
    // Latin letters and the Japanese voice read them out. The engine scores only
    // the vocabulary of the writing systems its prompt uses (the head's surface,
    // ManagedChatGenerator.StartHead) - "head: Special, Neutral, Latin" - and the
    // prompt was all English, so not one Japanese token could be written. Naming
    // the language in its own script is what puts that script in the prompt.

    [Fact]
    public async Task A_translation_into_japanese_names_japanese_in_its_own_script()
    {
        Assert.Equal("Japanese (日本語)", CircleAI.Assistant.BrainTranslation.Name("ja"));

        var spy = new PromptSpy();
        await new LlmTranslationEngine(spy, CircleAI.Assistant.BrainTranslation.Name).TranslateAsync(
            new TranslationRequest("thank you for showing me around", "en", "ja"));

        Assert.StartsWith("Translate the following text from English to Japanese (日本語).", spy.Last, StringComparison.Ordinal);

        // The script the engine reads the name as: the classifier it runs over the prompt's tokens.
        Assert.Equal(CircleAI.Inference.Managed.Store.Script.Cjk,
            CircleAI.Inference.Managed.Store.TokenScripts.Of(System.Text.Encoding.UTF8.GetBytes("日本語"), special: false));
    }

    [Fact]
    public void Every_offered_language_written_in_another_script_puts_that_script_in_the_prompt()
    {
        // ALL OF THEM, not Japanese alone: Russian, Arabic, Hindi, Thai, Korean, Amharic and the
        // rest were as unable to write themselves as Japanese was.
        var checkedAny = 0;
        foreach (var (tag, language) in CircleAI.Assistant.SampleLanguages.All)
        {
            var script = CircleAI.Inference.Managed.Store.TokenScripts.Of(
                System.Text.Encoding.UTF8.GetBytes(language.Native), special: false);
            if (script is CircleAI.Inference.Managed.Store.Script.Latin or CircleAI.Inference.Managed.Store.Script.Neutral)
                continue;

            checkedAny++;
            Assert.Contains(language.Native, CircleAI.Assistant.BrainTranslation.Name(tag));
        }

        Assert.True(checkedAny >= 20, $"only {checkedAny} offered languages are written in another script");
    }

    [Fact]
    public void A_name_that_is_the_same_in_its_own_words_is_not_said_twice()
    {
        Assert.Equal("English", CircleAI.Assistant.BrainTranslation.Name("en"));
        Assert.Equal("isiZulu", CircleAI.Assistant.BrainTranslation.Name("zu"));
        Assert.Equal("Afrikaans", CircleAI.Assistant.BrainTranslation.Name("af"));
        Assert.Equal("qq", CircleAI.Assistant.BrainTranslation.Name("qq"));   // not offered: still its tag
    }

    /// <summary>Records the prompt instead of running a model.</summary>
    private sealed class PromptSpy : IChatGenerator
    {
        public string Last { get; private set; } = string.Empty;
        public string Reply { get; init; } = "translated";

        public Task<string> GenerateAsync(
            IReadOnlyList<ChatMessage> messages,
            GenerationOptions? options = null,
            CancellationToken ct = default)
        {
            Last = messages[^1].Content;
            return Task.FromResult(Reply);
        }

        public async IAsyncEnumerable<string> StreamAsync(
            IReadOnlyList<ChatMessage> messages,
            GenerationOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            Last = messages[^1].Content;
            await Task.CompletedTask;
            yield return Reply;
        }

        public void Dispose() { }
    }
}
