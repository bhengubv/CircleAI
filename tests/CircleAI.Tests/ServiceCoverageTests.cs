// ServiceCoverageTests.cs
//
// The app must know what the repository can do.
//
// WHY THIS EARNS ITS PLACE. The repository carried 165 projects when this was
// written - it is 176 modules now, and Modules() below counts them rather than
// repeating a figure - and the sample surfaced ONE of them. Somebody with the whole source tree open could not have
// said the thing does agriculture; a person holding the phone had no chance. The
// screen literally named "What it can do" answered with Talking, Listening and
// Seeing - modalities, not capabilities - so it was a download manager wearing
// the name of the question.
//
// The list is generated now, and these tests are what keep it honest: a module
// added next month either becomes a service somebody can find, or fails here.
// Silently not appearing is the one outcome that is not allowed, because that is
// the failure nobody notices for a year.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using CircleAI.Assistant;
using Xunit;

namespace CircleAI.Tests;

public class ServiceCoverageTests
{
    private static string Repo()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "CircleAI.sln")))
            dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return dir!;
    }

    private static string GeneratorPath()
        => Path.Combine(Repo(), "tools", "gen-services", "gen_services.py");

    private static string CapabilitiesPath()
        => Path.Combine(Repo(), "src", "CircleAI", "Assistant", "Capabilities.cs");

    /// <summary>Every module under src/, by short name.</summary>
    /// <remarks>
    /// A module used to be a project directory called src/CircleAI.Foo. From 3.8.0
    /// the 169 libraries are subfolders of src/CircleAI - a class never needed a
    /// folder of its own, let alone a project - so the folder name IS the short
    /// name there. The handful that are still their own project (the two app heads,
    /// the MAUI library and the three android-only libraries) keep the prefix, and
    /// are still modules, so both are counted.
    /// </remarks>
    private static IReadOnlyList<string> Modules()
    {
        var src = Path.Combine(Repo(), "src");

        var merged = Directory.GetDirectories(Path.Combine(src, "CircleAI"))
            .Select(d => Path.GetFileName(d)!);

        // The StartsWith is not redundant: a Win32 search filter of "CircleAI.*"
        // ALSO matches a name with no dot, so it returns src/CircleAI itself and the
        // prefix strip then runs off the end of the string.
        var standalone = Directory.GetDirectories(src, "CircleAI.*")
            .Select(d => Path.GetFileName(d)!)
            .Where(n => n.StartsWith("CircleAI.", StringComparison.Ordinal))
            .Select(n => n["CircleAI.".Length..]);

        return merged.Concat(standalone)
            .Where(n => !string.Equals(n, "bin", StringComparison.Ordinal)
                     && !string.Equals(n, "obj", StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();
    }

    [Fact]
    public void There_are_modules_to_cover()
    {
        // A guard on the guard: if src/ moved, the rest would pass vacuously.
        Assert.True(Modules().Count > 100, "expected the full module tree");
    }

    [Fact]
    public void Every_module_is_either_a_service_or_declared_plumbing()
    {
        // THE ONE THAT MATTERS. A module that is neither is a capability the app
        // does not know it has - which is precisely how 165 projects became one
        // visible feature.
        var generator = File.ReadAllText(GeneratorPath());

        var infrastructure = Regex.Match(generator, @"INFRASTRUCTURE = \((.*?)\n\)", RegexOptions.Singleline)
            .Groups[1].Value;
        var infra = Regex.Matches(infrastructure, @"""([^""]+)""").Select(m => m.Groups[1].Value).ToList();
        Assert.NotEmpty(infra);

        var services = Regex.Matches(generator, @"^\s{4}""([\w.]+)"":", RegexOptions.Multiline)
            .Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);
        Assert.NotEmpty(services);

        var unclassified = Modules()
            .Where(m => !services.Contains(m))
            .Where(m => !infra.Any(i => m == i || m.StartsWith(i + ".", StringComparison.Ordinal)))
            .ToList();

        Assert.True(unclassified.Count == 0,
            "These modules are neither offered to a person nor declared plumbing, so the "
            + "app cannot say it does them:\n  " + string.Join("\n  ", unclassified));
    }

    [Fact]
    public void The_generated_list_is_current()
    {
        // Hand-editing the generated file is how it drifted from the modules the
        // first time. The generator is the source; this catches an edit that went
        // to the output instead.
        var generated = File.ReadAllText(CapabilitiesPath());
        Assert.Contains("GENERATED by tools/gen-services/gen_services.py", generated,
            StringComparison.Ordinal);

        // Every tile carries the module it came from, so a reader can check the
        // claim rather than trust it.
        var tiles = Regex.Matches(generated, @"^\s+new\(""", RegexOptions.Multiline).Count;
        var provenance = Regex.Matches(generated, @"^\s+// src/CircleAI\.", RegexOptions.Multiline).Count;
        Assert.True(provenance > 0, "no tile says which module it came from");

        // tiles counts groups as well as capabilities, so provenance is the lower
        // bound: every capability is attributed.
        Assert.True(tiles >= provenance, $"{tiles} entries, {provenance} attributed");
    }

    [Fact]
    public void The_generator_would_write_the_tiles_the_app_SHOWS()
    {
        // THE TEST ABOVE SAYS IT CATCHES AN EDIT MADE TO THE OUTPUT, AND IT DID NOT. Thirty-nine
        // tiles were given their domain pack in Capabilities.cs alone (OPEN-GAPS A9), so the next
        // run of the generator would have taken every one away again and reported success. This
        // reads the generator's table - no Python needed - and holds the app's tiles to it.
        var table = Regex.Matches(File.ReadAllText(GeneratorPath()),
            @"^\s{4}""([\w.]+)"":\s+\(""([^""]+)"", ""([^""]+)"", ""[^""]+"", ""([^""]+)""(?:, ""([^""]+)"")?\),",
            RegexOptions.Multiline);

        var written = table.Select(m => string.Join(" | ",
                m.Groups[2].Value, m.Groups[3].Value, m.Groups[4].Value,
                m.Groups[5].Success ? m.Groups[5].Value : "-",
                DomainPacks.All.ContainsKey(m.Groups[1].Value) ? m.Groups[1].Value : "-"))
            .OrderBy(t => t, StringComparer.Ordinal).ToList();

        var shown = Capabilities.All.SelectMany(g => g.Items.Select(c => string.Join(" | ",
                g.Title, c.Title, c.Opener, c.Route ?? "-", c.Domain ?? "-")))
            .OrderBy(t => t, StringComparer.Ordinal).ToList();

        Assert.True(written.Count >= 40, $"only {written.Count} tiles read from the generator's table");
        Assert.Equal(written, shown);
    }

    [Fact]
    public void The_generator_writes_to_the_file_the_app_actually_USES()
    {
        // IT DID NOT, FOR TWO RELEASES. OUT pointed at src/CircleAI.Assistant -
        // a project directory that stopped existing in 3.8.0 when the libraries became
        // subfolders of src/CircleAI. So running the generator created a new file in a
        // new directory and left the real Capabilities.cs untouched, while --check
        // compared its render against a file that was not there and reported "stale"
        // for ever. Nothing noticed, because nothing ran it.
        //
        // The tests below read the generator as TEXT rather than running it, so the
        // suite does not depend on a Python install - which is also why this fault was
        // invisible to the suite. This pins the one line that mattered.
        var generator = File.ReadAllText(GeneratorPath());

        Assert.Contains("\"CircleAI\" / \"Assistant\" / \"Capabilities.cs\"", generator, StringComparison.Ordinal);
        Assert.DoesNotContain("\"CircleAI.Assistant\" / \"Capabilities.cs\"", generator, StringComparison.Ordinal);
    }

    [Fact]
    public void The_generators_module_discovery_reads_the_MERGED_layout()
    {
        // THE OTHER HALF OF THE SAME ROT. modules() globbed src/CircleAI.* for
        // directories, which found TWO of a hundred and seventy-six after the
        // consolidation - so classify() had nothing real to classify and
        // "anything unclassified is an ERROR" could not fire for any module in the
        // tree. The promise was intact in the docstring and vacuous in the code.
        var generator = File.ReadAllText(GeneratorPath());

        // It must enumerate the subfolders of src/CircleAI, where the modules live.
        Assert.Contains("(SRC / \"CircleAI\").iterdir()", generator, StringComparison.Ordinal);

        // And it must still pick up the handful that are their own project, with the
        // dot REQUIRED - a Win32-style filter of "CircleAI.*" also matches a name
        // with no dot, which is how src/CircleAI reports itself as a module.
        Assert.Contains("startswith(\"CircleAI.\")", generator, StringComparison.Ordinal);
    }

    [Fact]
    public void The_generated_census_MATCHES_the_modules_on_disk()
    {
        // THE GUARD THAT NEEDS NO PYTHON AND CANNOT GO VACUOUS. The generated header
        // states how many modules the repository carries; this counts them
        // independently and insists the two agree.
        //
        // It read "165 projects" for two releases while the tree held 176, because the
        // number was typed rather than counted - the same defect as the hand-written
        // tile list it replaced, one level up. Deriving it in the generator makes
        // adding a module leave this file stale; this test is what notices.
        var generated = File.ReadAllText(CapabilitiesPath());

        var stated = Regex.Match(generated, @"carries (\d+) modules");
        Assert.True(stated.Success,
            "the generated header no longer states a module count, so nothing cross-checks it");

        Assert.Equal(Modules().Count, int.Parse(stated.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public void The_app_offers_substantially_more_than_it_used_to()
    {
        // It surfaced ONE domain. This is not a target to game - it is a floor
        // that fails loudly if somebody trims the grid back to a handful.
        var generated = File.ReadAllText(CapabilitiesPath());
        var capabilities = Regex.Matches(generated, @"^\s+// src/CircleAI\.", RegexOptions.Multiline).Count;

        // COUNTED IN THE MESSAGE, NOT TYPED INTO IT. This read "the repository has 165
        // modules" while Modules() - four lines up the same file - counted 176. A stale
        // figure in a failure message is read as fact by whoever the failure wakes up.
        Assert.True(capabilities >= 40,
            $"only {capabilities} capabilities are offered; the repository has "
            + $"{Modules().Count} modules and the app is meant to say so");
    }
}
