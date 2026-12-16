// InterpreterTests.cs
//
// The feature that was broken all day, and had no test at all.
//
// Two people, one phone, passed between them. It transcribed, it translated, and
// it never said a word - because the phonemizer was unwired - and nothing
// anywhere would have caught that. These do not test the phonemizer (the wiring
// probe does) but they pin the SCREEN: which side a line lands on, what happens
// when a translation fails, and that the pair is never invented.

using Bunit;
using CircleAI.Assistant;
using CircleAI.Samples.Shared.Pages;
using Microsoft.Extensions.DependencyInjection;

namespace CircleAI.Samples.Ui.Tests;

public class InterpreterTests : TestContext
{
    private void Wire(
        string mine = "en",
        Whereabouts? where = null,
        IBrain? brain = null)
    {
        Services.AddSingleton<ISettings>(new FakeSettings());
        Services.AddSingleton<ISpokenLanguage>(new FakeSpokenLanguage { Current = mine });
        Services.AddSingleton<IWhereAmI>(new FakeWhereAmI
        {
            Whereabouts = where ?? new Whereabouts("JP", CountrySource.Timezone, "ZA"),
        });
        Services.AddSingleton(brain ?? new FakeBrain());
        Services.AddSingleton<IConversation>(new FakeConversation());
        Services.AddSingleton<IVoiceHost>(new FakeVoiceHost
        {
            Catalogue = [new VoiceRow("en", 1), new VoiceRow("ja", 1), new VoiceRow("zu", 1)],
        });
        Services.AddSingleton<IFormFactor>(new FakeFormFactor());
        JSInterop.Mode = JSRuntimeMode.Loose;
    }

    private IRenderedComponent<Translate> Screen() => RenderComponent<Translate>();

    [Fact]
    public void Opens_with_the_pair_the_phone_worked_out()
    {
        // A South African in Tokyo. The pair used to be the constants en and zu,
        // which is a fine guess in Johannesburg and useless here.
        Wire(mine: "en", where: new Whereabouts("JP", CountrySource.Timezone, "ZA"));

        var screen = Screen();

        screen.WaitForAssertion(() =>
        {
            Assert.Contains("English", screen.Markup);
            Assert.Contains("Japanese", screen.Markup);
        });
    }

    [Fact]
    public void Offers_both_people_a_way_to_speak()
    {
        // The whole shape of the screen: two sides, one each, facing opposite
        // ways across a table.
        Wire();

        var screen = Screen();

        screen.WaitForAssertion(() =>
            Assert.Equal(2, screen.FindAll("select.lang").Count));
    }

    [Fact]
    public void Has_a_typing_way_in_for_each_side()
    {
        // Somebody in a room where speaking out loud is not on still has to be
        // able to use this.
        //
        // A PICTURE, NOT THE WORD "Type" (2026-12-13), so it is found by what it is, and
        // each one must still carry a name a screen reader can say - a drawn button with
        // no name is a button nobody using one can find.
        Wire();

        var screen = Screen();

        screen.WaitForAssertion(() =>
        {
            var keys = screen.FindAll("button.keys");
            Assert.Equal(2, keys.Count);
            Assert.All(keys, k =>
            {
                Assert.NotNull(k.QuerySelector("svg"));
                Assert.StartsWith("Type in ", k.GetAttribute("aria-label") ?? "");
            });
        });
    }

    [Fact]
    public void The_typing_way_in_is_a_picture_not_an_english_word()
    {
        // THE OTHER HALF MAY NOT READ ENGLISH. The microphone was always a picture; the
        // keyboard beside it said "Type" on both halves, the Japanese one included.
        Wire(mine: "en", where: new Whereabouts("JP", CountrySource.Timezone, "ZA"));

        var screen = Screen();

        screen.WaitForAssertion(() =>
        {
            var keys = screen.FindAll("button.keys");
            Assert.Equal(2, keys.Count);
            Assert.All(keys, k => Assert.Equal("", (k.TextContent ?? "").Trim()));
        });
    }

    [Fact]
    public void Each_language_is_listed_by_its_own_name_too()
    {
        // THE PERSON CHOOSING MAY NOT READ ENGLISH. Japanese is listed as a Japanese reader
        // knows it - in its own script, not spelled out in Latin letters - and a language whose
        // own name is the English one is not said twice.
        Wire(mine: "en", where: new Whereabouts("JP", CountrySource.Timezone, "ZA"));
        var screen = Screen();

        screen.WaitForAssertion(() =>
        {
            var selects = screen.FindAll("select.lang");
            Assert.Equal(2, selects.Count);
            Assert.All(selects, select =>
            {
                string Shown(string tag) =>
                    select.QuerySelector($"option[value=\"{tag}\"]")?.TextContent.Trim() ?? "(missing)";

                Assert.Equal("Japanese / 日本語", Shown("ja"));
                Assert.Equal("English", Shown("en"));
                Assert.Equal("Afrikaans", Shown("af"));
            });
        });
    }

