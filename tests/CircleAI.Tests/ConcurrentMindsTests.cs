// ConcurrentMindsTests.cs
//
// THE SPEC FOR TWO MINDS AT ONCE (the owner, 2026-12-05: "run concurrently").
//
// Turn-by-turn is not how people talk. A device runs a resident FLOOR that holds the live
// conversation beside a DEEP brain that works a deliverable, and of a live turn that lands
// mid-document the owner chose both go on. These pin that against the one-worker rule they
// replace: there a live turn TAKES the brain from background work and every turn dies at a
// deadline (RequestCoordinator.TakeFromBackground, ServiceLimits.GenerationDeadline). Here the
// floor answers now, the deep brain is never evicted, the deep work never times out, and its
// words fold into the stream only at a seam.
//
// The policy is real and these pass; what is unbuilt is the engine that runs two generators at
// once and the channel that folds the deep words in - the callers, as CapabilityLadder had none.

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using CircleAI.Assistant;
using CircleAI.Assistant.Lifecycle;
using CircleAI.Assistant.Requests;
using CircleAI.Core;
using CircleAI.Core.Models;
using CircleAI.Inference;
using Xunit;

namespace CircleAI.Tests;

public sealed class ConcurrentMindsTests
{
    private static MindsNow Quiet => new(FloorSpeaking: false, DeepWorking: true, CallerSpeaking: false);

    private static ModelEntry Brain(string name, int rank) =>
        new(name, "1.0", "MNN-Q4")
        {
            Engine = ModelEngine.Mnn,
            Modality = ModelModality.Chat,
            TotalBytes = 1_000_000_000,
            MinRamGb = 1.0,
            QualityRank = rank,
        };

    #region a deep brain that would not come up

    [Theory]
    [InlineData(BrainPhase.Failed)]     // ran out of time loading: the P30's 27B at the service's start
    [InlineData(BrainPhase.Paused)]     // ran out of memory
    [InlineData(BrainPhase.NoModel)]
    public void Background_work_never_goes_to_a_deep_brain_that_failed_to_come_up(BrainPhase deep)
    {
        Assert.False(ConcurrentMinds.DeepTakesWorkNow(deep, servedHere: false));
        Assert.False(ConcurrentMinds.DeepTakesWorkNow(deep, servedHere: true));
    }

    [Fact]
    public void It_goes_to_one_that_is_up_whether_or_not_it_has_served_here_before()
    {
        Assert.True(ConcurrentMinds.DeepTakesWorkNow(BrainPhase.Ready, servedHere: false));
        Assert.True(ConcurrentMinds.DeepTakesWorkNow(BrainPhase.Ready, servedHere: true));
    }

    [Theory]
    [InlineData(BrainPhase.Loading)]     // on the P30 a letter waited 159 s on a load that was then ended
    [InlineData(BrainPhase.Installed)]   // never asked yet
    [InlineData(BrainPhase.Unknown)]
    public void It_waits_for_one_on_its_way_only_where_that_brain_has_served_before(BrainPhase deep)
    {
        Assert.False(ConcurrentMinds.DeepTakesWorkNow(deep, servedHere: false));
        Assert.True(ConcurrentMinds.DeepTakesWorkNow(deep, servedHere: true));
    }

    [Fact]
    public void The_service_asks_that_before_it_sends_a_draft_to_the_deep_brain()
    {
        // SOURCE-LEVEL: the service is an Android head no test project can reference. On the P30 a draft routed to a
        // brain that failed every load came back "ask me again in a moment" every time.
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "CircleAI.sln"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        var service = File.ReadAllText(Path.Combine(dir!, "src", "CircleAIService", "ServiceApplication.cs"));

        Assert.Contains("ConcurrentMinds.DeepTakesWorkNow(deepIs, deepSupervisor.SecondMindHasServedHere())", service);
        Assert.Contains("TryTheDeepBrainAgain();", service);      // and it is not given up on
    }

    #endregion

    #region the floor holds the live conversation

