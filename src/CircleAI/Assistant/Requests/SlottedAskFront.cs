// SlottedAskFront.cs
//
// TWO FRONTS, ONE DOOR: the floor and the deep brain, each its own IAskFront (its own
// RequestCoordinator over its own worker), behind one IAskFront the callers still see.
//
// This is how "two concurrent minds" reaches the queue without surgery on the one tested
// coordinator. A submission is routed to ONE front by its lane - the live conversation
// (Assistant / Foreground) to the floor, work nobody is watching (Background: a deliverable,
// an index prompt) to the deep brain - and the OTHER front is never touched. That is the
// whole point: today a live turn cancels background work on the one worker
// (RequestCoordinator.TakeFromBackground); here a live turn and the deep brain's work sit on
// different fronts, different workers, so the deep brain is never evicted by someone speaking
// (ConcurrentMinds.Deep = KeepRunning, made true by construction).
//
// Reads that name an ask (Status/Cancel/Wait/Position) go to whichever front owns it; List
// merges both. Both fronts' Changed events surface as this one's.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace CircleAI.Assistant.Requests;

/// <summary>One <see cref="IAskFront"/> over a floor front and a deep front, routed by lane.</summary>
public sealed class SlottedAskFront : IAskFront
{
    private readonly IAskFront _floor;
    private readonly IAskFront _deep;
    private readonly Func<AskSubmission, bool> _toDeep;

    /// <summary>
    /// Routes to <paramref name="floor"/> (the live conversation) or <paramref name="deep"/> (work nobody is
    /// watching). <paramref name="toDeep"/> decides which; the default sends the Background lane to the deep
    /// brain and everything else to the floor.
    /// </summary>
    public SlottedAskFront(IAskFront floor, IAskFront deep, Func<AskSubmission, bool>? toDeep = null)
    {
        _floor = floor ?? throw new ArgumentNullException(nameof(floor));
        _deep = deep ?? throw new ArgumentNullException(nameof(deep));
        _toDeep = toDeep ?? (s => s.Lane == AskLane.Background);
        _floor.Changed += Relay;
        _deep.Changed += Relay;
    }

    private void Relay(object? sender, AskRecord record) => Changed?.Invoke(this, record);

    /// <inheritdoc />
    public event EventHandler<AskRecord>? Changed;

    /// <summary>Whether a submission would be routed to the deep brain rather than the floor.</summary>
    public bool RoutesToDeep(AskSubmission submission)
    {
        ArgumentNullException.ThrowIfNull(submission);
        return _toDeep(submission);
    }

    /// <inheritdoc />
    public AskAdmission Submit(AskSubmission submission)
    {
        ArgumentNullException.ThrowIfNull(submission);
        // ONE FRONT, NEVER BOTH. The floor is not told a deep ask arrived, and - the point of all this -
        // the deep brain is not told a person spoke, so its work is not taken away (contrast
        // RequestCoordinator.TakeFromBackground, which cancels background work for any non-background ask).
        return (_toDeep(submission) ? _deep : _floor).Submit(submission);
    }

    /// <inheritdoc />
    public void ReadAhead(AskSubmission soFar)
    {
        ArgumentNullException.ThrowIfNull(soFar);
        // A head start is for the live turn it precedes; it belongs to the floor.
        _floor.ReadAhead(soFar);
    }

    /// <inheritdoc />
    public Task RehearseAsync(AskSubmission question, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(question);
        // Warm the path the first real question takes: the floor's.
        return _floor.RehearseAsync(question, ct);
    }

    /// <inheritdoc />
    public AskRecord? Status(string callerKey, string askId) =>
        _floor.Status(callerKey, askId) ?? _deep.Status(callerKey, askId);

    /// <inheritdoc />
    public bool Cancel(string callerKey, string askId) =>
        _floor.Cancel(callerKey, askId) || _deep.Cancel(callerKey, askId);

    /// <inheritdoc />
    public IReadOnlyList<AskRecord> List(string callerKey, int limit, bool openOnly = false)
    {
        var floor = _floor.List(callerKey, limit, openOnly);
        var deep = _deep.List(callerKey, limit, openOnly);
        if (deep.Count == 0) return floor;
        if (floor.Count == 0) return deep;
        return floor.Concat(deep).OrderByDescending(r => r.CreatedAt).Take(limit).ToList();
    }

    /// <inheritdoc />
    public int PositionOf(string askId)
    {
        var p = _floor.PositionOf(askId);
        return p >= 0 ? p : _deep.PositionOf(askId);
    }

    /// <inheritdoc />
    public Task<AskRecord?> WaitAsync(string callerKey, string askId, TimeSpan budget, CancellationToken ct) =>
        Owner(callerKey, askId).WaitAsync(callerKey, askId, budget, ct);

    /// <inheritdoc />
    public Task<AskRecord?> WaitForChangeAsync(string callerKey, string askId, long afterSeq, TimeSpan budget, CancellationToken ct) =>
        Owner(callerKey, askId).WaitForChangeAsync(callerKey, askId, afterSeq, budget, ct);

    // Whichever front holds the ask; the floor when neither does (its Wait returns the null record then).
    private IAskFront Owner(string callerKey, string askId) =>
        _deep.Status(callerKey, askId) is not null ? _deep : _floor;
}
