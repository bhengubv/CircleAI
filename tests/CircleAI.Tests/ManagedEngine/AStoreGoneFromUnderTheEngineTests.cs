// AStoreGoneFromUnderTheEngineTests.cs
//
// ANDROID EMPTIED THE FOLDER THE BRAIN'S STORES LIVE IN, WITH THE BRAIN LOADED (AngelDust, 2026-12-18). The stores - the
// head's by script and the feed-forward's tiles - are kept in the platform's cache folder, and a phone 98% full had it
// emptied some time between 04:36 and 11:07. The 9B stayed loaded; the next question opened the feed-forward's store, found
// no file and failed with FileNotFoundException. The healer took that for a damaged model, found the model whole, gave up
// for an hour, and every question was told "Part of my brain needs repairing" until the service was restarted by hand.
//
// These run the engine itself through the same thing: a load that found both stores, the folder deleted under it, and the
// questions after. Each is answered as before; the stores come back, checked against the model; and the feed-forward's is
// read again as soon as it is written, not at the next load - after the restart that day the 9B read its feed-forward from
// its own file, repacked each pass, for the whole session.
//
// "AS BEFORE" IS AS FAR AS A TURN HERE CAN SHOW IT. The synthetic model's twelve tokens for "Hello" decode to no words, so
// two turns compared here agree on their length and on why they stopped, and on nothing finer. That the numbers are the
// same is proven where it can be seen: each store written again is checked against the model (": 0 of", asserted below),
// and FfnStoreTests shows a model reading its head and feed-forward from their stores computing what the copy did, to the bit.
//
// HOW IT RUNS ON A PC: as TheIndexOnTheEnginesIdleClockTests does - the vector kernel's layout switched on for the process,
// a synthetic model that speaks, and the phone's memory given in its place - so these run alone, in that collection.

using CircleAI.Core.Logging;
using CircleAI.Inference;
using CircleAI.Inference.Managed;
using CircleAI.Inference.Managed.Gguf;
using CircleAI.Inference.Managed.Model;
using CircleAI.Inference.Managed.Runtime;
using Xunit;
using Xunit.Abstractions;

namespace CircleAI.Tests;

[Collection(nameof(TheEngineAloneCollection))]
public sealed class AStoreGoneFromUnderTheEngineTests : IDisposable
{
    private const long Mb = 1L << 20;

    private readonly ITestOutputHelper _output;
    private readonly List<string> _said = [];
    private readonly IDisposable _listening;
    private readonly string _root = Directory.CreateTempSubdirectory("store-gone-").FullName;
    private readonly string _store;
    private readonly string _model;

    private readonly bool _paired = LanguageModel.PairedForTest;
    private readonly Func<PhoneMemory>? _reading = MemoryNow.ReadingForTest;

    public AStoreGoneFromUnderTheEngineTests(ITestOutputHelper output)
    {
        _output = output;
        _store = Directory.CreateDirectory(Path.Combine(_root, "store")).FullName;
        _model = Path.Combine(_root, "The-Model-PTQ1_0.gguf");
        File.WriteAllBytes(_model, SyntheticQwen35.Build(GgmlType.PTQ1_0, seed: 502, layers: 4, folded: ["ffn_down"], speaks: true));
        LanguageModel.PairedForTest = true;
        MemoryNow.ReadingForTest = () => new PhoneMemory(900 * Mb, null, null);
        _listening = CircleLog.AddSink(new Listening(_said));
    }

