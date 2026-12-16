// BrainSpeed.cs
//
// HOW FAST A BRAIN ANSWERS ON THIS DEVICE - MEASURED, OR ESTIMATED, AND SAID. NEVER A GATE.
//
// This used to decide brains too: below four tokens a second a brain was "too slow to talk with"
// and passed over, whatever its rank. On the P30, where the C# 2B reads at 1.7, that handed every
// pick back to MNN - the selector, setup, the upgrade path, the stand-in, the brain kept while a
// candidate waits, the balance, the validation and the picture route. The owner ruled it out on
// 2026-11-04: "no rule is valid - if these are cars then a mini cooper must do the best it can do
// with what it has as resources and an F1 car must do the best it can do with what it has as
// resources." Brains are chosen by ModelChoice.Best (the Bonsai 2 fleet first, then rank); how
// fast one answers here is the engine's to make the most of, and this says what it is.
//
// SPEED IS MEASURED, NOT DECLARED. SelfModel keeps the decode speed of every model that has
// answered here. A model that has never run here is estimated from one that has, on the same
// engine: producing a token means reading the weights once, so speed goes with the inverse of
// their size. No measurement on that engine at all means no estimate - unknown, never assumed.
//
// AND READING THEM IS NOT EQUALLY QUICK IN EVERY PACKING (OPEN-GAPS C8), AND WHICH IS QUICKER IS THE
// DEVICE'S TO SAY, NOT A CONSTANT. A brain is estimated from one in its own packing where one has run;
// across packings, by how fast this device's kernels read each (KernelThreads, measured once). Measured
// 2026-11-20, both devices we have decode PTQ1_0 faster - an x64 laptop reads it outright faster (2.05
// vs 1.85 GB/s), the P30 reads PQ2_0 faster per byte but over a 21%-larger file. An earlier note here put
// PQ2_0 about 3.6x faster on the build desktop; that no longer reproduces - which is exactly why the
// factor is measured per device and never assumed.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using CircleAI.Core;
using CircleAI.Core.Models;

namespace CircleAI.Inference;

/// <summary>How fast a brain answers on this device, measured or estimated.</summary>
public static class BrainSpeed
{
    /// <summary>Measured speeds from somewhere other than the device's memory: a test, a host without one.</summary>
    public static Func<string, double?>? Measured { get; set; }

    /// <summary>
    /// How fast this device's kernels read each packing; null reads what the device measured
    /// (<see cref="Managed.Kernels.KernelThreads.Remembered"/>). A setting so a test decides.
    /// </summary>
    public static Func<Managed.Kernels.KernelThreads.Choice?>? Kernels { get; set; }

    /// <summary>The decode speed this device has measured for a model, or null.</summary>
    public static double? MeasuredOf(string modelId) => Seen(modelId)?.Speed;

    // The speed measured for a model, and the share of its top speed the processor was allowed meanwhile, where that is known.
    private static (double Speed, double? Allowed)? Seen(string modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId)) return null;
        try
        {
            if (Measured?.Invoke(modelId) is > 0 and var hooked) return (hooked, null);
            var seen = CircleAI.SelfKnowledge.SelfModel.Current?.About(modelId);
            return seen?.TokensPerSecond is > 0 and var known ? (known, seen.SpeedAllowed) : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>What this device measured for a model, told at its processor's full speed; null when nothing was.</summary>
    /// <remarks>
    /// FOR WHOEVER PUTS THE HEAT OF THE MOMENT ON IT (TokenCost.Remembered; 2026-12-16). Only the last answer's speed is kept, and
    /// one written on a hot device has that heat in it already: on StarDust it was put on again, and the next answer was given
    /// 42 tokens where 52 had room. Told at full speed, what the hot watch wrote in 3219 ms is 2568 - the cool one took 2565.
    /// </remarks>
    internal static double? AtFullSpeedOf(string modelId) =>
        Seen(modelId) is { } seen ? seen.Speed / (seen.Allowed is > 0 and <= 1 and var share ? share : 1) : null;

    /// <summary>
    /// The model's speed here: measured if it has run, otherwise estimated from the nearest-sized
    /// model that has run on the same engine, otherwise null.
    /// </summary>
    /// <param name="entry">The model asked about.</param>
    /// <param name="catalogue">The models it may be estimated from.</param>
    public static Estimate? Of(ModelEntry entry, IEnumerable<ModelEntry> catalogue)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(catalogue);

        if (MeasuredOf(entry.Name) is { } measured) return new Estimate(measured, entry.Name);
        if (entry.TotalBytes <= 0) return null;

        var runs = new List<(ModelEntry Model, double Speed)>();
        foreach (var other in catalogue)
        {
            if (other.Engine != entry.Engine || other.TotalBytes <= 0
                || string.Equals(other.Name, entry.Name, StringComparison.OrdinalIgnoreCase)) continue;
            if (MeasuredOf(other.Name) is { } speed) runs.Add((other, speed));
        }
        if (runs.Count == 0) return null;

        // ITS OWN PACKING WHERE ONE HAS RUN; ANOTHER ONLY WHEN NONE HAS, scaled by the kernels.
        var packing = PackingOf(entry);
        var alike = runs.Where(r => PackingOf(r.Model) == packing).ToList();
        var kernels = alike.Count == 0 ? KernelsHere() : null;

        Estimate? nearest = null;
        var nearestDistance = double.MaxValue;
        foreach (var (other, speed) in alike.Count > 0 ? alike : runs)
        {
            var distance = Math.Abs(Math.Log((double)other.TotalBytes / entry.TotalBytes));
            if (distance >= nearestDistance) continue;
            nearestDistance = distance;
            var factor = kernels?.PackingFactor(other.Quantization, entry.Quantization) ?? 1.0;
            nearest = new Estimate(speed * other.TotalBytes / entry.TotalBytes * factor, other.Name);
        }
        return nearest;
    }

    // The C# engine's packing of a row - the kernel its weights are read with - or null for any other engine.
    private static string? PackingOf(ModelEntry entry) =>
        entry.Engine == ModelEngine.Managed ? Managed.Kernels.KernelThreads.Packing(entry.Quantization) : null;

    // What this device measured of its kernels; null when nothing was, or it could not be read.
    private static Managed.Kernels.KernelThreads.Choice? KernelsHere()
    {
        try { return Kernels is { } hooked ? hooked() : Managed.Kernels.KernelThreads.Remembered(); }
        catch { return null; }
    }

    /// <summary>A speed, and the model it was measured on.</summary>
    /// <param name="TokensPerSecond">Decode speed.</param>
    /// <param name="From">The model measured: the same one, or the sibling it was scaled from.</param>
    public sealed record Estimate(double TokensPerSecond, string From);
}
