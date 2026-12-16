// WhatAHotProcessorAllowsTests.cs
//
// WHAT A HOT DEVICE LETS ITS PROCESSOR DO, READ FROM THE KERNEL, AND WHAT A TOKEN THEN COSTS (2026-12-16). StarDust held its
// processor to 1363 MHz of 1709 from 42.3 C, and every token took 1.24 times as long; the answer was planned on the speed of the
// cooler watch before it. How the plan uses both is in StarDustTimeoutTests; here are the two on their own, off a device.

using System;
using System.IO;
using CircleAI.Core;
using CircleAI.Inference;
using Xunit;

namespace CircleAI.Tests;

public sealed class WhatAHotProcessorAllowsTests : IDisposable
{
    private readonly string _cpus = Directory.CreateTempSubdirectory("circleai-cpus-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_cpus, recursive: true); } catch { /* temp */ }
    }

    // The kernel's tree: one folder a core, its top speed and the one it is allowed now, in kHz.
    private WhatAHotProcessorAllowsTests Core(int core, string top, string now)
    {
        var folder = Directory.CreateDirectory(Path.Combine(_cpus, "cpu" + core, "cpufreq")).FullName;
        File.WriteAllText(Path.Combine(folder, "cpuinfo_max_freq"), top + "\n");
        File.WriteAllText(Path.Combine(folder, "scaling_max_freq"), now + "\n");
        return this;
    }

    private void Cores(int first, int count, long top, long now)
    {
        for (var i = first; i < first + count; i++) Core(i, top.ToString(), now.ToString());
    }

    [Fact]
    public void A_watch_held_back_by_heat_says_how_far()
    {
        Cores(0, 4, 1_708_800, 1_708_800);
        Assert.Equal(1.0, DeviceContext.SpeedAllowed(_cpus, 4));

        Cores(0, 4, 1_708_800, 1_363_200);   // StarDust, 2026-12-16, "Serious"
        Assert.Equal(0.798, DeviceContext.SpeedAllowed(_cpus, 4)!.Value, 3);

        // The folders beside the cores are not cores, and the count of them is as it was (DeviceContext.Cores).
        Directory.CreateDirectory(Path.Combine(_cpus, "cpufreq"));
        Directory.CreateDirectory(Path.Combine(_cpus, "cpuidle"));
        Assert.Equal(0.798, DeviceContext.SpeedAllowed(_cpus, 4)!.Value, 3);
        Assert.Equal((4, 0), DeviceContext.Cores(_cpus, 8));
    }

    [Fact]
    public void On_a_phone_it_is_the_fast_cores_the_brain_runs_on_that_count()
    {
        // The P30's Kirin 710: four slow cores and four fast, the fast held to half. A brain on three threads runs on the fast.
        Cores(0, 4, 1_709_000, 1_709_000);
        Cores(4, 4, 2_189_000, 1_094_500);
        Assert.Equal(0.5, DeviceContext.SpeedAllowed(_cpus, 3)!.Value, 6);

        // Asked of every core, the slow ones' full speed counts too.
        Assert.Equal((4 * 1709.0 + 4 * 1094.5) / (4 * 1709.0 + 4 * 2189.0), DeviceContext.SpeedAllowed(_cpus, 0)!.Value, 6);
    }

    [Fact]
    public void A_kernel_that_does_not_say_is_not_taken_for_full_speed()
    {
        Assert.Null(DeviceContext.SpeedAllowed(Path.Combine(_cpus, "nothing-here"), 4));   // a PC: no such tree
        Assert.Null(DeviceContext.SpeedAllowed(_cpus, 4));                                  // a tree with no cores in it

        Core(0, "1708800", "");            // a file with nothing in it
        Core(1, "1708800", "unknown");     // or not a number
        Core(2, "0", "0");
        Assert.Null(DeviceContext.SpeedAllowed(_cpus, 4));

        // One core that says is enough, and a ceiling above the top is the top.
        Core(3, "1000000", "1200000");
        Assert.Equal(1.0, DeviceContext.SpeedAllowed(_cpus, 4));
    }

    [Fact]
    public void A_cost_is_told_at_the_speed_allowed_when_it_is_asked_for()
    {
        var cool = new TokenCost(TimeSpan.FromMilliseconds(2610), 1);
        Assert.Equal(2610, cool.At(1).TotalMilliseconds, 3);
        Assert.Equal(3272, cool.At(1363.2 / 1708.8).TotalMilliseconds, 0);   // StarDust wrote one in 3252 ms

        // Measured hot, it is quicker once the device has cooled.
        Assert.Equal(2610, new TokenCost(TimeSpan.FromMilliseconds(3262.5), 0.8).At(1).TotalMilliseconds, 3);

        // Where either speed is not known it is as it was measured: never a guess.
        Assert.Equal(2610, cool.At(null).TotalMilliseconds, 3);
        Assert.Equal(2610, new TokenCost(TimeSpan.FromMilliseconds(2610), null).At(0.5).TotalMilliseconds, 3);
        Assert.Equal(2610, cool.At(0).TotalMilliseconds, 3);
    }

    [Fact]
    public void A_speed_remembered_is_taken_for_full_speed_and_a_stretch_is_between_its_ends()
    {
        Assert.Equal(4000, TokenCost.Remembered(TimeSpan.FromMilliseconds(3200), 0.8)!.Value.TotalMilliseconds, 3);
        Assert.Equal(3200, TokenCost.Remembered(TimeSpan.FromMilliseconds(3200), null)!.Value.TotalMilliseconds, 3);
        Assert.Null(TokenCost.Remembered(null, 0.8));
        Assert.Null(TokenCost.Remembered(TimeSpan.Zero, 0.8));

        Assert.Equal(0.9, TokenCost.Between(1, 0.8)!.Value, 6);
        Assert.Equal(0.8, TokenCost.Between(null, 0.8));
        Assert.Equal(1.0, TokenCost.Between(1, null));
        Assert.Null(TokenCost.Between(null, null));
    }
}