    [Fact]
    public void The_floor_answers_a_live_turn_at_once_whatever_the_deep_brain_is_doing()
    {
        Assert.Equal(MindMove.Start, ConcurrentMinds.Floor(LiveEvent.LiveTurnArrived, Quiet));
        // Even while the deep brain works and words are mid-air, the live turn is answered now.
        Assert.Equal(MindMove.Start, ConcurrentMinds.Floor(LiveEvent.LiveTurnArrived, new MindsNow(FloorSpeaking: true, DeepWorking: true, CallerSpeaking: true)));
    }

    [Fact]
    public void Barge_in_stops_the_floors_voice_when_it_has_one()
        => Assert.Equal(MindMove.CancelNow, ConcurrentMinds.Floor(LiveEvent.CallerBargedIn, new MindsNow(FloorSpeaking: true, DeepWorking: true, CallerSpeaking: true)));

    [Fact]
    public void Barge_in_with_no_voice_in_the_air_cancels_nothing()
        => Assert.Equal(MindMove.Unchanged, ConcurrentMinds.Floor(LiveEvent.CallerBargedIn, new MindsNow(FloorSpeaking: false, DeepWorking: true, CallerSpeaking: true)));

    #endregion

    #region one mind or two, by what the device can hold

    [Fact]
    public void A_device_that_holds_a_floor_in_ram_and_has_a_bigger_brain_runs_two_minds()
    {
        // The P30: it keeps the 2B whole in RAM (the floor) and has the 27B for the deep slot.
        var installed = new List<ModelEntry> { Brain("qwen-2b", 30), Brain("qwen-27b", 90) };
        Assert.True(ConcurrentMinds.RunsASecondMind(installed, e => e.Name == "qwen-2b"));
    }

    [Fact]
    public void A_device_that_streams_even_its_best_brain_runs_one_mind()
    {
        // The watch (~1.8 GB): it cannot keep even its only brain whole in RAM, so there is no room
        // for a second one beside it - two 2Bs ran it out of memory and took other apps with it.
        var installed = new List<ModelEntry> { Brain("qwen-2b", 30) };
        Assert.False(ConcurrentMinds.RunsASecondMind(installed, _ => false));
    }

    [Fact]
    public void A_device_whose_only_brain_is_the_floors_own_runs_one_mind()
    {
        // Even able to hold the 2B in RAM, a second slot running the SAME 2B is a duplicate.
        var installed = new List<ModelEntry> { Brain("qwen-2b", 30) };
        Assert.False(ConcurrentMinds.RunsASecondMind(installed, _ => true));
    }

    [Fact]
    public void A_bigger_distinct_brain_above_a_ram_fit_floor_runs_two_minds()
    {
        // Floor is the best RAM-fit brain (the 4B); the deep slot takes the bigger 27B above it.
        var installed = new List<ModelEntry> { Brain("qwen-2b", 30), Brain("qwen-4b", 40), Brain("qwen-27b", 90) };
        Assert.True(ConcurrentMinds.RunsASecondMind(installed, e => e.Name is "qwen-2b" or "qwen-4b"));
    }

    [Fact]
    public void An_empty_phone_runs_one_mind_rather_than_throwing()
        => Assert.False(ConcurrentMinds.RunsASecondMind([], _ => true));

    #endregion

    #region the brains the two slots pick, which housekeeping never removes

    // The owner, 2026-12-22: "Housekeeping needs to follow model selector rules too". On AngelDust housekeeping removed the
    // floor's 4B because the deep slot's 9B had loaded there, and setup, which follows the selector, fetched it straight back.

    private static ModelEntry Bonsai(string name, int rank) => Brain(name, rank) with { Engine = ModelEngine.Managed };

    [Fact]
    public void AngelDust_picks_the_4B_for_the_floor_and_the_9B_for_the_deep_slot()
    {
        var installed = new List<ModelEntry> { Bonsai("Ternary-Bonsai-2-4B", 10), Bonsai("Ternary-Bonsai-2-9B", 12) };

        var picks = ConcurrentMinds.Picks(installed, e => e.Name == "Ternary-Bonsai-2-4B", bestFit: "Ternary-Bonsai-2-9B");

        Assert.Equal(new[] { "Ternary-Bonsai-2-4B", "Ternary-Bonsai-2-9B" }, picks);
    }

