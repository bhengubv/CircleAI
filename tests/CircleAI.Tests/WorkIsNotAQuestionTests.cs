// WorkIsNotAQuestionTests.cs
//
// A PIECE OF WORK FOR THE APP IS NOT A QUESTION SOMEBODY IS WAITING TO HEAR (AngelDust, 2026-12-18). The CV's requests -
// clearer words for a job, a look at an advert, a cover letter worded better - went to the service as a typed question goes,
// and were given what a question somebody waits on is given:
//
//   - eight minutes in all, the answer sized to them: the phone hot and the 9B at a word every four and a half seconds,
//     "Word it better" was allowed 53 tokens of a letter, and it stopped mid-sentence;
//   - the answer guard: it cut that letter back to its last whole sentence, 62 characters, and it would take
//     "Based on my background," out of a cover letter as out of a spoken answer;
//   - the shortcuts first: "Which of my skills does this job ask for" was answered by the memory shortcut in 190 ms,
//     "You told me ...", where the brain should have read the advert.
//
// Work is said to be work now (AskSubmission.Work), and these hold the service to it - and hold a question to all three,
// as before. The app's half - IBrain.WorkAsync saying so, the link carrying it - is Android-only code the PC legs do not
// compile, so it is read as source here; the Android build compiles it.

using System.Runtime.CompilerServices;
using CircleAI.Assistant.Lifecycle;
using CircleAI.Assistant.Requests;
using Microsoft.Data.Sqlite;
using Xunit;

namespace CircleAI.Tests;

