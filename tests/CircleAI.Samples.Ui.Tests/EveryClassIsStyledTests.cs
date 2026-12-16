// EveryClassIsStyledTests.cs
//
// A class no stylesheet mentions is a piece of a screen nobody has dressed.
//
// On the P30 on 2026-12-16 the first three buttons the chat offers were the browser's own grey ones, touching.
// The screen that reads pictures was one of its file pickers and a small grey box; so was the row under Transcribe's
// Start button. Find, Music, sending the app to somebody, and the notice that Circle AI's other half is missing had
// never had a rule written for them at all. Every one of those screens had tests, and every test passed: nothing
// about a missing style fails to compile, to render, or to be found by its class.

using System.Text.RegularExpressions;

namespace CircleAI.Samples.Ui.Tests;

/// <summary>The app's own source, for the few things that can only be checked there.</summary>
internal static class SourceTree
{
    /// <summary>The shared screens' project folder.</summary>
    public static string SharedUi
    {
        get
        {
            var dir = AppContext.BaseDirectory;
            while (dir is not null && !File.Exists(Path.Combine(dir, "CircleAI.sln"))) dir = Path.GetDirectoryName(dir);
            Assert.NotNull(dir);
            return Path.Combine(dir!, "samples", "CircleAI.Samples.Hybrid", "CircleAI.Samples.Shared");
        }
    }
}

public class EveryClassIsStyledTests
{
    // Names that carry no look of their own: a hook for a test or for the reader, on an element another class dresses.
    private static readonly HashSet<string> HooksOnly =
    [
        "Languages:size", "Settings:allow", "Settings:row-now", "Settings:row-tech",
        "Translate:half-bottom", "Wolverine:health", "OptimisingNotice:optimising-failed",
    ];

    private static List<string> Screens() =>
        [.. new[] { "Pages", "Components" }.SelectMany(folder =>
            Directory.EnumerateFiles(Path.Combine(SourceTree.SharedUi, folder), "*.razor")
                .Order(StringComparer.Ordinal)
                .Select(file => Path.Combine(folder, Path.GetFileName(file))))];

    public static TheoryData<string> EveryScreen()
    {
        var data = new TheoryData<string>();
        foreach (var screen in Screens()) data.Add(screen);
        return data;
    }

    [Theory]
    [MemberData(nameof(EveryScreen))]
    public void Every_class_it_uses_has_a_rule(string screen)
    {
        var file = Path.Combine(SourceTree.SharedUi, screen);
        var name = Path.GetFileNameWithoutExtension(file);
        var css = File.ReadAllText(Path.Combine(SourceTree.SharedUi, "wwwroot", "app.css"));
        if (File.Exists(file + ".css")) css += File.ReadAllText(file + ".css");
        css = Regex.Replace(css, @"/\*.*?\*/", "", RegexOptions.Singleline);       // a comment is not a rule

        // The names written out in class="..."; what an expression adds is left to the tests that render it.
        var used = Regex.Matches(File.ReadAllText(file), @"class=""([^""@]*)")
            .SelectMany(m => m.Groups[1].Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .Where(c => Regex.IsMatch(c, "^[a-z][a-z0-9-]*$"))
            .Distinct();

        var bare = used.Where(c => !HooksOnly.Contains($"{name}:{c}"))
                       .Where(c => !Regex.IsMatch(css, $@"\.{Regex.Escape(c)}(?![\w-])"))
                       .ToList();
        Assert.True(bare.Count == 0, $"{screen} uses classes no stylesheet mentions: {string.Join(", ", bare)}");
    }

    [Fact]
    public void The_scan_finds_the_screens()
        => Assert.True(Screens().Count >= 20, "the scan found almost nothing, and a theory with no rows is green");
}