    [Fact]
    public void The_P30_picks_the_2B_and_the_27B_and_the_9B_once_the_27B_is_refused()
    {
        var installed = new List<ModelEntry>
        {
            Bonsai("Ternary-Bonsai-2-2B", 9), Bonsai("Ternary-Bonsai-2-9B", 12), Bonsai("Ternary-Bonsai-2-27B", 16),
        };
        Assert.Equal(new[] { "Ternary-Bonsai-2-2B", "Ternary-Bonsai-2-27B" },
            ConcurrentMinds.Picks(installed, e => e.Name == "Ternary-Bonsai-2-2B", bestFit: "Ternary-Bonsai-2-27B"));

        // REFUSED HERE (CrashVerdict.RecordNeverLoads), the 27B is not among the usable brains, and the 9B becomes the deep
        // slot's: kept, where housekeeping's own rule would have nothing to say about it.
        var usable = installed.FindAll(e => e.Name != "Ternary-Bonsai-2-27B");
        Assert.Equal(new[] { "Ternary-Bonsai-2-2B", "Ternary-Bonsai-2-9B" },
            ConcurrentMinds.Picks(usable, e => e.Name == "Ternary-Bonsai-2-2B", bestFit: "Ternary-Bonsai-2-27B"));
    }

    [Fact]
    public void A_best_fit_that_is_not_on_the_phone_leaves_the_deep_slot_the_best_there_is()
    {
        var installed = new List<ModelEntry> { Bonsai("Ternary-Bonsai-2-2B", 9), Bonsai("Ternary-Bonsai-2-4B", 10) };

        Assert.Equal(new[] { "Ternary-Bonsai-2-2B", "Ternary-Bonsai-2-4B" },
            ConcurrentMinds.Picks(installed, e => e.Name == "Ternary-Bonsai-2-2B", bestFit: "Ternary-Bonsai-2-27B"));
    }

    [Fact]
    public void A_phone_that_keeps_no_brain_in_ram_picks_its_best_for_both_and_says_it_once()
        => Assert.Equal(new[] { "Ternary-Bonsai-2-2B" },
            ConcurrentMinds.Picks([Bonsai("Ternary-Bonsai-2-2B", 9)], _ => false));

    [Fact]
    public void The_picks_follow_the_one_rule_every_pick_uses_the_fleet_first()
    {
        // ModelChoice.Best: a Bonsai 2 brain comes before any other engine's, whatever their ranks.
        var installed = new List<ModelEntry> { Brain("qwen-big", 20), Bonsai("Ternary-Bonsai-2-2B", 9) };

        Assert.Equal(new[] { "Ternary-Bonsai-2-2B" }, ConcurrentMinds.Picks(installed, _ => true));
    }

    [Fact]
    public void An_empty_phone_picks_nothing_and_a_reading_that_throws_keeps_nothing_in_ram()
    {
        Assert.Empty(ConcurrentMinds.Picks([], _ => true));
        Assert.Equal(new[] { "Ternary-Bonsai-2-4B" },
            ConcurrentMinds.Picks([Bonsai("Ternary-Bonsai-2-2B", 9), Bonsai("Ternary-Bonsai-2-4B", 10)],
                                  _ => throw new InvalidOperationException("no probe")));
    }

    #endregion

    #region the deep brain is never evicted - only the person stops it

    [Fact]
    public void A_live_turn_never_evicts_the_deep_brain()
        => Assert.Equal(MindMove.KeepRunning, ConcurrentMinds.Deep(LiveEvent.LiveTurnArrived));

    [Fact]
    public void A_barge_in_never_touches_the_deep_brain()
        => Assert.Equal(MindMove.KeepRunning, ConcurrentMinds.Deep(LiveEvent.CallerBargedIn));

    [Fact]
    public void Only_the_persons_own_stop_ends_the_deep_work_early()
        => Assert.Equal(MindMove.CancelNow, ConcurrentMinds.Deep(LiveEvent.CallerStoppedTheDeepWork));