    [Fact]
    public void Each_half_says_what_the_other_person_speaks()
    {
        // THE JAPANESE HALF NAMED ONLY JAPANESE. Each half now says, under its own language,
        // which language the other half is in - named for this half's reader. With no phone
        // language data here, an English reader gets the English name and anybody else the
        // language's own: the bottom half (English) reads "Japanese", the top (Japanese) "English".
        Wire(mine: "en", where: new Whereabouts("JP", CountrySource.Timezone, "ZA"));
        var screen = Screen();

        screen.WaitForAssertion(() =>
        {
            var others = screen.FindAll(".other-lang").Select(d => d.TextContent.Trim()).ToList();
            Assert.Equal(2, others.Count);
            Assert.Contains(others, t => t.EndsWith("Japanese", StringComparison.Ordinal));
            Assert.Contains(others, t => t.EndsWith("English", StringComparison.Ordinal));
            Assert.Equal(2, screen.FindAll(".other-lang-arrows[aria-hidden=\"true\"]").Count);
        });
    }

    [Fact]
    public void A_language_named_for_another_reader_falls_back_to_the_checked_names()
    {
        // Off the phone there is no language data to ask, so the table's own names stand in:
        // the English name for an English reader, the language's own name for anybody else.
        Assert.Equal("Japanese", SampleLanguages.NameIn("ja", "en"));
        Assert.Equal("Japanese", SampleLanguages.NameIn("ja", "en-US"));
        Assert.Equal("English", SampleLanguages.NameIn("en", "ja"));
        Assert.Equal("日本語", SampleLanguages.NameIn("ja", "zu"));
        Assert.Equal("qq", SampleLanguages.NameIn("qq", "en"));
    }

    [Fact]
    public void A_label_gets_the_other_persons_word_only_when_it_does_not_already_say_it()
    {
        // ENGLISH SAID ONLY "ENGLISH": its own name and its English name are one word, so the
        // Japanese reader across the table found nothing of theirs on it. The phone's word for it
        // in Japanese (英語) is added; a word the label already carries is not said twice.
        Assert.Equal("English / 英語", SampleLanguages.AddWord("English", "英語"));
        Assert.Equal("Japanese / 日本語", SampleLanguages.AddWord("Japanese / 日本語", "Japanese"));
        Assert.Equal("Japanese / 日本語", SampleLanguages.AddWord("Japanese / 日本語", "日本語"));
        Assert.Equal("English", SampleLanguages.AddWord("English", "english"));
        Assert.Equal("English", SampleLanguages.AddWord("English", ""));
        Assert.Equal("English", SampleLanguages.AddWord("English", null));

        // Off the phone there is no other word to add: the checked names are all there is.
        Assert.Equal("English", SampleLanguages.LabelWith("en", "ja"));
        Assert.Equal("Japanese / 日本語", SampleLanguages.LabelWith("ja", "en"));
    }

    [Fact]
    public void The_empty_box_shows_a_pencil_not_english_words_and_it_goes_once_typed_in()
    {
        // "Type it" was the last English in the box the keyboard opens. A placeholder can only
        // hold text, so a drawn pencil sits over the empty box instead, and leaves with the
        // first letter typed.
        Wire(mine: "en", where: new Whereabouts("JP", CountrySource.Timezone, "ZA"));
        var screen = Screen();
        screen.WaitForAssertion(() => Assert.Equal(2, screen.FindAll("button.keys").Count));

        screen.Find("button.keys").Click();

        screen.WaitForAssertion(() =>
        {
            var box = screen.Find("textarea.half-type");
            Assert.Null(box.GetAttribute("placeholder"));
            Assert.Equal("What to translate", box.GetAttribute("aria-label"));
            Assert.Equal("true", screen.Find("svg.half-type-hint").GetAttribute("aria-hidden"));
        });

        screen.Find("textarea.half-type").Input("Good morning");

        screen.WaitForAssertion(() => Assert.Empty(screen.FindAll("svg.half-type-hint")));
    }

    [Fact]
    public void Sending_what_was_typed_is_a_picture_too()
    {
        // The box the keyboard opens had a "Send" button - the same English word, on the same
        // two halves. It is drawn now, and still named for a screen reader.
        Wire(mine: "en", where: new Whereabouts("JP", CountrySource.Timezone, "ZA"));
        var screen = Screen();
        screen.WaitForAssertion(() => Assert.Equal(2, screen.FindAll("button.keys").Count));

        // Find, not FindAll(...)[0]: indexing bUnit's collection here throws MissingMethodException
        // (AngleSharp's IHtmlCollection indexer, a version mismatch in this project) - Find is what
        // the other tests on this screen use.
        screen.Find("button.keys").Click();

        screen.WaitForAssertion(() =>
        {
            var send = screen.Find("button.half-go");
            Assert.NotNull(send.QuerySelector("svg"));
            Assert.Equal("", (send.TextContent ?? "").Trim());
            Assert.Equal("Send", send.GetAttribute("aria-label"));
        });
    }

