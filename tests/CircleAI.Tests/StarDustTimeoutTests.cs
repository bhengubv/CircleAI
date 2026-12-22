// StarDustTimeoutTests.cs
//
// STARDUST, 2026-12-12: a Pixel Watch 3 (armeabi-v7a only) running the C# 2B on its 32-bit kernels, reading and writing a
// token every two and a half seconds. "explain rain" through B! never got an answer: the tool turn handed it three tools'
// schemas - 618 tokens, twenty-five minutes of reading - the deadline that counted only words stopped it 48 tokens in,
// the word "explain" drew a skill on money and scams, a watch whose speed was never measured would have thought for 256
// tokens before a word, and an answer of 512 tokens would have taken twenty-one minutes for a caller that waits ten.
//
// Each guard the service now keeps is pinned here, deterministically, with no model and no watch: what is retrieved,
// what a tool turn may afford, a deadline that counts progress and an answer that has an end, notes and answers sized to
// the device, readiness read from real answers, a stop that lands while a prompt is read, a brain still letting go of the
// last answer, a retry that runs no tool twice, and a smaller job after a memory kill.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using CircleAI.Assistant;
using CircleAI.Assistant.Lifecycle;
using CircleAI.Assistant.Requests;
using CircleAI.Core;
using CircleAI.Hosting;
using CircleAI.Inference;
using CircleAI.Linking;
using CircleAI.SelfKnowledge;
using CircleAI.Skills;
using CircleAI.Tools;
using Xunit;

namespace CircleAI.Tests;

[Collection(nameof(BrainSpeedCollection))]
public sealed class StarDustTimeoutTests : IDisposable
{
    private const string TheWatch = "Ternary-Bonsai-2-2B";