public sealed class WorkIsNotAQuestionTests : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private readonly string _dir = Directory.CreateTempSubdirectory("circleai-work-").FullName;
    private readonly List<SqliteAskStore> _stores = [];

    public void Dispose()
    {
        foreach (var store in _stores) store.Dispose();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private SqliteAskStore Store(string name)
    {
        var store = new SqliteAskStore(Path.Combine(_dir, name));
        _stores.Add(store);
        return store;
    }

    private static readonly ServiceLimits Limits = ServiceLimits.Default with { TextWriteInterval = TimeSpan.Zero };

    // What the brain wrote: a cover letter's paragraph that opens the way people open them.
    private const string Letter =
        "Based on my background, I lead two shifts of forty people at a distribution centre. I would bring that to your team.";

    /// <summary>A brain that writes what it is given to write, and keeps every job it was handed.</summary>
    private sealed class WritingWorker(string writes) : IBrainWorker
    {
        public readonly List<BrainJob> Jobs = [];

        public BrainWorkerStatus Status { get; } =
            BrainWorkerStatus.NotStarted(DateTimeOffset.UtcNow) with { Phase = BrainPhase.Ready, ModelId = "Ternary-Bonsai-2-9B" };
        public event EventHandler<BrainWorkerStatus>? StatusChanged { add { } remove { } }
        public event EventHandler<AnsweringBrain>? AnsweringChanged { add { } remove { } }
        public Task EnsureReadyAsync(CancellationToken ct) => Task.CompletedTask;

        public async IAsyncEnumerable<BrainChunk> GenerateAsync(BrainJob job, [EnumeratorCancellation] CancellationToken ct)
        {
            lock (Jobs) Jobs.Add(job);
            await Task.Yield();
            yield return new BrainChunk(writes);
            yield return new BrainChunk(string.Empty, Final: true,
                Timing: new TurnTiming(PrefillMs: 1, PromptTokens: 399, DecodeMs: 1, OutputTokens: 30, ModelId: "Ternary-Bonsai-2-9B", Finish: "eos"));
        }

        public Task ReleaseAsync(CancellationToken ct) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>A shortcut that answers anything, as the memory shortcut answered the look at the advert.</summary>
    private sealed class AnswersEverything : IAskShortcut
    {
        public string Name => "recall";
        public ValueTask<string?> TryAnswerAsync(AskRecord ask, CancellationToken ct) => ValueTask.FromResult<string?>("You told me you lead teams.");
    }

    private const string Caller = "app:circleai";

    // The letter's request as the app sends it: a stateless ask, the about line as its question.
    private static AskSubmission Asked(string requestId, bool work) =>
        new(Caller, requestId, string.Empty, AskLane.Foreground,
            "Word this letter better, keeping every fact in it: ...", "Clearer words for my letter about: Operations Manager", Work: work);

    private static async Task<AskRecord> Answered(IAskFront front, string id)
    {
        var done = await front.WaitAsync(Caller, id, Patience, CancellationToken.None);
        Assert.True(done!.IsFinal, "the ask did not finish: " + done.State);
        Assert.Equal(AskState.Succeeded, done.State);
        return done;
    }

    [Fact]
    public async Task Work_has_the_time_it_takes_and_a_question_still_has_its_eight_minutes()
    {
        var brain = new WritingWorker(Letter);
        await using var front = new RequestCoordinator(Store("time.db"), brain, Limits);
        front.Start();

        await Answered(front, front.Submit(Asked("work", work: true)).Record!.Id);
        await Answered(front, front.Submit(Asked("question", work: false)).Record!.Id);

        Assert.Equal(2, brain.Jobs.Count);
        Assert.Null(brain.Jobs[0].Until);           // no end but its progress: the brain sizes nothing to a clock
        Assert.NotNull(brain.Jobs[1].Until);        // somebody is waiting on this one
        Assert.InRange(brain.Jobs[1].Until!.Value - brain.Jobs[1].Deadline + Limits.GenerationDeadline,
            Limits.AnswerLimit - TimeSpan.FromSeconds(1), Limits.AnswerLimit + TimeSpan.FromSeconds(1));
        Assert.Equal(Limits.MaxTokensTyped, brain.Jobs[0].MaxTokens);
    }

    [Fact]
    public async Task No_shortcut_answers_work_and_a_question_still_gets_its_shortcut()
    {
        var brain = new WritingWorker(Letter);
        await using var front = new RequestCoordinator(Store("shortcut.db"), brain, Limits, shortcuts: [new AnswersEverything()]);
        front.Start();

        var work = await Answered(front, front.Submit(Asked("work", work: true)).Record!.Id);
        var question = await Answered(front, front.Submit(Asked("question", work: false)).Record!.Id);

        Assert.Equal(Letter, work.Text);
        Assert.Equal("You told me you lead teams.", question.Text);
        Assert.Single(brain.Jobs);   // the question never reached the brain; the work did
    }

    [Fact]
    public async Task The_answer_guard_leaves_works_text_as_written_and_still_guards_a_question()
    {
        var brain = new WritingWorker(Letter);
        await using var front = new RequestCoordinator(Store("guard.db"), brain, Limits);
        front.Start();

        var work = await Answered(front, front.Submit(Asked("work", work: true)).Record!.Id);
        var question = await Answered(front, front.Submit(Asked("question", work: false)).Record!.Id);

        Assert.Equal(Letter, work.Text);
        Assert.StartsWith("I lead two shifts", question.Text, StringComparison.Ordinal);   // "Based on my background," taken out
    }

    [Fact]
    public void Work_is_still_work_when_it_is_read_back_after_a_restart()
    {
        var path = Path.Combine(_dir, "restart.db");
        using (var store = new SqliteAskStore(path))
        {
            store.Insert(AskRecord.Accept("work1", Asked("work", work: true), DateTimeOffset.UtcNow));
            store.Insert(AskRecord.Accept("question1", Asked("question", work: false), DateTimeOffset.UtcNow));
        }
        SqliteConnection.ClearAllPools();

        var again = Store("restart.db");
        Assert.True(again.Get("work1")!.Work);
        Assert.False(again.Get("question1")!.Work);
    }

    // THE PHONE'S asks.db OUTLIVES AN UPDATE. A store written before work was a column has none; the reads expect one, and
    // without it every read of the file fails - every question the service has.
    [Fact]
    public void A_store_from_before_work_gets_the_column_and_every_ask_in_it_is_a_question_as_it_was()
    {
        var path = Path.Combine(_dir, "before.db");
        using (var db = new SqliteConnection("Data Source=" + path))
        {
            db.Open();
            using var make = db.CreateCommand();
            make.CommandText = @"CREATE TABLE asks(
                 id TEXT PRIMARY KEY, caller_key TEXT NOT NULL, client_request_id TEXT, session_id TEXT NOT NULL,
                 lane INTEGER NOT NULL, message TEXT NOT NULL, question TEXT, spoken INTEGER NOT NULL,
                 agentic INTEGER NOT NULL, side_effect_free INTEGER NOT NULL, state INTEGER NOT NULL,
                 seq INTEGER NOT NULL, text TEXT NOT NULL, kind INTEGER, sentence TEXT, needs_permission TEXT,
                 model_id TEXT, attempts INTEGER NOT NULL, created_ms INTEGER NOT NULL, updated_ms INTEGER NOT NULL,
                 started_ms INTEGER, finished_ms INTEGER,
                 t_queue INTEGER, t_wait INTEGER, t_enrich INTEGER, t_prefill INTEGER, t_ptok INTEGER,
                 t_decode INTEGER, t_otok INTEGER, t_ttft INTEGER, t_total INTEGER, t_model TEXT, t_kv TEXT, t_finish TEXT,
                 plain INTEGER NOT NULL DEFAULT 0);
               INSERT INTO asks(id, caller_key, session_id, lane, message, spoken, agentic, side_effect_free, state, seq, text,
                                attempts, created_ms, updated_ms)
               VALUES('old1', 'app:circleai', '', 1, 'explain rain', 0, 0, 1, 0, 1, '', 0, 0, 0);";
            make.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();

        var store = Store("before.db");
        var old = store.Get("old1");
        Assert.NotNull(old);
        Assert.False(old!.Work);
        store.Insert(AskRecord.Accept("new1", Asked("work", work: true), DateTimeOffset.UtcNow));
        Assert.True(store.Get("new1")!.Work);
    }

    // ── the app's half, which only the Android build compiles ──────────────

    [Fact]
    public void The_app_says_its_work_is_work_and_the_link_carries_it_to_the_service()
    {
        var brain = ReadSource("src", "CircleAI", "Client", "LinkedBrain.cs");
        Assert.Contains("prompt, about, sessionId: string.Empty, clientRequestId: rid, work: true, ct: ct)", brain);

        var client = ReadSource("src", "CircleAI", "Client", "CircleAiLinkClient.cs");
        Assert.Contains("if (work) args[LinkAskRows.ArgWork] = \"1\";", client);
        Assert.Contains("agentic: agentic, work: work, ct: ct)", client);

        var service = ReadSource("src", "CircleAI", "Device", "CircleNeuronLinkService.cs");
        Assert.Contains("Work: req.Arg(LinkAskRows.ArgWork) == \"1\"", service);
    }

    // A file of this repository, found by walking up from the test's folder to the solution.
    private static string ReadSource(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "CircleAI.sln"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine([dir!.FullName, .. parts]));
    }
}
