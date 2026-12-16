// TokenCost.cs
//
// WHAT A TOKEN COSTS IS WHAT IT COST, AT THE SPEED THE PROCESSOR WAS ALLOWED THEN (2026-12-16). An answer is planned on how long
// its brain last took to read and to write a token, and a device that has grown hot since is slower than that: on StarDust the
// watch held its processor to 1363 MHz of 1709, and every token took 1.24 times as long. So the speed allowed while a cost was
// measured is kept with it, and the cost is told at the speed allowed when somebody asks (DeviceContext.SpeedAllowed).

using System;

namespace CircleAI.Inference;

/// <summary>How long one token took when it was last measured, and how fast the processor was allowed to run meanwhile.</summary>
/// <param name="Measured">What one token took.</param>
/// <param name="Allowed">The share of its top speed the processor was allowed; null when nothing said.</param>
internal sealed record TokenCost(TimeSpan Measured, double? Allowed)
{
    /// <summary>What one takes with the processor allowed <paramref name="now"/> of its top speed; as measured where either is not known.</summary>
    internal TimeSpan At(double? now) =>
        Allowed is > 0 and var then && now is > 0 and var allowed ? Measured * (then / allowed) : Measured;

    /// <summary>
    /// What a token takes now, from what the service remembers one takes at the processor's full speed
    /// (<see cref="BrainSpeed.AtFullSpeedOf"/>). Null when nothing is remembered.
    /// </summary>
    internal static TimeSpan? Remembered(TimeSpan? cost, double? now) =>
        cost is { Ticks: > 0 } kept ? new TokenCost(kept, 1).At(now) : null;

    /// <summary>What the processor was allowed over a stretch of work, from what it was as the stretch began and as it ended.</summary>
    internal static double? Between(double? began, double? ended) =>
        began is { } from && ended is { } to ? (from + to) / 2 : ended ?? began;
}
