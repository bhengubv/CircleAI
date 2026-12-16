// LanguagesSearchTests.cs
//
// The box that narrows seventy-nine languages down to one.
//
// It wrote its value back with value= and read it with a handler of its own, so every draw put the last text the
// page knew over whatever had been typed since. On the P30 on 2026-12-16 "Italian" became "talian" at the speed a
// person types, and "IItalianItalian" faster than that, which matches nothing.

using System.Text.RegularExpressions;
using Bunit;
using CircleAI.Assistant;
using CircleAI.Samples.Shared.Pages;
using Microsoft.Extensions.DependencyInjection;

namespace CircleAI.Samples.Ui.Tests;

// Alias, inside the namespace: the page shares its name with a namespace of the library, which wins from outside it.
using Languages = CircleAI.Samples.Shared.Pages.Languages;

public class LanguagesSearchTests : TestContext
{
    [Fact]
    public void Typing_narrows_the_list_and_emptying_the_box_brings_it_back()
    {
        this.WireEverything();
        Services.AddSingleton<IVoiceHost>(new FakeVoiceHost
        {
            Catalogue = [new VoiceRow("en", 1), new VoiceRow("it", 1), new VoiceRow("ja", 1)],
        });
        var page = RenderComponent<Languages>();
        page.WaitForAssertion(() => Assert.Equal(3, page.FindAll(".card").Count));

        foreach (var sofar in new[] { "I", "It", "Ita", "Ital", "Itali", "Italia", "Italian" })
        {
            page.Find("input.search").Input(sofar);
            Assert.Equal(sofar, page.Find("input.search").GetAttribute("value"));
        }
        Assert.Equal("Italian", Assert.Single(page.FindAll(".card .card-title").ToList()).TextContent.Trim());
        Assert.Contains("1 of 3 match “Italian”", page.Find(".status").TextContent);

        page.Find("input.search").Input("");
        Assert.Equal(3, page.FindAll(".card").Count);
    }

    [Fact]
    public void No_text_box_in_the_app_writes_its_value_back_over_what_is_being_typed()
    {
        // WHAT A TEST WITH NO KEYBOARD CANNOT SEE. A test sets the whole text at once and waits for the page; a
        // phone's keyboard is three letters ahead by the time the page has drawn the first. So the shape is what is
        // checked: a box that is read on every letter has to be bound (@bind), which keeps the two in step.
        var offenders = new List<string>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(SourceTree.SharedUi, "Pages"), "*.razor"))
        {
            foreach (Match box in Regex.Matches(File.ReadAllText(file), @"<(?:input|textarea)\b[^>]*>", RegexOptions.Singleline))
                if (Regex.IsMatch(box.Value, @"\svalue=""@") && box.Value.Contains("@oninput", StringComparison.Ordinal))
                    offenders.Add($"{Path.GetFileName(file)}: {box.Value}");
        }
        Assert.Empty(offenders);
    }
}