    [Fact]
    public void Nothing_but_the_persons_stop_ever_cancels_the_deep_brain()
    {
        foreach (var e in Enum.GetValues<LiveEvent>())
        {
            var move = ConcurrentMinds.Deep(e);
            if (e == LiveEvent.CallerStoppedTheDeepWork) Assert.Equal(MindMove.CancelNow, move);
            else Assert.NotEqual(MindMove.CancelNow, move);
        }
    }

    [Fact]
    public void The_deep_work_never_times_out_however_long_it_runs()
    {
        Assert.False(ConcurrentMinds.DeepTimesOut(TimeSpan.FromMinutes(5)));
        Assert.False(ConcurrentMinds.DeepTimesOut(TimeSpan.FromHours(3)));
        Assert.False(ConcurrentMinds.DeepTimesOut(TimeSpan.FromDays(1)));
    }

    #endregion

    #region the deep work folds into the stream, only at a seam

    [Fact]
    public void Ready_deep_words_fold_into_the_stream_when_the_room_is_quiet()
    {
        Assert.Equal(MindMove.FoldIn, ConcurrentMinds.Floor(LiveEvent.DeepProducedWords, Quiet));
        Assert.Equal(MindMove.FoldIn, ConcurrentMinds.Floor(LiveEvent.DeepFinished, Quiet));
    }

    [Fact]
    public void Deep_words_never_fold_in_over_the_floors_own_voice()
        => Assert.Equal(MindMove.Unchanged, ConcurrentMinds.Floor(LiveEvent.DeepProducedWords, new MindsNow(FloorSpeaking: true, DeepWorking: true, CallerSpeaking: false)));

    [Fact]
    public void Deep_words_never_fold_in_over_the_person()
        => Assert.Equal(MindMove.Unchanged, ConcurrentMinds.Floor(LiveEvent.DeepProducedWords, new MindsNow(FloorSpeaking: false, DeepWorking: true, CallerSpeaking: true)));

    [Fact]
    public void A_seam_is_the_floor_silent_and_the_person_silent()
    {
        Assert.True(ConcurrentMinds.MayFoldInNow(new MindsNow(FloorSpeaking: false, DeepWorking: true, CallerSpeaking: false)));
        Assert.False(ConcurrentMinds.MayFoldInNow(new MindsNow(FloorSpeaking: true, DeepWorking: true, CallerSpeaking: false)));
        Assert.False(ConcurrentMinds.MayFoldInNow(new MindsNow(FloorSpeaking: false, DeepWorking: true, CallerSpeaking: true)));
    }

    #endregion

    #region priority: floor while anyone speaks, deep takes over at a seam

    [Fact]
    public void The_floor_wins_the_scarce_resource_while_anyone_is_speaking()
    {
        Assert.Equal(Mind.Floor, ConcurrentMinds.Priority(new MindsNow(FloorSpeaking: true, DeepWorking: true, CallerSpeaking: false)));
        Assert.Equal(Mind.Floor, ConcurrentMinds.Priority(new MindsNow(FloorSpeaking: false, DeepWorking: true, CallerSpeaking: true)));
    }

    [Fact]
    public void At_a_seam_the_deep_brain_takes_the_phone_to_finish_fast()
        => Assert.Equal(Mind.Deep, ConcurrentMinds.Priority(Quiet));

    [Fact]
    public void When_the_deep_brain_has_the_idle_phone_a_live_turn_still_reclaims_the_floor_at_once()
    {
        var seam = new MindsNow(FloorSpeaking: false, DeepWorking: true, CallerSpeaking: false);
        Assert.Equal(Mind.Deep, ConcurrentMinds.Priority(seam));                                  // idle: the build takes the phone
        Assert.Equal(MindMove.Start, ConcurrentMinds.Floor(LiveEvent.LiveTurnArrived, seam));      // a live turn is answered at once
        Assert.Equal(Mind.Floor, ConcurrentMinds.Priority(new MindsNow(FloorSpeaking: true, DeepWorking: true, CallerSpeaking: false)));  // and priority is the floor's again
    }

    #endregion

    #region converse and generate a document at the same time (the owner's scenario)