    // How long a test waits for a step it is owed: a guard that breaks fails the test, never hangs it.
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);
    private readonly string _dir = Directory.CreateTempSubdirectory("circleai-stardust-").FullName;
    private readonly string _placeholder;
    private readonly List<IDisposable> _owned = [];

    public StarDustTimeoutTests()
    {
        _placeholder = Path.Combine(_dir, "placeholder.model");
        File.WriteAllText(_placeholder, "placeholder");
        ToolJournal.Root = Path.Combine(_dir, "tools-run");
    }

    public void Dispose()
    {
        BrainSpeed.Measured = null;
        ToolJournal.Root = Path.Combine(Path.GetTempPath(), "CircleAI", "tools-run");
        foreach (var d in _owned) d.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { /* temp */ }
    }

    private SqliteAskStore Store(string name)
    {
        var store = new SqliteAskStore(Path.Combine(_dir, name));
        _owned.Add(store);
        return store;
    }

    // ── what is retrieved ───────────────────────────────────────────────────

    /// <summary>A store that matches any word of the query against a skill's name and tags, as the device's index does.</summary>
    private sealed class WordStore : ISkillStore
    {
        private readonly InMemorySkillStore _inner = new();

        public Task<IReadOnlyList<SkillSummary>> ListAsync(CancellationToken cancellationToken = default) => _inner.ListAsync(cancellationToken);
        public Task<SkillDetail?> GetAsync(string id, CancellationToken cancellationToken = default) => _inner.GetAsync(id, cancellationToken);
        public Task<SkillDetail> UpsertAsync(string? id, SkillDraft draft, CancellationToken cancellationToken = default) => _inner.UpsertAsync(id, draft, cancellationToken);
        public Task DeleteAsync(string id, CancellationToken cancellationToken = default) => _inner.DeleteAsync(id, cancellationToken);

        public async Task<IReadOnlyList<SkillSummary>> SearchAsync(string query, CancellationToken cancellationToken = default)
        {
            // The words the device's index searches on (SqliteSkillStore): split on punctuation, no function words.
            var words = SearchTerms.Significant(query);
            var all = await _inner.ListAsync(cancellationToken);
            return all.Where(s => words.Any(w => s.Tags.Any(t => string.Equals(t, w, StringComparison.OrdinalIgnoreCase))
                                                 || s.Name.Split(' ').Any(n => string.Equals(n, w, StringComparison.OrdinalIgnoreCase))))
                      .ToList();
        }
    }

    private static SkillDraft MoneySkill() => new(
        "Money markets and avoiding scams",
        "How money markets work, and the scams to avoid.",
        "Ask who regulates a scheme before you pay anything. A promise of fixed high returns is a warning sign.",
        ["money", "scams", "explain"]);

    [Fact]
    public async Task Explain_rain_draws_no_skill_on_the_word_explain()
    {
        var store = new WordStore();
        await store.UpsertAsync("money-markets-and-avoiding-scams", MoneySkill());

        // The index does find it on the word - as StarDust's did, 536 characters of it - so the guard is the builder's.
        Assert.Contains(await store.SearchAsync("explain rain"), s => s.Id == "money-markets-and-avoiding-scams");
        var builder = new SkillContextBuilder(store, maxChars: 600);
        Assert.Equal(string.Empty, await builder.BuildContextAsync("explain rain", spoken: false, CancellationToken.None));

        // And a skill about rain is still found by its own word, the money skill still not.
        await store.UpsertAsync("weather", new SkillDraft("Weather", "Rain, storms and the seasons.",
            "Rain falls when water vapour in a cloud cools into drops too heavy to stay up.", ["rain", "weather"]));
        var notes = await builder.BuildContextAsync("explain rain", spoken: false, CancellationToken.None);
        Assert.Contains("weather", notes, StringComparison.Ordinal);
        Assert.DoesNotContain("money", notes, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("explain")]
    [InlineData("describe")]
    [InlineData("define")]
    [InlineData("summarise")]
    [InlineData("summarize")]
    public void A_verb_that_asks_for_an_answer_is_not_what_the_question_is_about(string verb)
    {
        var terms = SearchTerms.Subject(verb + " rain");
        Assert.DoesNotContain(verb, terms);
        Assert.Contains("rain", terms);

        // Still a word of the question everywhere else: "Can you explain?" asks to have something explained, not what the
        // assistant can do, and a stopword left it nothing but "can".
        Assert.Contains(verb, SearchTerms.Significant(verb + " rain"));
        Assert.False(OverviewQuestion.Matches($"Can you {verb}?"), $"\"Can you {verb}?\" was answered with what the assistant can do");
        Assert.True(OverviewQuestion.Matches("What can you do?"));
    }

    private static SkillDraft WorkSkill(string name) => new(name, name + ", at work.", "Know your rights where you work.", ["work", "rights"]);

    [Fact]
    public async Task How_do_vaccines_work_draws_no_skill_on_the_word_work()
    {
        // StarDust: four skills tagged "work" - 504 characters on employment - went in front of a question about medicine.
        var store = new WordStore();
        foreach (var name in new[] { "Your rights at work", "If you are dismissed unfairly", "Working in the building trade", "Build your CV" })
            await store.UpsertAsync(name.ToLowerInvariant().Replace(' ', '-'), WorkSkill(name));
        var builder = new SkillContextBuilder(store, maxChars: 600);

        Assert.Equal(string.Empty, await builder.BuildContextAsync("How do vaccines work?", spoken: false, CancellationToken.None));
        Assert.Equal(string.Empty, await builder.BuildContextAsync("Explain how vaccines work", spoken: false, CancellationToken.None));

        // The index does find them on the word, as StarDust's did - so the guard is the builder's.
        Assert.Equal(4, (await store.SearchAsync("How do vaccines work?")).Count);

        // "Work" that is the subject - a thing to have - still draws them.
        Assert.Contains("your-rights-at-work", await builder.BuildContextAsync("How do I find work?", spoken: false, CancellationToken.None), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("How do vaccines work?", "vaccines")]
    [InlineData("How does UIF work?", "UIF")]
    [InlineData("explain how loans work", "loans")]
    [InlineData("How do the brakes on a car work", "brakes car")]
    [InlineData("How does it work?", "")]
    [InlineData("How do I find work?", "find work")]
    [InlineData("How do we get work in Durban", "work Durban")]
    [InlineData("How do people look for work?", "people look work")]
    [InlineData("How does the work permit process work?", "work permit process")]
    public void What_a_how_does_it_work_question_is_about(string question, string about)
    {
        Assert.Equal(about.Split(' ', StringSplitOptions.RemoveEmptyEntries), SearchTerms.Subject(question));
    }

    // ── a brain like the watch's, for the service ───────────────────────────

    /// <summary>
    /// A brain that measures its reading, as the C# engine does: a word is a token, and each costs what the watch's does.
    /// Its tools' schemas are a block of their own unless it has read them already (in the gaps).
    /// </summary>
    private sealed class WatchBrain : IToolCallingGenerator, IReadingGenerator
    {
        public List<(List<ChatMessage> Messages, GenerationOptions? Options, bool Streamed)> Calls { get; } = [];
        public TimeSpan? ReadCost { get; init; } = TimeSpan.FromMilliseconds(2500);
        public TimeSpan? WriteCost { get; init; }   // none measured since it was loaded, unless a test says
        public double? SpeedAllowed { get; init; }  // what its processor is allowed of its top speed; null: it does not say
        public int ToolBlock { get; init; } = 609;
        public int ToolsRead { get; init; }
        public IReadOnlyList<ChatMessage> Held { get; init; } = [];
        public string Answer { get; init; } = "Rain is water falling from clouds.";

        public int Unread(IReadOnlyList<ChatMessage> messages, IReadOnlyList<ToolDefinition>? tools)
        {
            var shared = 0;
            while (shared < Held.Count && shared < messages.Count && Held[shared].Content == messages[shared].Content) shared++;
            return messages.Skip(shared).Sum(Words) + (tools is { Count: > 0 } offered && offered.Count != ToolsRead ? ToolBlock : 0);
        }

        public Task<bool> PrimeAsync(IReadOnlyList<ChatMessage> messages, IReadOnlyList<ToolDefinition>? tools, CancellationToken ct = default) =>
            Task.FromResult(true);

        public Task<string> GenerateAsync(IReadOnlyList<ChatMessage> messages, GenerationOptions? options = null, CancellationToken ct = default)
        {
            lock (Calls) Calls.Add((messages.ToList(), options, false));
            return Task.FromResult(Answer);
        }

        public async IAsyncEnumerable<string> StreamAsync(IReadOnlyList<ChatMessage> messages, GenerationOptions? options = null,
                                                         [EnumeratorCancellation] CancellationToken ct = default)
        {
            lock (Calls) Calls.Add((messages.ToList(), options, true));
            await Task.Yield();
            yield return Answer;
        }

        public void Dispose() { }
    }

    private static int Words(ChatMessage message) => (message.Content ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;

    private AIService Service(IChatGenerator brain, IToolBridge? bridge = null, ISkillStore? skills = null, IDeviceContext? device = null) => new(
        new AIOptions
        {
            ModelPath = _placeholder, ModelId = TheWatch, WarmOnStart = false, ToolBridge = bridge,
            SystemPrompt = "You are B!.", SkillStore = skills, DeviceContext = device,
        },
        modelLoader: null, generatorFactory: _ => brain, modelSelector: null, modelRegistry: null);

    private static InProcessBrainWorker Worker(AIService service) =>
        new(async ct =>
        {
            await service.StartAsync(ct);
            return new InProcessBrain(service, TheWatch);
        });

    private static async Task<List<BrainChunk>> All(IAsyncEnumerable<BrainChunk> chunks)
    {
        var list = new List<BrainChunk>();
        await foreach (var chunk in chunks) list.Add(chunk);
        return list;
    }

    private static BrainJob RainJob(bool tools) => new("rain", [new ChatMessage("user", "explain rain")], "explain rain", 512, false,
        DateTimeOffset.UtcNow.AddMinutes(2), Tools: tools, Until: DateTimeOffset.UtcNow.AddMinutes(8));

    // ── a tool turn and what it can afford ──────────────────────────────────

    [Fact]
    public async Task A_tool_turn_whose_tools_the_watch_cannot_read_in_its_time_is_answered_streamed_without_them()
    {
        var brain = new WatchBrain();
        await using var service = Service(brain, new CircleAIToolBridge(() => 64));
        await using var worker = Worker(service);

        var chunks = await All(worker.GenerateAsync(RainJob(tools: true), CancellationToken.None));

        Assert.Equal(brain.Answer, string.Concat(chunks.Select(c => c.Text)));
        var (_, options, streamed) = Assert.Single(brain.Calls);
        Assert.True(streamed, "the turn went to the tool loop and read 609 tokens of schemas");
        Assert.Null(options!.Tools);
    }

    [Fact]
    public async Task The_same_tool_turn_keeps_every_tool_once_the_watch_holds_them()
    {
        var brain = new WatchBrain { ToolsRead = 3 };   // read in the gaps between turns
        await using var service = Service(brain, new CircleAIToolBridge(() => 64));
        await using var worker = Worker(service);

        await All(worker.GenerateAsync(RainJob(tools: true), CancellationToken.None));

        // The tool loop, with every tool - and its answer read as it is written (GenerationOptions.OnAnswer).
        var (_, options, streamed) = Assert.Single(brain.Calls);
        Assert.Equal(3, options!.Tools!.Count);
        Assert.True(streamed);
    }

    /// <summary>A brain that takes its tools in its template and writes its answer a word at a time.</summary>
    private sealed class WordByWord(params string[] words) : IToolCallingGenerator
    {
        public Task<string> GenerateAsync(IReadOnlyList<ChatMessage> messages, GenerationOptions? options = null, CancellationToken ct = default) =>
            Task.FromResult(string.Concat(words));

        public async IAsyncEnumerable<string> StreamAsync(IReadOnlyList<ChatMessage> messages, GenerationOptions? options = null,
                                                         [EnumeratorCancellation] CancellationToken ct = default)
        {
            foreach (var word in words)
            {
                await Task.Yield();
                yield return word;
            }
        }

        public void Dispose() { }
    }

    [Fact]
    public async Task A_tool_turns_answer_reaches_the_caller_word_by_word_as_it_is_written()
    {
        await using var service = Service(new WordByWord("Rain ", "is ", "water ", "falling."), new CircleAIToolBridge(() => 64));
        await using var worker = Worker(service);

        var words = (await All(worker.GenerateAsync(RainJob(tools: true), CancellationToken.None)))
            .Where(c => c.Text.Length > 0).Select(c => c.Text).ToList();

        Assert.True(words.Count > 1, "the tool turn's answer came whole, after its last word");
        Assert.Equal("Rain is water falling.", string.Concat(words));
    }

    [Fact]
    public async Task A_tool_call_is_never_handed_on_as_words_while_it_is_written()
    {
        // The words before a call go on as they come; the call, written a piece at a time, never does - not even the
        // "<tool" that could have been the start of a word.
        var model = new WordByWord("Let me work it out. ", "<tool", "_call>\n<function=calculate>\n<parameter=expression>\n12 * 8\n",
                                   "</parameter>\n</function>\n</tool_call>");
        await using var service = new AIService(
            new AIOptions { ModelPath = _placeholder, WarmOnStart = false, ToolBridge = new CircleAIToolBridge(() => 64), AgenticMaxIterations = 1 },
            generatorFactory: _ => model);
        var shown = new List<string>();

        await service.AgenticChatAsync("What is 12 times 8?", new GenerationOptions().WithOnAnswer(shown.Add));

        Assert.Equal("Let me work it out. ", string.Concat(shown));
        Assert.DoesNotContain(shown, s => s.Contains('<'));
    }

    // ── what a tool gives back, read in the time left ───────────────────────

    /// <summary>
    /// A watch that searches the web for "Do lions purr too?" - writing <paramref name="before"/> first - and answers from what
    /// came back; it measures its reading as the C# engine does, a word a token, its tools read ahead in the gaps.
    /// </summary>
    private sealed class SearchingWatch(string before = "") : IToolCallingGenerator, IReadingGenerator
    {
        private const string Call = "<tool_call>\n<function=web_search>\n<parameter=query>\nDo lions purr\n</parameter>\n</function>\n</tool_call>";
        public List<List<ChatMessage>> Passes { get; } = [];
        public TimeSpan? ReadCost { get; init; } = TimeSpan.FromMilliseconds(2500);

        public int Unread(IReadOnlyList<ChatMessage> messages, IReadOnlyList<ToolDefinition>? tools) => messages.Sum(Words);

        public Task<bool> PrimeAsync(IReadOnlyList<ChatMessage> messages, IReadOnlyList<ToolDefinition>? tools, CancellationToken ct = default) =>
            Task.FromResult(true);

        public Task<string> GenerateAsync(IReadOnlyList<ChatMessage> messages, GenerationOptions? options = null, CancellationToken ct = default)
        {
            lock (Passes) Passes.Add(messages.ToList());
            return Task.FromResult(messages.Any(m => m.Role == "tool") ? "Lions roar; only small cats purr." : before + Call);
        }

        public async IAsyncEnumerable<string> StreamAsync(IReadOnlyList<ChatMessage> messages, GenerationOptions? options = null,
                                                         [EnumeratorCancellation] CancellationToken ct = default)
        {
            yield return await GenerateAsync(messages, options, ct);
        }

        public void Dispose() { }
    }

    /// <summary>A web search that gives back <paramref name="text"/>.</summary>
    private sealed class Search(string text) : IToolBridge
    {
        public IReadOnlyList<ToolDefinition> AvailableTools { get; } =
        [
            new ToolDefinition
            {
                Name = "web_search",
                Description = "Search the web",
                Parameters = new Dictionary<string, ToolParameter> { ["query"] = new() { Type = "string", Description = "What to look for" } },
                RequiredParameters = ["query"],
            },
        ];

        public Task<ToolResult> InvokeAsync(ToolInvocation invocation, CancellationToken ct = default) =>
            Task.FromResult(new ToolResult { ToolName = invocation.ToolName, Success = true, Result = text });
    }

    // Sixty sentences, six hundred words: twenty-five minutes of the watch's reading.
    private static string Pages() =>
        string.Join(" ", Enumerable.Range(1, 60).Select(i => $"Result {i} says that lions roar and do not purr at all."));

    [Fact]
    public async Task What_a_search_gives_back_is_cut_to_half_the_time_left_and_the_answer_reads_it()
    {
        // StarDust: the search came back as 318 tokens with less than five minutes left, and the answer ran to its end reading it.
        var watch = new SearchingWatch();
        await using var service = Service(watch, new Search(Pages()));

        var answer = await service.AgenticChatAsync("Do lions purr too?", new GenerationOptions { AnswerWithin = TimeSpan.FromMinutes(8) });

        Assert.Equal("Lions roar; only small cats purr.", answer);
        Assert.Equal(2, watch.Passes.Count);
        var read = watch.Passes[1];
        var result = Assert.Single(read, m => m.Role == "tool").Content;
        Assert.Contains("\"cut\": true", result, StringComparison.Ordinal);
        Assert.Contains("Result 1 says", result, StringComparison.Ordinal);
        Assert.DoesNotContain("Result 60 says", result, StringComparison.Ordinal);
        // Half of the eight minutes at 2.5 s a token: the pass that reads it reads no more than 96.
        Assert.True(read.Sum(Words) <= 96, $"the pass after the search reads {read.Sum(Words)} tokens");

        // A phone reads it whole, in a minute and a quarter.
        var phone = new SearchingWatch { ReadCost = TimeSpan.FromMilliseconds(125) };
        await using var fast = Service(phone, new Search(Pages()));
        await fast.AgenticChatAsync("Do lions purr too?", new GenerationOptions { AnswerWithin = TimeSpan.FromMinutes(8) });
        var whole = Assert.Single(phone.Passes[1], m => m.Role == "tool").Content;
        Assert.DoesNotContain("\"cut\"", whole, StringComparison.Ordinal);
        Assert.Contains("Result 60 says", whole, StringComparison.Ordinal);
    }

    [Fact]
    public async Task When_not_even_a_part_of_what_came_back_fits_the_words_already_written_are_the_answer()
    {
        // StarDust: "No, lions do not purr..." was written and handed on, then the search, then four minutes of reading it.
        var watch = new SearchingWatch("No, lions do not purr; they roar. ");
        await using var service = Service(watch, new Search(Pages()));
        var shown = new List<string>();

        var answer = await service.AgenticChatAsync("Do lions purr too?",
            new GenerationOptions { AnswerWithin = TimeSpan.FromSeconds(90) }.WithOnAnswer(shown.Add));

        Assert.Equal("No, lions do not purr; they roar.", answer);
        Assert.Single(watch.Passes);   // no pass to read what cannot be read
        Assert.Equal("No, lions do not purr; they roar. ", string.Concat(shown));

        // With nothing written before the call, the answer is given without it (2026-12-16): until then the least worth reading
        // was read whatever the time, and on StarDust the answer's end came before a word of it, two days running.
        var silent = new SearchingWatch();
        await using var again = Service(silent, new Search(Pages()));
        Assert.Equal("Lions roar; only small cats purr.",
            await again.AgenticChatAsync("Do lions purr too?", new GenerationOptions { AnswerWithin = TimeSpan.FromSeconds(90) }));
        Assert.Equal(2, silent.Passes.Count);
        var without = Assert.Single(silent.Passes[1], m => m.Role == "tool").Content;
        Assert.DoesNotContain("Result 1 says", without, StringComparison.Ordinal);
        Assert.Contains(NotRead, without, StringComparison.Ordinal);
    }

    // What the model is told of a result there was no time to read (AIService.ToolMessage).
    private const string NotRead = "\"result\": \"\", \"cut\": true";

    /// <summary>
    /// StarDust as its own log has it: a turn after a web search that reads 34 tokens with none of the result and a third of a
    /// token more for each character of it, at the speeds the watch had measured when the answer was planned.
    /// </summary>
    private sealed class MeasuredWatch(double readMs, double? allowed) : IToolCallingGenerator, IReadingGenerator
    {
        public List<List<ChatMessage>> Passes { get; } = [];
        public List<GenerationOptions?> Asked { get; } = [];
        public TimeSpan? ReadCost => TimeSpan.FromMilliseconds(readMs / (allowed ?? 1));
        public double? SpeedAllowed => allowed;

        public int Unread(IReadOnlyList<ChatMessage> messages, IReadOnlyList<ToolDefinition>? tools) =>
            messages.LastOrDefault(m => m.Role == "tool") is { } result
                ? 34 + (int)Math.Ceiling(0.37 * Math.Max(0, Result(result.Content).Length))
                : 20;

        private static string Result(string? message)
        {
            using var json = System.Text.Json.JsonDocument.Parse(message!);
            return json.RootElement.TryGetProperty("result", out var text) ? text.GetString() ?? string.Empty : string.Empty;
        }

        public Task<bool> PrimeAsync(IReadOnlyList<ChatMessage> messages, IReadOnlyList<ToolDefinition>? tools, CancellationToken ct = default) =>
            Task.FromResult(true);

        public Task<string> GenerateAsync(IReadOnlyList<ChatMessage> messages, GenerationOptions? options = null, CancellationToken ct = default)
        {
            lock (Passes) { Passes.Add(messages.ToList()); Asked.Add(options); }
            return Task.FromResult(messages.Any(m => m.Role == "tool") ? "No, lions do not purr."
                : "<tool_call>\n<function=web_search>\n<parameter=query>\ndo lions purr\n</parameter>\n</function>\n</tool_call>");
        }

        public async IAsyncEnumerable<string> StreamAsync(IReadOnlyList<ChatMessage> messages, GenerationOptions? options = null,
                                                         [EnumeratorCancellation] CancellationToken ct = default)
        {
            yield return await GenerateAsync(messages, options, ct);
        }

        public void Dispose() { }
    }

    // A search's results as long as StarDust's were: about 850 characters.
    private static string Found() => string.Join(" ", Enumerable.Range(1, 20).Select(i => $"Result {i:00} says lions roar and never purr."))[..819];

    [Theory]
    // 14 December, hot: 235 s left, read at 3.3 s a token when it was cooler. 66 tokens were begun; the end came 56 in.
    [InlineData(235, 3305, 2632, 0.8, false)]
    // 15 December, hot: 300 s left, 3.0 s a token when it was cooler. 66 were begun at 6.25 s each; the end came 48 in.
    [InlineData(300, 3038, 2857, 0.8, false)]
    // The same two where the kernel says nothing of the processor: the room kept for a watch to warm is enough.
    [InlineData(235, 3305, 2632, null, false)]
    [InlineData(300, 3038, 2857, null, false)]
    // 16 December, cool, four answers that came in time: each reads what it read then.
    [InlineData(337, 2707, 2381, 1.0, true)]
    [InlineData(343, 2356, 2857, 1.0, true)]
    [InlineData(356, 2363, 2226, 1.0, true)]
    [InlineData(360, 2121, 2905, 1.0, true)]
    public async Task On_a_hot_watch_a_search_that_cannot_be_read_in_time_is_not_begun(int seconds, double readMs, double writeMs, double? allowed, bool reads)
    {
        BrainSpeed.Measured = _ => null;
        var watch = new MeasuredWatch(readMs, allowed);
        await using var service = Service(watch, new Search(Found()));

        var answer = await service.AgenticChatAsync("Use web_search to find out whether lions purr.",
            new GenerationOptions { AnswerWithin = TimeSpan.FromSeconds(seconds), WriteCost = TimeSpan.FromMilliseconds(writeMs) });

        Assert.Equal("No, lions do not purr.", answer);
        Assert.Equal(2, watch.Passes.Count);
        var result = Assert.Single(watch.Passes[1], m => m.Role == "tool").Content;
        Assert.Equal(reads, result.Contains("Result 01 says", StringComparison.Ordinal));
        Assert.Equal(!reads, result.Contains(NotRead, StringComparison.Ordinal));

        // And what is read leaves time for an answer, the processor slowed as it was on 15 December: twice what was planned.
        if (!reads) Assert.True(watch.Unread(watch.Passes[1], null) * 6.25 < 300, "reading alone would take the answer's time");
    }

    [Fact]
    public async Task What_comes_back_short_is_read_whole_however_hot_the_watch()
    {
        // A sum comes back as two characters: leaving it out saves nothing, and the brain would do the arithmetic itself.
        BrainSpeed.Measured = _ => null;
        var watch = new MeasuredWatch(3305, 0.8);
        await using var service = Service(watch, new Search("96"));

        await service.AgenticChatAsync("What is 12 times 8?",
            new GenerationOptions { AnswerWithin = TimeSpan.FromSeconds(120), WriteCost = TimeSpan.FromMilliseconds(2632) });

        var result = Assert.Single(watch.Passes[1], m => m.Role == "tool").Content;
        Assert.Contains("\"96\"", result, StringComparison.Ordinal);
        Assert.DoesNotContain("\"cut\"", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task On_a_hot_watch_an_answer_is_sized_by_the_writing_the_processor_is_allowed_now()
    {
        // StarDust, 2026-12-16: the watch let its processor run at 1363 MHz of 1709, and a token took 3.25 s to write where it had
        // taken 2.61. What the service remembers was written on a cooler watch.
        BrainSpeed.Measured = _ => null;
        async Task<int?> Sized(double? allowed)
        {
            var watch = new WatchBrain { SpeedAllowed = allowed };
            await using var service = Service(watch);
            await foreach (var _ in service.StreamAsync([new ChatMessage("user", "explain rain")], new GenerationOptions
                           {
                               ReadWithin = TimeSpan.FromSeconds(3), AnswerWithin = TimeSpan.FromMinutes(8), MaxTokens = 512,
                               WriteCost = TimeSpan.FromMilliseconds(3200),
                           })) { }
            return watch.Calls[^1].Options!.MaxTokens;
        }

        Assert.Equal(109, await Sized(allowed: 1));      // as A_brain_loaded_a_moment_ago... has it
        Assert.Equal(109, await Sized(allowed: null));   // nothing known of the processor: as remembered
        Assert.Equal(87, await Sized(allowed: 0.8));     // four seconds a token
    }

    // ── notes and answers sized to the device ───────────────────────────────

    private sealed class Device : IDeviceContext
    {
        public string? ActiveAppId => "com.bhengubv.b";
        public string? Locale => "en-ZA";
        public string? TimeZoneId => "Africa/Johannesburg";
        public DateTimeOffset? LocalTime => new DateTimeOffset(2026, 12, 12, 16, 34, 0, TimeSpan.FromHours(2));
        public double? Latitude => null;
        public double? Longitude => null;
        public string? LocationHint => "Johannesburg, Gauteng, South Africa, in the north of the city near the park";
        public float? BatteryLevel => 0.7f;
        public bool? IsCharging => false;
        public string? NetworkType => "wifi";
        public float? CpuUsagePercent => null;
        public long? AvailableMemoryBytes => null;
        public CircleAI.Core.ThermalState? ThermalState => null;
        public long? StorageFreeBytes => null;
        public DateTimeOffset? LastActiveUtc => null;
    }

    private static async Task<List<ChatMessage>> Streamed(AIService service, WatchBrain brain, string question, TimeSpan? answerWithin)
    {
        // As the service asks a typed turn: three seconds to a first word, the answer's whole time, 512 tokens at most.
        await foreach (var _ in service.StreamAsync([new ChatMessage("user", question)],
                           new GenerationOptions { ReadWithin = TimeSpan.FromSeconds(3), AnswerWithin = answerWithin, MaxTokens = 512 })) { }
        return brain.Calls[^1].Messages;
    }

    [Fact]
    public async Task On_the_watch_the_standing_notes_go_and_the_question_stays()
    {
        // Time, place, battery, network and app: the same for any question, and on the watch more than they are worth.
        var watch = new WatchBrain();
        await using var service = Service(watch, device: new Device());
        var handed = await Streamed(service, watch, "explain rain", TimeSpan.FromMinutes(8));
        Assert.Equal("explain rain", handed[^1].Content);

        // On a phone reading eight a second they cost a moment, and stay.
        var phone = new WatchBrain { ReadCost = TimeSpan.FromMilliseconds(125) };
        await using var fast = Service(phone, device: new Device());
        Assert.Contains("Battery", (await Streamed(fast, phone, "explain rain", TimeSpan.FromMinutes(8)))[^1].Content, StringComparison.Ordinal);

        // And with no whole time given - background work - nothing is cut, as before.
        var unbounded = new WatchBrain();
        await using var background = Service(unbounded, device: new Device());
        Assert.Contains("Battery", (await Streamed(background, unbounded, "explain rain", answerWithin: null))[^1].Content, StringComparison.Ordinal);
    }

    // Ten facts, about 520 characters: inside the skills block's own ceiling on any device (600 on a small phone), and
    // about a hundred tokens - more than half of eight minutes reads at 2.5 s a token, far less than a phone's.
    private static async Task<WordStore> RainSkill()
    {
        var store = new WordStore();
        var body = string.Join(" ", Enumerable.Range(1, 10).Select(i => $"Rain fact {i} says that rain forms when vapour cools."));
        await store.UpsertAsync("weather", new SkillDraft("Weather", "Rain, storms and the seasons.", body, ["rain", "weather"]));
        return store;
    }

    [Fact]
    public async Task On_the_watch_a_long_note_is_cut_to_half_the_answers_time_from_its_end_and_the_question_stays_whole()
    {
        var watch = new WatchBrain();
        await using var service = Service(watch, skills: await RainSkill());
        var handed = (await Streamed(service, watch, "Why does rain fall?", TimeSpan.FromMinutes(8)))[^1].Content;

        Assert.EndsWith("Why does rain fall?", handed, StringComparison.Ordinal);
        Assert.Contains("Rain fact 1 says", handed, StringComparison.Ordinal);
        Assert.DoesNotContain("Rain fact 10 says", handed, StringComparison.Ordinal);
        Assert.True(Words(new ChatMessage("user", handed)) + 3 <= 96, "the turn reads more than half of eight minutes at 2.5 s a token");

        // A phone reads the whole note in the time.
        var phone = new WatchBrain { ReadCost = TimeSpan.FromMilliseconds(125) };
        await using var fast = Service(phone, skills: await RainSkill());
        Assert.Contains("Rain fact 10 says", (await Streamed(fast, phone, "Why does rain fall?", TimeSpan.FromMinutes(8)))[^1].Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task On_the_watch_the_answer_is_as_long_as_the_rest_of_its_time_holds()
    {
        BrainSpeed.Measured = id => id == TheWatch ? 0.4 : null;
        var watch = new WatchBrain();
        await using var service = Service(watch);

        await Streamed(service, watch, "explain rain", TimeSpan.FromMinutes(8));

        // Three quarters of eight minutes less the five tokens it reads, at 0.4 a second: 140, never the 512 asked for - and a
        // quarter of the time kept for a watch that grows hotter while it writes.
        Assert.Equal(140, watch.Calls[^1].Options!.MaxTokens);

        // Never measured here - as StarDust, whose answers never finished - it is sized at its reading speed, which on the
        // 32-bit kernels is its writing speed too.
        BrainSpeed.Measured = _ => null;
        await Streamed(service, watch, "explain rain", TimeSpan.FromMinutes(8));
        Assert.Equal(140, watch.Calls[^1].Options!.MaxTokens);

        // A phone that could write far more than was asked for keeps what was asked for.
        var phone = new WatchBrain { ReadCost = TimeSpan.FromMilliseconds(125) };
        await using var fast = Service(phone);
        await Streamed(fast, phone, "explain rain", TimeSpan.FromMinutes(8));
        Assert.Equal(512, phone.Calls[^1].Options!.MaxTokens);
    }

    [Fact]
    public async Task A_brain_loaded_a_moment_ago_sizes_its_first_answer_by_the_writing_the_service_remembers()
    {
        // The inference process remembers no speeds (BrainSpeed has nothing there), and a brain just built again after a
        // heat step has written nothing yet: StarDust read a token in 2.5 s and wrote one in 3.2.
        BrainSpeed.Measured = _ => null;
        var watch = new WatchBrain();
        await using var service = Service(watch);

        await foreach (var _ in service.StreamAsync([new ChatMessage("user", "explain rain")], new GenerationOptions
                       {
                           ReadWithin = TimeSpan.FromSeconds(3), AnswerWithin = TimeSpan.FromMinutes(8), MaxTokens = 512,
                           WriteCost = TimeSpan.FromMilliseconds(3200),
                       })) { }

        // Three quarters of eight minutes less the five tokens it reads (12.5 s), at 3.2 s a token written: 109 - not the 140
        // its reading allows.
        Assert.Equal(109, watch.Calls[^1].Options!.MaxTokens);

        // What the brain measured of its own writing since its load wins over what is remembered of the one before.
        var measured = new WatchBrain { WriteCost = TimeSpan.FromSeconds(4) };
        await using var again = Service(measured);
        await foreach (var _ in again.StreamAsync([new ChatMessage("user", "explain rain")], new GenerationOptions
                       {
                           ReadWithin = TimeSpan.FromSeconds(3), AnswerWithin = TimeSpan.FromMinutes(8), MaxTokens = 512,
                           WriteCost = TimeSpan.FromMilliseconds(3200),
                       })) { }
        Assert.Equal(87, measured.Calls[^1].Options!.MaxTokens);
    }

    [Fact]
    public async Task The_service_hands_the_brain_the_writing_speed_its_answers_measured_and_the_worker_passes_it_on()
    {
        // The service's own memory of the watch: 0.3125 tokens a second written, 3.2 s a token.
        BrainSpeed.Measured = id => id == TheWatch ? 0.3125 : null;
        var brain = new ReadingWorker(steps: 1);
        await using var front = new RequestCoordinator(Store("pace.db"), brain, ServiceLimits.Default with { TextWriteInterval = TimeSpan.Zero });
        front.Start();
        var id = Submit(front, "pace");
        await brain.Parked(0).WaitAsync(Patience);
        brain.Step(0);
        await Final(front, id);
        Assert.Equal(TimeSpan.FromMilliseconds(3200), Assert.Single(brain.Jobs).WriteCost);

        // Across the process boundary to the worker and back, to the microsecond; a job that carries none reads as none.
        var map = new Dictionary<string, string>();
        WorkerWire.PutJobSettings(map, Assert.Single(brain.Jobs));
        Assert.Equal(TimeSpan.FromMilliseconds(3200), WorkerWire.GetWriteCost(map));
        Assert.Null(WorkerWire.GetWriteCost(new Dictionary<string, string>()));

        // And the worker hands it to the brain with the turn.
        BrainSpeed.Measured = _ => null;
        var watch = new WatchBrain();
        await using var service = Service(watch);
        await using var worker = Worker(service);
        await All(worker.GenerateAsync(RainJob(tools: false) with { WriteCost = TimeSpan.FromMilliseconds(3200) }, CancellationToken.None));
        Assert.Equal(TimeSpan.FromMilliseconds(3200), watch.Calls[^1].Options!.WriteCost);
    }

    // StarDust at "Serious", 2026-12-16: the share of its top speed the watch let its processor run at.
    private const double Held = 1363.2 / 1708.8;

    [Fact]
    public async Task An_answer_written_on_a_hot_watch_does_not_have_its_heat_counted_twice()
    {
        // Three lions asks, one straight after another. The first answer, on a cool watch, took 2565 ms a token to write; the
        // second, with the watch hot, 3219. Then the heat rule built the brain again, and the third was sized by what the
        // service remembered of the second - taken for a cool watch's, so the same heat was put on it again: 4034 ms a token, 42
        // tokens where 52 had room, and its last sentence lost. It wrote one in 3188.
        BrainSpeed.Measured = null;
        var was = SelfModel.Current;
        using var memory = new CircleAI.Memory.MemoryService(Path.Combine(_dir, "self"));
        try
        {
            SelfModel.Current = new SelfModel(memory);
            SelfModel.Current.LearnSpeed(TheWatch, 35 * 1000.0 / 112_647, allowed: Held);

            var brain = new ReadingWorker(steps: 1);
            await using var front = new RequestCoordinator(Store("heat.db"), brain, ServiceLimits.Default with { TextWriteInterval = TimeSpan.Zero });
            front.Start();
            var id = Submit(front, "heat");
            await brain.Parked(0).WaitAsync(Patience);
            brain.Step(0);
            await Final(front, id);

            // Told at full speed, what the hot watch measured is what the cool one had: 2568 ms, against 2565.
            var remembered = Assert.Single(brain.Jobs).WriteCost!.Value;
            Assert.InRange(remembered.TotalMilliseconds, 2560, 2575);

            // And the brain just built again on that watch, still hot, counts the heat once: 34 tokens to read, 321 s left.
            var watch = new WatchBrain { ReadCost = TimeSpan.FromMilliseconds(2769), SpeedAllowed = Held };
            await using var service = Service(watch);
            await foreach (var _ in service.StreamAsync([new ChatMessage("user", string.Join(' ', Enumerable.Repeat("purr", 31)))],
                               new GenerationOptions { AnswerWithin = TimeSpan.FromSeconds(321), MaxTokens = 512, WriteCost = remembered })) { }
            Assert.Equal(52, watch.Calls[^1].Options!.MaxTokens);
        }
        finally { SelfModel.Current = was; }
    }

    /// <summary>A brain that notes on its turn's timing what the engine noted of StarDust's second lions answer.</summary>
    private sealed class TimedBrain(double? allowed) : IChatGenerator
    {
        public Task<string> GenerateAsync(IReadOnlyList<ChatMessage> messages, GenerationOptions? options = null, CancellationToken ct = default) =>
            Task.FromResult("Rain is water falling.");

        public async IAsyncEnumerable<string> StreamAsync(IReadOnlyList<ChatMessage> messages, GenerationOptions? options = null,
                                                         [EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Yield();
            yield return "Rain is water falling.";
            if (options?.Timing is not { } timing) yield break;
            timing.OutputTokens = 35;
            timing.DecodeMs = 112_647;
            timing.SpeedAllowed = allowed;
        }

        public void Dispose() { }
    }

    [Fact]
    public async Task What_the_processor_was_allowed_comes_back_from_the_engine_with_the_speed_of_its_answer()
    {
        // The engine notes it on the turn's timing, and the worker's last piece has it...
        await using var service = Service(new TimedBrain(Held));
        await using var worker = Worker(service);
        var timing = (await All(worker.GenerateAsync(RainJob(tools: false), CancellationToken.None)))[^1].Timing!;
        Assert.Equal(35, timing.OutputTokens);
        Assert.Equal(112_647, timing.DecodeMs);
        Assert.Equal(Held, timing.SpeedAllowed);

        // ...and so does the service, across the line between the two processes.
        var map = new Dictionary<string, string>();
        WorkerWire.PutTiming(map, timing);
        Assert.Equal(Held, WorkerWire.GetTiming(map)!.SpeedAllowed);

        // An engine that does not say carries nothing, and a worker from before this said nothing.
        var silent = new Dictionary<string, string>();
        WorkerWire.PutTiming(silent, timing with { SpeedAllowed = null });
        Assert.DoesNotContain("t.allowed", silent.Keys);
        Assert.Null(WorkerWire.GetTiming(silent)!.SpeedAllowed);
        silent["t.allowed"] = "0";
        Assert.Null(WorkerWire.GetTiming(silent)!.SpeedAllowed);
    }

    [Fact]
    public async Task The_worker_tells_the_brain_when_its_answer_has_to_have_ended_streamed_or_with_tools()
    {
        // The brain ends an answer on a finished sentence before then (SentenceStop), keeping time on the real clock - so the
        // end is read on the worker's own clock, here a hand clock on another day, and said on the real one.
        var clock = new HandClock();
        var watch = new WatchBrain();
        await using var service = Service(watch);
        await using var worker = new InProcessBrainWorker(async ct =>
        {
            await service.StartAsync(ct);
            return new InProcessBrain(service, TheWatch);
        }, clock);
        var asked = DateTimeOffset.UtcNow;
        await All(worker.GenerateAsync(RainJob(tools: false) with
        {
            Deadline = clock.GetUtcNow().AddMinutes(2), Until = clock.GetUtcNow().AddMinutes(8),
        }, CancellationToken.None));
        var by = watch.Calls[^1].Options!.AnswerBy;
        Assert.NotNull(by);
        Assert.InRange(by!.Value, asked.AddMinutes(8), DateTimeOffset.UtcNow.AddMinutes(8));

        // And every pass of a tool turn has the same end, through the loop's own copies of its options.
        var tools = new WatchBrain { ToolsRead = 3 };
        await using var toolService = Service(tools, new CircleAIToolBridge(() => 64));
        await using var toolWorker = Worker(toolService);
        var job = RainJob(tools: true);
        await All(toolWorker.GenerateAsync(job, CancellationToken.None));
        Assert.NotEmpty(tools.Calls);
        Assert.All(tools.Calls, call =>
            Assert.InRange(call.Options!.AnswerBy ?? default, job.Until!.Value.AddSeconds(-5), job.Until!.Value.AddSeconds(5)));
    }

    [Fact]
    public async Task A_follow_up_keeps_the_history_the_brain_already_holds_however_slow_the_question_alone_is()
    {
        // The question alone is more than the three seconds a first word has, at 2.5 s a token; every exchange went, held
        // or not, and "Why?" was answered as if nothing had been said before it.
        var system = new ChatMessage("system", "You are B!.");
        var said = new ChatMessage("user", "explain rain");
        var answered = new ChatMessage("assistant", "Rain is water falling from clouds.");
        var watch = new WatchBrain { Held = [system, said, answered] };
        await using var service = Service(watch);

        await foreach (var _ in service.StreamAsync([said, answered, new ChatMessage("user", "Why does it fall?")],
                           new GenerationOptions { ReadWithin = TimeSpan.FromSeconds(3), AnswerWithin = TimeSpan.FromMinutes(8) })) { }

        Assert.Equal(["explain rain", "Rain is water falling from clouds.", "Why does it fall?"],
            watch.Calls[^1].Messages.Where(m => m.Role != "system").Select(m => m.Content));
    }

    // ── a deadline that counts progress, and an answer that has an end ──────

    /// <summary>A brain that reads its prompt a step at a time when the test lets it - or looks at a picture - then answers.</summary>
    private sealed class ReadingWorker(int steps, bool answers = true, bool looking = false) : IBrainWorker
    {
        private readonly TaskCompletionSource[] _go = [.. Enumerable.Range(0, steps).Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))];
        private readonly TaskCompletionSource[] _parked = [.. Enumerable.Range(0, steps).Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))];
        public readonly List<BrainJob> Jobs = [];

        public Task Parked(int i) => _parked[i].Task;
        public void Step(int i) => _go[i].TrySetResult();

        public BrainWorkerStatus Status { get; } =
            BrainWorkerStatus.NotStarted(DateTimeOffset.UtcNow) with { Phase = BrainPhase.Ready, ModelId = TheWatch };
        public event EventHandler<BrainWorkerStatus>? StatusChanged { add { } remove { } }
        public event EventHandler<AnsweringBrain>? AnsweringChanged { add { } remove { } }
        public Task EnsureReadyAsync(CancellationToken ct) => Task.CompletedTask;

        public async IAsyncEnumerable<BrainChunk> GenerateAsync(BrainJob job, [EnumeratorCancellation] CancellationToken ct)
        {
            lock (Jobs) Jobs.Add(job);
            for (var i = 0; i < steps; i++)
            {
                _parked[i].TrySetResult();
                await _go[i].Task.WaitAsync(ct);
                yield return new BrainChunk(string.Empty, Progress: looking
                    ? new TurnProgress(TurnProgress.Looking, 24, i + 1, 0)
                    : new TurnProgress(TurnProgress.Reading, 618, (i + 1) * 8, 0));
            }
            if (!answers) await Task.Delay(Timeout.Infinite, ct);
            yield return new BrainChunk("Rain is water falling from clouds.");
            yield return new BrainChunk(string.Empty, Final: true,
                Timing: new TurnTiming(PrefillMs: 1, PromptTokens: 618, DecodeMs: 1, OutputTokens: 7, ModelId: TheWatch));
        }

        public Task ReleaseAsync(CancellationToken ct) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static string Submit(IAskFront front, string requestId, bool tools = false, string session = "") =>
        front.Submit(new AskSubmission("internal:adb", requestId, session, AskLane.Foreground, "explain rain", "explain rain", Agentic: tools)).Record!.Id;

    private static async Task<AskRecord> Final(IAskFront front, string id)
    {
        var done = await front.WaitAsync("internal:adb", id, TimeSpan.FromMinutes(1), CancellationToken.None);
        Assert.True(done!.IsFinal, "the ask did not finish: " + done.State);
        return done;
    }

    [Fact]
    public async Task A_prompt_read_for_longer_than_the_deadline_is_not_cut_while_it_gets_somewhere()
    {
        // Two seconds without progress is the deadline; the prompt is read for ten, a step a second, before a word.
        var limits = ServiceLimits.Default with { TextWriteInterval = TimeSpan.FromHours(1), GenerationDeadline = TimeSpan.FromSeconds(2) };
        var clock = new HandClock();
        var brain = new ReadingWorker(steps: 10);
        await using var front = new RequestCoordinator(Store("reading.db"), brain, limits, clock: clock);
        front.Start();
        var id = Submit(front, "reading");

        for (var i = 0; i < 10; i++)
        {
            await brain.Parked(i).WaitAsync(Patience);
            clock.Advance(TimeSpan.FromSeconds(1));
            brain.Step(i);
        }

        var done = await Final(front, id);
        Assert.Equal(AskState.Succeeded, done.State);
        Assert.Equal("Rain is water falling from clouds.", done.Text);

        // The job carried the answer's end, eight minutes from its start.
        Assert.Equal(TimeSpan.FromMinutes(8), Assert.Single(brain.Jobs).Until - Assert.Single(brain.Jobs).Deadline + limits.GenerationDeadline);
    }

    [Fact]
    public async Task An_answer_that_keeps_getting_somewhere_still_stops_at_its_end_and_says_how_far_it_got()
    {
        var limits = ServiceLimits.Default with
        {
            TextWriteInterval = TimeSpan.FromHours(1), GenerationDeadline = TimeSpan.FromSeconds(2), AnswerLimit = TimeSpan.FromSeconds(6),
        };
        var clock = new HandClock();
        var brain = new ReadingWorker(steps: 20, answers: false);
        await using var front = new RequestCoordinator(Store("end.db"), brain, limits, clock: clock);
        front.Start();
        var id = Submit(front, "end");

        for (var i = 0; i < 6; i++)
        {
            await brain.Parked(i).WaitAsync(Patience);
            clock.Advance(TimeSpan.FromSeconds(1));
            brain.Step(i);
        }

        var done = await Final(front, id);
        Assert.Equal((AskState.Failed, FailureKind.TimedOut), (done.State, done.Kind));
        Assert.Equal("deadline", done.Timing!.Finish);
        Assert.Equal(618, done.Timing.PromptTokens);   // how much it had to read, kept on the failure
    }

    [Fact]
    public async Task A_photo_looked_at_for_longer_than_the_deadline_is_not_cut_while_it_gets_somewhere()
    {
        // The P30, 2026-12-17: a photo's first two minutes were all in the tower, which said nothing, so the ask was stopped.
        var limits = ServiceLimits.Default with { TextWriteInterval = TimeSpan.FromHours(1), GenerationDeadline = TimeSpan.FromSeconds(2) };
        var clock = new HandClock();
        var brain = new ReadingWorker(steps: 24, looking: true);
        await using var front = new RequestCoordinator(Store("looking.db"), brain, limits, clock: clock);
        front.Start();
        var id = Submit(front, "looking");

        for (var i = 0; i < 24; i++)
        {
            await brain.Parked(i).WaitAsync(Patience);
            clock.Advance(TimeSpan.FromSeconds(1));
            brain.Step(i);
        }
        Assert.Equal(AskState.Succeeded, (await Final(front, id)).State);
    }

    [Fact]
    public async Task The_steps_of_looking_at_a_photo_are_not_kept_as_the_length_of_its_prompt()
    {
        var limits = ServiceLimits.Default with
        {
            TextWriteInterval = TimeSpan.FromHours(1), GenerationDeadline = TimeSpan.FromSeconds(2), AnswerLimit = TimeSpan.FromSeconds(6),
        };
        var clock = new HandClock();
        var brain = new ReadingWorker(steps: 20, answers: false, looking: true);
        await using var front = new RequestCoordinator(Store("lookingend.db"), brain, limits, clock: clock);
        front.Start();
        var id = Submit(front, "lookingend");

        for (var i = 0; i < 6; i++)
        {
            await brain.Parked(i).WaitAsync(Patience);
            clock.Advance(TimeSpan.FromSeconds(1));
            brain.Step(i);
        }

        var done = await Final(front, id);
        Assert.Equal((AskState.Failed, FailureKind.TimedOut), (done.State, done.Kind));
        Assert.Equal(-1, done.Timing!.PromptTokens);
    }

    [Fact]
    public async Task An_asks_outcome_reaches_the_services_own_log_file_and_never_its_words()
    {
        // StarDust, 2026-12-13: an answer ended on its finished sentence at 15:07, and by 15:13 logcat held nothing of the
        // ask. The process's own file had every engine line and none of the coordinator's, which went to logcat alone.
        var file = Path.Combine(_dir, "logs", "circleai-service.log");
        var sink = new CircleAI.Core.Logging.RollingFileSink(file);
        string Logged()
        {
            if (!File.Exists(file)) return string.Empty;
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }

        using (CircleAI.Core.Logging.CircleLog.AddSink(sink))
        {
            var brain = new ReadingWorker(steps: 1);
            await using var front = new RequestCoordinator(Store("log.db"), brain, ServiceLimits.Default with { TextWriteInterval = TimeSpan.Zero },
                log: RequestCoordinator.LogTo("Asks"));
            front.Start();
            var id = Submit(front, "log");
            await brain.Parked(0).WaitAsync(Patience);
            brain.Step(0);
            Assert.Equal(AskState.Succeeded, (await Final(front, id)).State);

            // The outcome is written just after the record is final: give it the moment it takes.
            for (var waited = 0; waited < 100 && !Logged().Contains($"CIRCLEAI-TURN id={id}", StringComparison.Ordinal); waited++)
                await Task.Delay(50);

            var asks = Logged().Split('\n').Where(l => l.Contains(" Asks: ", StringComparison.Ordinal)).ToList();
            Assert.Contains(asks, l => l.Contains($"ask {id} accepted", StringComparison.Ordinal));
            Assert.Contains(asks, l => l.Contains($"CIRCLEAI-TURN id={id}", StringComparison.Ordinal) && l.Contains("finish=eos", StringComparison.Ordinal));

            // Never what was asked ("explain rain") or answered ("Rain is water falling from clouds.").
            Assert.DoesNotContain(asks, l => l.Contains("explain rain", StringComparison.OrdinalIgnoreCase)
                                             || l.Contains("water falling", StringComparison.OrdinalIgnoreCase));
        }
        sink.Dispose();
    }

    [Fact]
    public void Background_work_has_no_end_but_its_progress_and_a_watched_answer_has_eight_minutes()
    {
        Assert.Null(ServiceLimits.Default.AnswerLimitFor(AskLane.Background));
        Assert.Equal(TimeSpan.FromMinutes(8), ServiceLimits.Default.AnswerLimitFor(AskLane.Foreground));
        Assert.Equal(TimeSpan.FromMinutes(8), ServiceLimits.Default.AnswerLimitFor(AskLane.Assistant));
    }

    // ── progress, on the wire and in the row ────────────────────────────────

    [Fact]
    public void Progress_and_the_answers_end_cross_to_the_worker_and_back_and_an_older_map_reads_as_nothing_said()
    {
        var until = DateTimeOffset.FromUnixTimeMilliseconds(1_765_525_000_000);
        var map = new Dictionary<string, string>();
        WorkerWire.PutJobSettings(map, new BrainJob("a", [new("user", "q")], "q", 80, false, until.AddMinutes(-6), Until: until));
        Assert.Equal(until, WorkerWire.GetUntil(map));
        Assert.Null(WorkerWire.GetUntil(new Dictionary<string, string>()));

        var progress = new TurnProgress(TurnProgress.Reading, 618, 48, 0);
        var poll = new Dictionary<string, string>();
        WorkerWire.PutProgress(poll, progress);
        Assert.Equal(progress, WorkerWire.GetProgress(poll));
        Assert.Null(WorkerWire.GetProgress(new Dictionary<string, string>()));

        Assert.True(progress.Beyond(null));
        Assert.True(progress with { Read = 56 } is var further && further.Beyond(progress));
        Assert.False(progress.Beyond(progress));
        Assert.True(new TurnProgress(TurnProgress.Writing, 618, 618, 0).Beyond(progress with { Read = 618 }));
    }

    [Fact]
    public void A_running_asks_row_says_how_far_it_has_got_and_an_older_row_says_nothing()
    {
        var ask = AskRecord.Accept("id1", new AskSubmission("app:1", "r", "", AskLane.Foreground, "explain rain"), DateTimeOffset.UtcNow) with
        {
            State = AskState.Running, Progress = new TurnProgress(TurnProgress.Reading, 618, 48, 0),
        };
        var view = LinkAskRows.ReadAsk(LinkAskRows.Ask(ask, position: -1))!;
        Assert.Equal(new TurnProgress(TurnProgress.Reading, 618, 48, 0), view.Progress);

        var older = LinkAskRows.Ask(ask with { Progress = null }, position: -1).Take(27).ToArray();
        Assert.Null(LinkAskRows.ReadAsk(older)!.Progress);
    }

    // ── readiness from answers, not a warm-up ───────────────────────────────

    /// <summary>A brain that answers at once, with the timing and progress it is given.</summary>
    private sealed class TimedWorker(TurnProgress progress, TurnTiming timing) : IBrainWorker
    {
        public BrainWorkerStatus Status { get; } =
            BrainWorkerStatus.NotStarted(DateTimeOffset.UtcNow) with { Phase = BrainPhase.Ready, ModelId = TheWatch };
        public event EventHandler<BrainWorkerStatus>? StatusChanged { add { } remove { } }
        public event EventHandler<AnsweringBrain>? AnsweringChanged { add { } remove { } }
        public Task EnsureReadyAsync(CancellationToken ct) => Task.CompletedTask;

        public async IAsyncEnumerable<BrainChunk> GenerateAsync(BrainJob job, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            yield return new BrainChunk(string.Empty, Progress: progress);
            yield return new BrainChunk("Rain is water falling from clouds.");
            yield return new BrainChunk(string.Empty, Final: true, Timing: timing);
        }

        public Task ReleaseAsync(CancellationToken ct) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static string? Setting(ReadinessTracker tracker, string key) =>
        tracker.Current.Settings.Where(s => s.Key == key).Select(s => s.Value).LastOrDefault();

    [Fact]
    public async Task Readiness_says_how_fast_the_brain_read_and_wrote_on_a_real_answer_and_nothing_from_a_warm_up()
    {
        var limits = ServiceLimits.Default with { TextWriteInterval = TimeSpan.Zero };

        // A real answer on the watch: 20 tokens read in 50 s - the prompt was 86, the rest held - and 25 written in 60 s.
        var tracker = new ReadinessTracker();
        await using (var front = new RequestCoordinator(Store("ready.db"), new TimedWorker(
                         new TurnProgress(TurnProgress.Reading, 20, 20, 0),
                         new TurnTiming(PrefillMs: 50_000, PromptTokens: 86, DecodeMs: 60_000, OutputTokens: 25)), limits, readiness: tracker))
        {
            front.Start();
            Assert.Null(Setting(tracker, ReadinessSettings.ReadMsPerToken));
            await Final(front, Submit(front, "real"));
            Assert.Equal("2500", Setting(tracker, ReadinessSettings.ReadMsPerToken));
            Assert.Equal("0.40", Setting(tracker, ReadinessSettings.WriteTokensPerSecond));
            Assert.Equal("480", Setting(tracker, ReadinessSettings.AnswerLimitSeconds));
        }

        // A warm-up's worth - three tokens read, one sampled - measures nothing, and says nothing.
        var warm = new ReadinessTracker();
        await using (var front = new RequestCoordinator(Store("warm.db"), new TimedWorker(
                         new TurnProgress(TurnProgress.Reading, 3, 3, 0),
                         new TurnTiming(PrefillMs: 22_902, PromptTokens: 10, DecodeMs: 1, OutputTokens: 1)), limits, readiness: warm))
        {
            front.Start();
            await Final(front, Submit(front, "warm"));
            Assert.Null(Setting(warm, ReadinessSettings.ReadMsPerToken));
            Assert.Null(Setting(warm, ReadinessSettings.WriteTokensPerSecond));
        }
    }

    // ── a stop while the prompt is read ─────────────────────────────────────

    /// <summary>A brain that says it is reading and reads for ever, until it is stopped.</summary>
    private sealed class EndlessReader : IChatGenerator
    {
        public readonly TaskCompletionSource Stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<string> GenerateAsync(IReadOnlyList<ChatMessage> messages, GenerationOptions? options = null, CancellationToken ct = default) =>
            Task.FromResult("never");

        public async IAsyncEnumerable<string> StreamAsync(IReadOnlyList<ChatMessage> messages, GenerationOptions? options = null,
                                                         [EnumeratorCancellation] CancellationToken ct = default)
        {
            options?.Timing?.Reading(618, 48);
            try { await Task.Delay(Timeout.Infinite, ct); }
            finally { Stopped.TrySetResult(); }
            yield break;
        }

        public void Dispose() { }
    }

    [Fact]
    public async Task A_worker_hands_on_its_progress_while_it_reads_and_stops_at_once_when_it_is_told()
    {
        var brain = new EndlessReader();
        await using var service = Service(brain);
        await using var worker = Worker(service);
        using var stop = new CancellationTokenSource();

        var seen = new List<TurnProgress>();
        var reading = Task.Run(async () =>
        {
            await foreach (var chunk in worker.GenerateAsync(RainJob(tools: false), stop.Token))
            {
                if (chunk.Progress is not { } p) continue;
                lock (seen) seen.Add(p);
                if (p.Phase == TurnProgress.Reading) stop.Cancel();
            }
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading.WaitAsync(TimeSpan.FromSeconds(30)));
        await brain.Stopped.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(TurnProgress.Preparing, seen[0].Phase);
        Assert.Contains(new TurnProgress(TurnProgress.Reading, 618, 48, 0), seen);
    }

    [Fact]
    public async Task An_ask_withdrawn_while_its_prompt_is_read_is_cancelled_and_the_brain_stops()
    {
        var limits = ServiceLimits.Default with { TextWriteInterval = TimeSpan.Zero };
        var brain = new ReadingWorker(steps: 2, answers: false);
        await using var front = new RequestCoordinator(Store("withdrawn.db"), brain, limits);
        front.Start();
        var id = Submit(front, "withdrawn");

        await brain.Parked(0).WaitAsync(Patience);
        brain.Step(0);
        await brain.Parked(1).WaitAsync(Patience);   // it has said it is reading
        Assert.True(front.Cancel("internal:adb", id));

        var done = await Final(front, id);
        Assert.Equal(AskState.Cancelled, done.State);
    }

    /// <summary>A brain still letting go of an answer that was stopped: busy once, then free.</summary>
    private sealed class LettingGo : IBrainWorker
    {
        private int _calls;
        public BrainWorkerStatus Status { get; } =
            BrainWorkerStatus.NotStarted(DateTimeOffset.UtcNow) with { Phase = BrainPhase.Ready, ModelId = TheWatch };
        public event EventHandler<BrainWorkerStatus>? StatusChanged { add { } remove { } }
        public event EventHandler<AnsweringBrain>? AnsweringChanged { add { } remove { } }
        public int Calls => Volatile.Read(ref _calls);
        public Task EnsureReadyAsync(CancellationToken ct) => Task.CompletedTask;

        public async IAsyncEnumerable<BrainChunk> GenerateAsync(BrainJob job, [EnumeratorCancellation] CancellationToken ct)
        {
            if (Interlocked.Increment(ref _calls) == 1)
                throw new BrainWorkerException(new Failure(FailureKind.Rejected, Certainty.Certain, WorkPhase.Prefill, TheWatch,
                    "busy", "an answer is already being written", DateTimeOffset.UtcNow));
            await Task.Yield();
            yield return new BrainChunk("Rain is water falling from clouds.");
            yield return new BrainChunk(string.Empty, Final: true, Timing: new TurnTiming(PrefillMs: 1, PromptTokens: 5, DecodeMs: 1, OutputTokens: 7));
        }

        public Task ReleaseAsync(CancellationToken ct) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task A_question_asked_while_the_brain_lets_go_of_the_last_waits_its_turn_instead_of_failing()
    {
        var brain = new LettingGo();
        await using var front = new RequestCoordinator(Store("letting-go.db"), brain, ServiceLimits.Default with { TextWriteInterval = TimeSpan.Zero });
        front.Start();

        var done = await Final(front, Submit(front, "after-a-cancel"));

        Assert.Equal(AskState.Succeeded, done.State);
        Assert.Equal(2, brain.Calls);
        Assert.Equal(1, done.Attempts);   // the try that was told "busy" is not counted
    }

    // ── a retry that runs no tool twice ─────────────────────────────────────

    /// <summary>A model that calls the calculator, then answers from what came back.</summary>
    private sealed class CallsTheCalculator : IChatGenerator
    {
        public readonly List<List<ChatMessage>> Seen = [];

        public Task<string> GenerateAsync(IReadOnlyList<ChatMessage> messages, GenerationOptions? options = null, CancellationToken ct = default)
        {
            lock (Seen) Seen.Add(messages.ToList());
            return Task.FromResult(messages.Any(m => m.Role == "tool")
                ? "96."
                : "<tool_call>{\"name\": \"calculate\", \"arguments\": {\"expression\": \"12 * 8\"}}</tool_call>");
        }

        public async IAsyncEnumerable<string> StreamAsync(IReadOnlyList<ChatMessage> messages, GenerationOptions? options = null,
                                                         [EnumeratorCancellation] CancellationToken ct = default)
        {
            yield return await GenerateAsync(messages, options, ct);
        }

        public void Dispose() { }
    }

    /// <summary>The service's own tools, counting each one that runs.</summary>
    private sealed class CountingBridge(IToolBridge inner) : IToolBridge
    {
        private int _ran;
        public int Ran => Volatile.Read(ref _ran);
        public IReadOnlyList<ToolDefinition> AvailableTools => inner.AvailableTools;

        public Task<ToolResult> InvokeAsync(ToolInvocation invocation, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _ran);
            return inner.InvokeAsync(invocation, ct);
        }
    }

    [Fact]
    public async Task An_ask_run_again_after_its_process_died_does_not_run_its_tool_twice()
    {
        var bridge = new CountingBridge(new CircleAIToolBridge(() => 64));
        var model = new CallsTheCalculator();
        await using var service = Service(model, bridge);
        var options = new GenerationOptions { TurnId = "ask-1" };

        Assert.Equal("96.", await service.AgenticChatAsync("What is 12 times 8?", options));
        Assert.Equal("96.", await service.AgenticChatAsync("What is 12 times 8?", options));   // the same ask, run again
        Assert.Equal(1, bridge.Ran);

        // Another ask is its own.
        Assert.Equal("96.", await service.AgenticChatAsync("What is 12 times 8?", new GenerationOptions { TurnId = "ask-2" }));
        Assert.Equal(2, bridge.Ran);
    }

    [Fact]
    public async Task A_tool_that_started_and_was_never_seen_to_finish_is_not_run_again_and_the_model_is_told_why()
    {
        var bridge = new CountingBridge(new CircleAIToolBridge(() => 64));
        var model = new CallsTheCalculator();
        await using var service = Service(model, bridge);

        // The first try's process died with the calculator running.
        var call = new ToolInvocation { ToolName = "calculate", Arguments = new Dictionary<string, object?> { ["expression"] = "12 * 8" } };
        ToolJournal.For("ask-3")!.Started(ToolJournal.KeyOf(call));

        await service.AgenticChatAsync("What is 12 times 8?", new GenerationOptions { TurnId = "ask-3" });

        Assert.Equal(0, bridge.Ran);
        Assert.Contains(model.Seen[^1], m => m.Role == "tool" && m.Content.Contains("may already", StringComparison.Ordinal));
    }

    // ── a smaller job after a memory kill ───────────────────────────────────

    /// <summary>A brain Android kills for memory on its first answer, then answers.</summary>
    private sealed class KilledOnce : IBrainWorker
    {
        public readonly List<BrainJob> Jobs = [];
        public BrainWorkerStatus Status { get; } =
            BrainWorkerStatus.NotStarted(DateTimeOffset.UtcNow) with { Phase = BrainPhase.Ready, ModelId = TheWatch, RetryAfter = TimeSpan.FromMilliseconds(10) };
        public event EventHandler<BrainWorkerStatus>? StatusChanged { add { } remove { } }
        public event EventHandler<AnsweringBrain>? AnsweringChanged { add { } remove { } }
        public Task EnsureReadyAsync(CancellationToken ct) => Task.CompletedTask;

        public async IAsyncEnumerable<BrainChunk> GenerateAsync(BrainJob job, [EnumeratorCancellation] CancellationToken ct)
        {
            int n;
            lock (Jobs) { Jobs.Add(job); n = Jobs.Count; }
            await Task.Yield();
            if (n == 2)
                throw new BrainWorkerException(new Failure(FailureKind.OutOfMemory, Certainty.Inferred, WorkPhase.Decode, TheWatch,
                    "lmk", "Android ended the inference process for memory", DateTimeOffset.UtcNow));
            yield return new BrainChunk("An answer.");
            yield return new BrainChunk(string.Empty, Final: true, Timing: new TurnTiming(PrefillMs: 1, PromptTokens: 5, DecodeMs: 1, OutputTokens: 3));
        }

        public Task ReleaseAsync(CancellationToken ct) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task After_a_memory_kill_the_same_ask_is_tried_again_as_a_smaller_job_and_the_brain_is_not_blamed()
    {
        var brain = new KilledOnce();
        await using var front = new RequestCoordinator(Store("killed.db"), brain, ServiceLimits.Default with { TextWriteInterval = TimeSpan.Zero });
        front.Start();

        await Final(front, Submit(front, "first", session: "talk"));               // job 1: something to have a history of
        var done = await Final(front, Submit(front, "second", tools: true, session: "talk"));

        Assert.Equal(AskState.Succeeded, done.State);
        Assert.Equal(3, brain.Jobs.Count);
        var (killed, retried) = (brain.Jobs[1], brain.Jobs[2]);
        Assert.True(killed.Tools);
        Assert.Equal(3, killed.Messages.Count);                                       // the history and the question
        Assert.False(retried.Tools);
        Assert.Single(retried.Messages);
        Assert.Null(retried.Conversation);
        Assert.Equal(killed.MaxTokens / 2, retried.MaxTokens);
        Assert.False(FailurePolicy.CountsAgainstModel(FailureKind.OutOfMemory, WorkPhase.Decode));
    }

    // ── the hand clock ──────────────────────────────────────────────────────

    /// <summary>A clock moved by hand whose timers fall when it is advanced, so a deadline is driven, not timed.</summary>
    private sealed class HandClock : TimeProvider
    {
        private readonly object _gate = new();
        private DateTimeOffset _now = new(2026, 12, 12, 7, 34, 11, TimeSpan.Zero);
        private readonly List<HandTimer> _timers = [];

        public override DateTimeOffset GetUtcNow() { lock (_gate) { return _now; } }

        public void Advance(TimeSpan by)
        {
            HandTimer[] due;
            lock (_gate)
            {
                _now += by;
                due = [.. _timers.Where(t => t.Due is { } d && d <= _now)];
                foreach (var t in due) t.Due = null;
            }
            foreach (var t in due) t.Fire();
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var t = new HandTimer(this, callback, state);
            lock (_gate) _timers.Add(t);
            t.Change(dueTime, period);
            return t;
        }

        private sealed class HandTimer(HandClock clock, TimerCallback callback, object? state) : ITimer
        {
            public DateTimeOffset? Due;
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (clock._gate) Due = dueTime == Timeout.InfiniteTimeSpan ? null : clock._now + dueTime;
                return true;
            }
            public void Fire() => callback(state);
            public void Dispose() { lock (clock._gate) clock._timers.Remove(this); }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
}
