// SlottedAskFrontTests.cs
//
// The routing front for two concurrent minds: a submission goes to the floor or the deep
// brain by lane, and the other front is never touched - which is how "a live turn never
// evicts the deep brain" (ConcurrentMinds.Deep = KeepRunning) is true by construction, not
// by the one-worker coordinator's TakeFromBackground eviction.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CircleAI.Assistant.Requests;
using Xunit;

namespace CircleAI.Tests;

public sealed class SlottedAskFrontTests
{
    // A monotonic clock across fronts so a later Submit has a later CreatedAt, for merge-order asserts.
    private static int _seqAll;
    private static DateTimeOffset NextAt() =>
        new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).AddSeconds(Interlocked.Increment(ref _seqAll));

    private sealed class RecordingFront : IAskFront
    {
        public readonly string Name;
        public int SubmitCount, ReadAheadCount, RehearseCount, CancelCount;
        public readonly List<AskSubmission> Submitted = new();
        private readonly Dictionary<string, AskRecord> _byId = new(StringComparer.Ordinal);
        private int _n;

        public RecordingFront(string name) => Name = name;

        public event EventHandler<AskRecord>? Changed;
        public void FireChanged(AskRecord record) => Changed?.Invoke(this, record);

        public AskAdmission Submit(AskSubmission s)
        {
            SubmitCount++;
            Submitted.Add(s);
            var rec = AskRecord.Accept($"{Name}-{++_n}", s, NextAt());
            _byId[rec.Id] = rec;
            return AskAdmission.Of(rec, duplicate: false, position: 0);
        }

        public void ReadAhead(AskSubmission soFar) => ReadAheadCount++;
        public Task RehearseAsync(AskSubmission question, CancellationToken ct) { RehearseCount++; return Task.CompletedTask; }

        public AskRecord? Status(string callerKey, string askId) =>
            _byId.TryGetValue(askId, out var r) && r.CallerKey == callerKey ? r : null;

        public bool Cancel(string callerKey, string askId)
        {
            CancelCount++;
            return _byId.ContainsKey(askId);
        }

        public IReadOnlyList<AskRecord> List(string callerKey, int limit, bool openOnly = false) =>
            _byId.Values.Where(r => r.CallerKey == callerKey).OrderByDescending(r => r.CreatedAt).Take(limit).ToList();

        public int PositionOf(string askId) => _byId.ContainsKey(askId) ? 0 : -1;

        public Task<AskRecord?> WaitAsync(string callerKey, string askId, TimeSpan budget, CancellationToken ct) =>
            Task.FromResult(_byId.TryGetValue(askId, out var r) ? r : null);

        public Task<AskRecord?> WaitForChangeAsync(string callerKey, string askId, long afterSeq, TimeSpan budget, CancellationToken ct) =>
            Task.FromResult(_byId.TryGetValue(askId, out var r) ? r : null);
    }

    private static AskSubmission Ask(AskLane lane, string caller = "c") =>
        new(CallerKey: caller, ClientRequestId: null, SessionId: "", Lane: lane, Message: "hi");

    #region routing by lane

    [Fact]
    public void A_spoken_turn_goes_to_the_floor()
    {
        var floor = new RecordingFront("floor");
        var deep = new RecordingFront("deep");
        new SlottedAskFront(floor, deep).Submit(Ask(AskLane.Assistant));
        Assert.Equal(1, floor.SubmitCount);
        Assert.Equal(0, deep.SubmitCount);
    }

    [Fact]
    public void A_foreground_app_ask_goes_to_the_floor()
    {
        var floor = new RecordingFront("floor");
        var deep = new RecordingFront("deep");
        new SlottedAskFront(floor, deep).Submit(Ask(AskLane.Foreground));
        Assert.Equal(1, floor.SubmitCount);
        Assert.Equal(0, deep.SubmitCount);
    }

    [Fact]
    public void Background_work_goes_to_the_deep_brain()
    {
        var floor = new RecordingFront("floor");
        var deep = new RecordingFront("deep");
        new SlottedAskFront(floor, deep).Submit(Ask(AskLane.Background));
        Assert.Equal(0, floor.SubmitCount);
        Assert.Equal(1, deep.SubmitCount);
    }

    [Fact]
    public void A_live_turn_never_touches_the_deep_front_at_all()
    {
        // The whole point: a person speaking does not reach the deep brain, so nothing it is doing
        // can be taken away by the live turn.
        var floor = new RecordingFront("floor");
        var deep = new RecordingFront("deep");
        var slotted = new SlottedAskFront(floor, deep);
        slotted.Submit(Ask(AskLane.Assistant));
        slotted.ReadAhead(Ask(AskLane.Assistant));
        Assert.Equal(0, deep.SubmitCount);
        Assert.Equal(0, deep.ReadAheadCount);
        Assert.Equal(1, floor.SubmitCount);
    }

    [Fact]
    public void RoutesToDeep_reflects_the_lane()
    {
        var slotted = new SlottedAskFront(new RecordingFront("floor"), new RecordingFront("deep"));
        Assert.True(slotted.RoutesToDeep(Ask(AskLane.Background)));
        Assert.False(slotted.RoutesToDeep(Ask(AskLane.Assistant)));
        Assert.False(slotted.RoutesToDeep(Ask(AskLane.Foreground)));
    }

    [Fact]
    public void A_custom_route_is_honoured()
    {
        var floor = new RecordingFront("floor");
        var deep = new RecordingFront("deep");
        var slotted = new SlottedAskFront(floor, deep, toDeep: s => s.Spoken);
        slotted.Submit(Ask(AskLane.Assistant) with { Spoken = true });
        Assert.Equal(1, deep.SubmitCount);
        Assert.Equal(0, floor.SubmitCount);
    }

    #endregion

    #region id-keyed ops route to the owning front; List merges

    [Fact]
    public void Status_finds_an_ask_on_either_front_and_null_for_neither()
    {
        var floor = new RecordingFront("floor");
        var deep = new RecordingFront("deep");
        var slotted = new SlottedAskFront(floor, deep);
        var onFloor = slotted.Submit(Ask(AskLane.Assistant)).Record!.Id;
        var onDeep = slotted.Submit(Ask(AskLane.Background)).Record!.Id;
        Assert.NotNull(slotted.Status("c", onFloor));
        Assert.NotNull(slotted.Status("c", onDeep));
        Assert.Null(slotted.Status("c", "no-such-id"));
    }

    [Fact]
    public void Cancel_routes_to_the_front_that_owns_the_ask()
    {
        var floor = new RecordingFront("floor");
        var deep = new RecordingFront("deep");
        var slotted = new SlottedAskFront(floor, deep);
        var onDeep = slotted.Submit(Ask(AskLane.Background)).Record!.Id;
        Assert.True(slotted.Cancel("c", onDeep));
        Assert.False(slotted.Cancel("c", "no-such-id"));
    }

    [Fact]
    public void ReadAhead_and_Rehearse_go_to_the_floor()
    {
        var floor = new RecordingFront("floor");
        var deep = new RecordingFront("deep");
        var slotted = new SlottedAskFront(floor, deep);
        slotted.ReadAhead(Ask(AskLane.Assistant));
        slotted.RehearseAsync(Ask(AskLane.Assistant), default).GetAwaiter().GetResult();
        Assert.Equal(1, floor.ReadAheadCount);
        Assert.Equal(1, floor.RehearseCount);
        Assert.Equal(0, deep.ReadAheadCount);
        Assert.Equal(0, deep.RehearseCount);
    }

    [Fact]
    public void List_merges_both_fronts_newest_first()
    {
        var floor = new RecordingFront("floor");
        var deep = new RecordingFront("deep");
        var slotted = new SlottedAskFront(floor, deep);
        slotted.Submit(Ask(AskLane.Assistant));   // floor, earlier
        slotted.Submit(Ask(AskLane.Background));   // deep, later
        var list = slotted.List("c", 10);
        Assert.Equal(2, list.Count);
        Assert.Equal(AskLane.Background, list[0].Lane);   // newest first
        Assert.Equal(AskLane.Assistant, list[1].Lane);
    }

    [Fact]
    public void Changed_from_either_front_surfaces_as_one_event()
    {
        var floor = new RecordingFront("floor");
        var deep = new RecordingFront("deep");
        var slotted = new SlottedAskFront(floor, deep);
        AskRecord? seen = null;
        slotted.Changed += (_, r) => seen = r;

        var rec = AskRecord.Accept("x", Ask(AskLane.Assistant), NextAt());
        floor.FireChanged(rec);
        Assert.Same(rec, seen);

        seen = null;
        deep.FireChanged(rec);
        Assert.Same(rec, seen);
    }

    #endregion
}