    [Fact]
    public void A_live_turn_mid_document_answers_now_while_the_document_keeps_being_written()
    {
        // The deep brain is writing a document; the person asks something.
        var mid = new MindsNow(FloorSpeaking: false, DeepWorking: true, CallerSpeaking: false);
        Assert.Equal(MindMove.Start, ConcurrentMinds.Floor(LiveEvent.LiveTurnArrived, mid));   // answered now
        Assert.Equal(MindMove.KeepRunning, ConcurrentMinds.Deep(LiveEvent.LiveTurnArrived));    // document untouched

        // The person talks over the floor's reply: the reply stops, the document still does not.
        var speaking = new MindsNow(FloorSpeaking: true, DeepWorking: true, CallerSpeaking: true);
        Assert.Equal(MindMove.CancelNow, ConcurrentMinds.Floor(LiveEvent.CallerBargedIn, speaking));
        Assert.Equal(MindMove.KeepRunning, ConcurrentMinds.Deep(LiveEvent.CallerBargedIn));

        // The document finishes in a quiet gap: it folds into the conversation rather than waiting as a turn.
        Assert.Equal(MindMove.FoldIn, ConcurrentMinds.Floor(LiveEvent.DeepFinished, Quiet));
    }

    #endregion

    #region negative: under pressure the deep brain yields speed, not its place

    [Fact]
    public void Memory_pressure_slows_the_deep_brain_but_never_cancels_it()
        => Assert.Equal(MindMove.KeepRunning, ConcurrentMinds.Deep(LiveEvent.MemoryPressure));

    [Fact]
    public void Memory_pressure_leaves_the_floor_untouched()
        => Assert.Equal(MindMove.Unchanged, ConcurrentMinds.Floor(LiveEvent.MemoryPressure, Quiet));

    #endregion

    #region recovery: a kill mid-document resumes, and the floor comes back first

    [Fact]
    public void A_checkpointed_deliverable_resumes_after_a_restart()
        => Assert.Equal(DeepRecovery.Resume, ConcurrentMinds.Recover(wasRunning: true, checkpointed: true, sideEffectFree: true));

    [Fact]
    public void An_uncheckpointed_deliverable_begins_again_after_a_restart()
        => Assert.Equal(DeepRecovery.Restart, ConcurrentMinds.Recover(wasRunning: true, checkpointed: false, sideEffectFree: true));

    [Fact]
    public void A_deliverable_that_changed_the_world_is_not_re_run()
        => Assert.Equal(DeepRecovery.Drop, ConcurrentMinds.Recover(wasRunning: true, checkpointed: true, sideEffectFree: false));

    [Fact]
    public void Nothing_in_flight_recovers_nothing()
        => Assert.Equal(DeepRecovery.None, ConcurrentMinds.Recover(wasRunning: false, checkpointed: false, sideEffectFree: true));

    [Fact]
    public void The_floor_comes_back_before_the_deep_work_resumes()
        => Assert.Equal(Mind.Floor, ConcurrentMinds.RestoreFirst);

    #endregion

    #region indexing-prep under concurrency (the owner: "build concurrently too", 2026-12-05)

    [Fact]
    public void The_index_build_does_not_wait_for_an_idle_phone()
        => Assert.False(ConcurrentMinds.WaitsForIdle(DeepPhase.Preparing));

    [Fact]
    public void Producing_a_deliverable_does_not_wait_for_an_idle_phone_either()
        => Assert.False(ConcurrentMinds.WaitsForIdle(DeepPhase.Producing));

    [Fact]
    public void An_index_build_folds_nothing_into_the_stream()
        => Assert.False(ConcurrentMinds.FoldsIn(DeepPhase.Preparing));

    [Fact]
    public void A_finished_deliverable_folds_into_the_stream()
        => Assert.True(ConcurrentMinds.FoldsIn(DeepPhase.Producing));