    public void Dispose()
    {
        _listening.Dispose();
        LanguageModel.PairedForTest = _paired;
        MemoryNow.ReadingForTest = _reading;
        lock (_said)
        {
            foreach (var line in _said.Where(l => l.Contains("store", StringComparison.Ordinal)))
                _output.WriteLine(line);
        }
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class Listening(List<string> said) : ICircleLogSink
    {
        public void Write(in CircleLogLine line)
        {
            lock (said) said.Add(line.Message);
        }
    }

    private string Head => Path.Combine(_store, Path.GetFileName(_model) + ".head");

    private string Ffn => Path.Combine(_store, Path.GetFileName(_model) + ".ffn");

    private ManagedChatGenerator Load() =>
        ManagedChatGenerator.Load(_model,
            new ManagedGeneratorOptions { ContextLength = 512, Threads = 2, StoreDirectory = _store, PrimedStartDirectory = "" });

    private static void StoreWorkDone(ManagedChatGenerator engine) =>
        Assert.True(engine.StoreWork is null || engine.StoreWork.Wait(TimeSpan.FromSeconds(60)), "the store work did not finish in a minute");

    // IDLE AS THE 9B WAS BEFORE THE FOLDER WENT: its warm feed-forward let go by the idle clock ("idle 180 s"), so the next
    // question opens its store again.
    private static void Cool(ManagedChatGenerator engine)
    {
        engine.LastUsedFfnForTest(TimeSpan.FromHours(1));
        engine.IdleNow();
    }

    // What the engine said that has all of these words in it.
    private string[] Said(params string[] parts)
    {
        lock (_said) return [.. _said.Where(l => parts.All(p => l.Contains(p, StringComparison.Ordinal)))];
    }

    private static GenerationOptions SomeWords => new() { Temperature = 0, MaxTokens = 12, Budget = PowerBudget.None };

    private static readonly ChatMessage[] Hello = [new("user", "Hello")];

    // WHAT A TURN GAVE, WHOLE: how many tokens it wrote, why it stopped, its words and its thought. The synthetic model's
    // weights are random - what it says means nothing - and its words for "Hello" are blank: the first run of this test
    // (18 Dec) asked for words and failed on that alone. So a turn is compared by all of it, never by its words alone.
    private async Task<string> Asked(ManagedChatGenerator engine)
    {
        var reply = await engine.GenerateResponseAsync(Hello, SomeWords);
        var said = FormattableString.Invariant($"{reply.TokensOut} tokens ({reply.FinishReason}): words [{Shown(reply.Text)}] thought [{Shown(reply.ReasoningContent)}]");
        _output.WriteLine(said);
        return said;
    }

    // A reply as the test's output can carry it: anything but printable ASCII written as its code - random bytes are
    // control characters as often as not, and those have no place in the results file.
    private static string Shown(string? text) =>
        text is null ? "none" : string.Concat(text.Select(c => c is >= ' ' and <= '~' and not '\\' ? c.ToString() : FormattableString.Invariant($"\\u{(int)c:X4}")));

    [Fact]
    public async Task The_folder_emptied_under_a_loaded_brain_is_written_again_and_every_question_is_answered_as_before()
    {
        // THE LOAD AngelDust's 9B HAD AT 04:36: both stores found on flash, the feed-forward read from its own, pre-tiled.
        using (var first = Load()) StoreWorkDone(first);
        Assert.True(File.Exists(Head) && File.Exists(Ffn), "the first load did not leave both stores on flash");
        using var engine = Load();
        StoreWorkDone(engine);
        Assert.NotEmpty(Said("the feed-forward is read from its store on flash, pre-tiled"));
        var before = await Asked(engine);
        Cool(engine);

        // ANDROID EMPTIES THE CACHE FOLDER.
        Directory.Delete(_store, recursive: true);

        // The question after it. It threw FileNotFoundException for the feed-forward's store before this was fixed.
        var after = await Asked(engine);
        Assert.Equal(before, after);
        Assert.Single(Said("the feed-forward's store is gone from", "read from the model's own file"));
        Assert.Single(Said("the head's store was gone from", "written again", ": 0 of"));
        Assert.True(File.Exists(Head), "the head's store was not written again");

        // The feed-forward's store comes back beside the turns, checked against the model...
        StoreWorkDone(engine);
        Assert.Single(Said("the feed-forward's store written again", ": 0 of"));
        Assert.True(File.Exists(Ffn), "the feed-forward's store was not written again");

        // ...and the next question that finds the engine cold reads it, pre-tiled, and is answered as before.
        Cool(engine);
        var later = await Asked(engine);
        Assert.Equal(before, later);
        Assert.Single(Said("the feed-forward's store is on flash: from this turn it is read pre-tiled"));

        // NOT the healer's way: nothing is said to be damaged or fetched.
        Assert.Empty(Said("damaged"));
    }

    [Fact]
    public async Task A_load_that_writes_its_feed_forward_store_reads_it_from_the_next_question_not_the_next_load()
    {
        // A FIRST LOAD - after an install, or after the folder was emptied and the service restarted - finds no store:
        // it reads the feed-forward from the model's own file and writes the store beside the turns.
        using var engine = Load();
        var first = await Asked(engine);
        StoreWorkDone(engine);
        Assert.True(File.Exists(Ffn), "the load did not write the feed-forward's store");

        Cool(engine);
        var second = await Asked(engine);
        Assert.Equal(first, second);
        Assert.Single(Said("the feed-forward's store is on flash: from this turn it is read pre-tiled"));

        // And the next load reads the same store, and is answered as before.
        engine.Dispose();
        using var again = Load();
        StoreWorkDone(again);
        Assert.Equal(first, await Asked(again));
    }
}