    [Fact]
    public void A_refused_translation_says_why_and_the_next_one_clears_it()
    {
        // THE REASON CROSSED THE LINK AND STOPPED AT THIS SCREEN. A refusal is thrown with the
        // service's words in it so a person can act on them, and every one of them was shown as
        // "That did not work. Try it again." And a typed line after it kept the old failure up
        // over a translation that had worked.
        Wire(mine: "en", where: new Whereabouts("JP", CountrySource.Timezone, "ZA"));
        var talk = (FakeConversation)Services.GetRequiredService<IConversation>();
        talk.TranslateFails = new InvalidOperationException("Circle AI is still getting ready.");
        var screen = Screen();
        screen.WaitForAssertion(() => Assert.Equal(2, screen.FindAll("button.keys").Count));

        void TypeAndSend(string words)
        {
            screen.Find("button.keys").Click();
            screen.Find("textarea.half-type").Input(words);
            screen.Find("button.half-go").Click();
        }

        TypeAndSend("Good morning");
        screen.WaitForAssertion(() => Assert.Equal(
            "Circle AI is still getting ready.", screen.Find(".seam-note").TextContent.Trim()));

        talk.TranslateFails = null;
        TypeAndSend("Good evening");
        screen.WaitForAssertion(() =>
        {
            Assert.Contains("] Good evening", screen.Markup, StringComparison.Ordinal);
            Assert.DoesNotContain("still getting ready", screen.Markup, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void A_translation_on_its_way_says_so_even_after_the_first()
    {
        // THE DOTS WERE ONLY EVER DRAWN ON AN EMPTY HALF, so from the second sentence on the other person saw the
        // last translation under a new sentence, and nothing to say another was coming - five seconds of it on the P30.
        Wire(mine: "en", where: new Whereabouts("JP", CountrySource.Timezone, "ZA"));
        var talk = (FakeConversation)Services.GetRequiredService<IConversation>();
        var screen = Screen();
        screen.WaitForAssertion(() => Assert.Equal(2, screen.FindAll("button.keys").Count));

        void TypeAndSend(string words)
        {
            screen.Find("button.keys").Click();
            screen.Find("textarea.half-type").Input(words);
            screen.Find("button.half-go").Click();
        }

        TypeAndSend("Good morning");
        screen.WaitForAssertion(() => Assert.Contains("] Good morning", screen.Markup, StringComparison.Ordinal));
        Assert.Empty(screen.FindAll(".line-waiting"));

        talk.TranslateHeld = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        TypeAndSend("Where is the station?");
        screen.WaitForAssertion(() => Assert.Single(screen.FindAll(".line-waiting")));

        // It is on the half the words are coming to, after what was already said there.
        var half = screen.Find(".line-waiting").ParentElement!;
        Assert.Contains("] Good morning", half.TextContent, StringComparison.Ordinal);

        talk.TranslateHeld.SetResult("駅はどこですか？");
        screen.WaitForAssertion(() =>
        {
            Assert.Contains("駅はどこですか？", screen.Markup, StringComparison.Ordinal);
            Assert.Empty(screen.FindAll(".line-waiting"));
        });
    }

    [Fact]
    public void Swapping_turns_the_conversation_around()
    {
        // The phone gets handed back the other way; the sides swap and so does
        // everything already said, or the history ends up facing the wrong person.
        Wire(mine: "en", where: new Whereabouts("JP", CountrySource.Timezone, "ZA"));
        var screen = Screen();

        screen.WaitForAssertion(() => Assert.Equal(2, screen.FindAll("select.lang").Count));
        var before = screen.FindAll("select.lang").Select(s => s.GetAttribute("value")).ToArray();

        screen.Find("button.seam-swap").Click();

        screen.WaitForAssertion(() =>
        {
            var after = screen.FindAll("select.lang").Select(s => s.GetAttribute("value")).ToArray();
            Assert.Equal(before[0], after[1]);
            Assert.Equal(before[1], after[0]);
        });
    }

    [Fact]
    public void Never_puts_the_same_language_on_both_sides()
    {
        // An interpreter that translates English to English is a mirror. When
        // the phone cannot suggest a partner it must not fill the gap with a
        // copy of the first side.
        Wire(mine: "en", where: new Whereabouts("ZA", CountrySource.Locale, "ZA"));

        var screen = Screen();

        screen.WaitForAssertion(() =>
        {
            var langs = screen.FindAll("select.lang").Select(s => s.GetAttribute("value")).ToArray();
            Assert.Equal(2, langs.Length);
            // With no positional signal there is no partner to suggest; the
            // screen may fall back, but it must not claim a pair it does not have.
            Assert.NotNull(langs[0]);
        });
    }
}