    [Fact]
    public void A_live_turn_during_an_index_build_is_answered_while_the_build_keeps_running()
    {
        // The deep brain is Preparing (indexing) while the person asks something: the floor answers
        // now, the build keeps going (deep work is never evicted by a turn), and the floor still wins
        // the scarce thing it needs.
        var building = new MindsNow(FloorSpeaking: false, DeepWorking: true, CallerSpeaking: false);
        Assert.Equal(MindMove.Start, ConcurrentMinds.Floor(LiveEvent.LiveTurnArrived, building));
        Assert.Equal(MindMove.KeepRunning, ConcurrentMinds.Deep(LiveEvent.LiveTurnArrived));
        Assert.Equal(Mind.Floor, ConcurrentMinds.Priority(new MindsNow(FloorSpeaking: true, DeepWorking: true, CallerSpeaking: false)));
    }

    #endregion

    #region routing: ConcurrentMinds is the serving path's slot policy (its production caller)

    [Fact]
    public void A_spoken_turn_and_a_foreground_ask_are_the_floors()
    {
        Assert.Equal(Mind.Floor, ConcurrentMinds.SlotFor(AskLane.Assistant));
        Assert.Equal(Mind.Floor, ConcurrentMinds.SlotFor(AskLane.Foreground));
        Assert.False(ConcurrentMinds.RoutesToDeep(AskLane.Assistant));
        Assert.False(ConcurrentMinds.RoutesToDeep(AskLane.Foreground));
    }

    [Fact]
    public void Background_work_is_the_deep_brains()
    {
        Assert.Equal(Mind.Deep, ConcurrentMinds.SlotFor(AskLane.Background));
        Assert.True(ConcurrentMinds.RoutesToDeep(AskLane.Background));
    }

    #endregion

    #region GATE 1 (met): the engine runs the floor and the deep brain as two concurrent generators

    // This WAS skipped-RED while ConcurrentMinds had no caller. It is now a real integration assertion
    // over the serving path: two RequestCoordinators - a floor and a deep - behind one SlottedAskFront
    // routed by ConcurrentMinds. A Background ask and a live Assistant turn run as TWO generators at
    // once, and the live turn does NOT evict the in-flight deep work - the one-worker coordinator's
    // TakeFromBackground cannot reach across, because the two land on different workers. The engine the
    // old skip reason called "still one-worker, running ONE generator" is now two.
    //
    // What this does NOT assert is gate 2: that the two MODEL generators fit and the floor stays
    // responsive on a 3.6 GB P30 (core-split, BrainHold, the 750 MB index build). That is a device
    // measurement, below, still RED. The generators here are gated fakes, so the test is deterministic.

    [Fact]
    public async Task The_engine_runs_the_floor_and_the_deep_brain_as_two_concurrent_generators()
    {
        var limits = ServiceLimits.Default with
        {
            TextWriteInterval = TimeSpan.Zero,
            GenerationDeadline = TimeSpan.FromMinutes(5),   // generous: nothing is cut in the brief concurrency window
            LoadWaitBudget = TimeSpan.FromSeconds(10),
        };
        var dir = Directory.CreateTempSubdirectory("circleai-gate1-").FullName;
        try
        {
            var floorBrain = new GatedBrain();
            var deepBrain = new GatedBrain();
            using var floorStore = new SqliteAskStore(Path.Combine(dir, "floor.db"));
            using var deepStore = new SqliteAskStore(Path.Combine(dir, "deep.db"));
            await using var floor = new RequestCoordinator(floorStore, floorBrain, limits);
            await using var deep = new RequestCoordinator(deepStore, deepBrain, limits);
            var engine = new SlottedAskFront(floor, deep, toDeep: s => ConcurrentMinds.RoutesToDeep(s.Lane));
            floor.Start();
            deep.Start();

            // The deep brain begins a deliverable and is held mid-generation.
            var deepAsk = engine.Submit(new AskSubmission("internal:wolverine", "d1", "", AskLane.Background, "write the document", "write the document"));
            Assert.True(deepAsk.Accepted, "the deep work was refused");
            await deepBrain.Generating.Task.WaitAsync(TimeSpan.FromSeconds(60));
            Assert.True(deepBrain.IsGenerating);

            // A live turn lands WHILE the deep brain is mid-generation: it is routed to the floor.
            var floorAsk = engine.Submit(new AskSubmission("internal:assistant", "f1", "", AskLane.Assistant, "what time is it?", "what time is it?"));
            Assert.True(floorAsk.Accepted, "the live turn was refused");
            await floorBrain.Generating.Task.WaitAsync(TimeSpan.FromSeconds(60));

            // TWO GENERATORS AT ONCE, and the live turn did not evict the deep work.
            Assert.True(floorBrain.IsGenerating && deepBrain.IsGenerating, "both minds are not generating at once");
            Assert.False(deepBrain.Cancelled, "the live turn evicted the deep work");
            Assert.False(deepBrain.Done, "the deep work ended instead of running on");

            // Let the floor answer; the deep work is still untouched by it.
            floorBrain.Finish();
            var floorDone = await floor.WaitAsync("internal:assistant", floorAsk.Record!.Id, TimeSpan.FromSeconds(60), CancellationToken.None);
            Assert.Equal(AskState.Succeeded, floorDone!.State);
            Assert.False(deepBrain.Cancelled, "answering the floor cancelled the deep work");

            // Let the deep work finish on its own terms.
            deepBrain.Finish();
            var deepDone = await deep.WaitAsync("internal:wolverine", deepAsk.Record!.Id, TimeSpan.FromSeconds(60), CancellationToken.None);
            Assert.Equal(AskState.Succeeded, deepDone!.State);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, recursive: true); } catch { /* temp */ }
        }
    }

    /// <summary>
    /// A brain that reports Ready, signals when it has begun a generation, and holds there until the
    /// test lets it finish - so two can be caught running at once, and a cancel (eviction) is recorded.
    /// </summary>
    private sealed class GatedBrain : IBrainWorker
    {
        public readonly TaskCompletionSource Generating = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public volatile bool IsGenerating;
        public volatile bool Done;
        public volatile bool Cancelled;

        public void Finish() => _finish.TrySetResult();

        public BrainWorkerStatus Status { get; } =
            BrainWorkerStatus.NotStarted(DateTimeOffset.UtcNow) with { Phase = BrainPhase.Ready, ModelId = "gated" };
        public event EventHandler<BrainWorkerStatus>? StatusChanged { add { } remove { } }
        public event EventHandler<AnsweringBrain>? AnsweringChanged { add { } remove { } }
        public Task EnsureReadyAsync(CancellationToken ct) => Task.CompletedTask;

        public async IAsyncEnumerable<BrainChunk> GenerateAsync(BrainJob job, [EnumeratorCancellation] CancellationToken ct)
        {
            IsGenerating = true;
            Generating.TrySetResult();
            try
            {
                await _finish.Task.WaitAsync(ct);   // held mid-generation until the test lets it finish (or the worker is cancelled)
            }
            finally
            {
                IsGenerating = false;
                if (ct.IsCancellationRequested) Cancelled = true;
            }
            Done = true;
            yield return new BrainChunk("done. ");
            yield return new BrainChunk(string.Empty, Final: true,
                Timing: new TurnTiming(PrefillMs: 1, PromptTokens: 1, DecodeMs: 1, OutputTokens: 1, ModelId: "gated"));
        }

        public Task ReleaseAsync(CancellationToken ct) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    #endregion

    #region the owner's scenario: continuous conversation WHILE the deep brain drafts a document

    // "Converse and generate a document at the same time" (the owner). The policy test above
    // (A_live_turn_mid_document...) is the rule; this drives it through the ENGINE: a document held
    // mid-draft on the deep brain while the floor answers a STREAM of conversation turns - each
    // answered, none evicting the draft, the draft still being written the whole time.

    [Fact]
    public async Task The_floor_holds_a_continuous_conversation_while_the_deep_brain_drafts_a_document()
    {
        var limits = ServiceLimits.Default with
        {
            TextWriteInterval = TimeSpan.Zero,
            GenerationDeadline = TimeSpan.FromMinutes(5),
            LoadWaitBudget = TimeSpan.FromSeconds(10),
        };
        var dir = Directory.CreateTempSubdirectory("circleai-converse-draft-").FullName;
        try
        {
            var floorBrain = new QuickBrain();
            var deepBrain = new GatedBrain();   // the document, held mid-draft for the whole conversation
            using var floorStore = new SqliteAskStore(Path.Combine(dir, "floor.db"));
            using var deepStore = new SqliteAskStore(Path.Combine(dir, "deep.db"));
            await using var floor = new RequestCoordinator(floorStore, floorBrain, limits);
            await using var deep = new RequestCoordinator(deepStore, deepBrain, limits);
            var engine = new SlottedAskFront(floor, deep, toDeep: s => ConcurrentMinds.RoutesToDeep(s.Lane));
            floor.Start();
            deep.Start();

            // The deep brain begins drafting a document and is held mid-draft.
            var draft = engine.Submit(new AskSubmission("internal:wolverine", "doc1", "", AskLane.Background, "draft a report on the quarter", "draft a report on the quarter"));
            Assert.True(draft.Accepted, "the draft was refused");
            await deepBrain.Generating.Task.WaitAsync(TimeSpan.FromSeconds(60));

            // The conversation goes on - several turns - WHILE the document is still being written.
            for (var i = 0; i < 3; i++)
            {
                var turn = engine.Submit(new AskSubmission("internal:assistant", $"turn{i}", "", AskLane.Assistant, "what time is it?", "what time is it?", Spoken: true));
                Assert.True(turn.Accepted, $"turn {i} was refused");
                var done = await floor.WaitAsync("internal:assistant", turn.Record!.Id, TimeSpan.FromSeconds(60), CancellationToken.None);
                Assert.Equal(AskState.Succeeded, done!.State);                      // the floor answered this turn
                Assert.False(deepBrain.Done, "the draft ended instead of being written on");
                Assert.False(deepBrain.Cancelled, "a conversation turn evicted the draft");
            }
            Assert.Equal(3, floorBrain.Answered);
            Assert.True(deepBrain.IsGenerating, "the document stopped being written during the conversation");

            // The document finishes on its own terms, after the conversation.
            deepBrain.Finish();
            var doc = await deep.WaitAsync("internal:wolverine", draft.Record!.Id, TimeSpan.FromSeconds(60), CancellationToken.None);
            Assert.Equal(AskState.Succeeded, doc!.State);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, recursive: true); } catch { /* temp */ }
        }
    }

    /// <summary>A floor brain that answers each turn at once - the resident 2B holding the conversation.</summary>
    private sealed class QuickBrain : IBrainWorker
    {
        private int _answered;
        public int Answered => System.Threading.Volatile.Read(ref _answered);

        public BrainWorkerStatus Status { get; } =
            BrainWorkerStatus.NotStarted(DateTimeOffset.UtcNow) with { Phase = BrainPhase.Ready, ModelId = "floor-2b" };
        public event EventHandler<BrainWorkerStatus>? StatusChanged { add { } remove { } }
        public event EventHandler<AnsweringBrain>? AnsweringChanged { add { } remove { } }
        public Task EnsureReadyAsync(CancellationToken ct) => Task.CompletedTask;

        public async IAsyncEnumerable<BrainChunk> GenerateAsync(BrainJob job, [EnumeratorCancellation] CancellationToken ct)
        {
            System.Threading.Interlocked.Increment(ref _answered);
            await Task.Yield();
            yield return new BrainChunk("the time. ");
            yield return new BrainChunk(string.Empty, Final: true,
                Timing: new TurnTiming(PrefillMs: 1, PromptTokens: 1, DecodeMs: 1, OutputTokens: 1, ModelId: "floor-2b"));
        }

        public Task ReleaseAsync(CancellationToken ct) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    #endregion

    #region GATE 2 (RED): unproven on device

    // Still skipped, so every run reports gate 2 as RED with the reason. Un-skip only when a P30 run
    // proves it; un-skipped-but-unproven it fails (red) by design - never let it pass empty.

    [Fact(Skip = "RED - unproven on device. A 750 MB index build resident with the floor on a 3.6 GB P30 WHILE conversing was never measured to hold; idle-only was (2026-11-13). Idle-takeover is throughput, not footprint. Prove the fit on the P30, then un-skip.")]
    public void A_concurrent_index_build_and_a_resident_floor_fit_in_P30_RAM_while_conversing()
        => Assert.True(false, "Not proven: needs a P30 run - priority scheduling does not shrink the 750 MB + floor footprint.");

    #endregion
}
