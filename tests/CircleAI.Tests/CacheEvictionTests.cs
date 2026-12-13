// CacheEvictionTests.cs
//
// The pure policy behind the self-managing cache: what ages out, what the cap
// evicts, and - the load-bearing one - that it only ever drops what it is handed.
// The device side only ever hands it AppPaths.Cache, so the person's memory is
// out of reach by construction; here we prove the arithmetic that reach relies on.
//
// No phone, no disk, no clock of its own: (bytes, time) in, a plan out.
//
// THE WALK IS THE EXCEPTION (2026-12-12). Which files a tidy is offered is decided
// by a read of the disk, and that read is where the P30 lost its brain: it went into
// every folder of the cache, the engine's stores among them. Its tests lay a folder
// out in this machine's temp folder, as the phone's cache was, and remove it after.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CircleAI.Assistant;
using Xunit;
using ManagedChatGenerator = CircleAI.Inference.Managed.ManagedChatGenerator;

namespace CircleAI.Tests;

public class CacheEvictionTests
{
    private static readonly DateTime Now = new(2026, 9, 14, 12, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Keep30 = TimeSpan.FromDays(30);
    private static readonly TimeSpan Forever = TimeSpan.MaxValue;
    private const long NoCap = 0;

    /// <summary>A cache file <paramref name="ageDays"/> old, by last-use.</summary>
    private static CacheFile F(string path, long bytes, double ageDays)
        => new(path, bytes, Now - TimeSpan.FromDays(ageDays));

    [Fact]
    public void Empty_cache_is_a_no_op()
    {
        var plan = CacheEviction.Plan([], NoCap, Keep30, Now);
        Assert.Empty(plan.Delete);
        Assert.Equal(0, plan.FreedBytes);
        Assert.Equal("", plan.Reason);
    }

    [Fact]
    public void Fresh_files_with_no_cap_are_all_kept()
    {
        var files = new[] { F("a", 10, 1), F("b", 20, 5) };
        var plan = CacheEviction.Plan(files, NoCap, Keep30, Now);
        Assert.Empty(plan.Delete);
        Assert.Equal("", plan.Reason);
    }

    [Fact]
    public void Age_drops_only_the_stale_files()
    {
        var files = new[] { F("fresh", 10, 5), F("stale", 20, 40) };
        var plan = CacheEviction.Plan(files, NoCap, Keep30, Now);
        Assert.Equal(new[] { "stale" }, plan.Delete);
        Assert.Equal(20, plan.FreedBytes);
        Assert.Equal("aged out", plan.Reason);
    }

    [Fact]
    public void A_file_exactly_at_the_window_is_kept()
    {
        // > keep, not >=, so a file precisely at the window survives.
        var plan = CacheEviction.Plan(new[] { F("edge", 10, 30) }, NoCap, Keep30, Now);
        Assert.Empty(plan.Delete);
    }

    [Fact]
    public void One_second_past_the_window_ages_out()
    {
        var f = new CacheFile("edge", 10, Now - Keep30 - TimeSpan.FromSeconds(1));
        var plan = CacheEviction.Plan(new[] { f }, NoCap, Keep30, Now);
        Assert.Equal(new[] { "edge" }, plan.Delete);
    }

    [Fact]
    public void Forever_never_ages_anything_out()
    {
        var plan = CacheEviction.Plan(new[] { F("ancient", 10, 3650) }, NoCap, Forever, Now);
        Assert.Empty(plan.Delete);
    }

    [Fact]
    public void Cap_evicts_oldest_first_until_under()
    {
        var files = new[]
        {
            F("new", 30, 1),
            F("mid", 30, 10),
            F("old", 20, 20),
            F("oldest", 20, 40),
        };
        // total 100, cap 60: drop oldest(20)->80, old(20)->60, stop.
        var plan = CacheEviction.Plan(files, 60, Forever, Now);
        Assert.Equal(new[] { "oldest", "old" }, plan.Delete);
        Assert.Equal(40, plan.FreedBytes);
        Assert.Equal("over the cap", plan.Reason);
    }

    [Fact]
    public void Cap_already_satisfied_drops_nothing()
    {
        var files = new[] { F("a", 10, 1), F("b", 20, 2) };
        var plan = CacheEviction.Plan(files, 1000, Forever, Now);
        Assert.Empty(plan.Delete);
    }

    [Fact]
    public void No_cap_never_evicts_for_size()
    {
        var files = new[] { F("big", 10_000_000_000, 1) };
        var plan = CacheEviction.Plan(files, NoCap, Forever, Now);
        Assert.Empty(plan.Delete);
    }

    [Fact]
    public void Age_and_cap_together_report_both()
    {
        var files = new[]
        {
            F("stale", 50, 40),      // aged out
            F("newishBig", 80, 2),
            F("newBig", 80, 1),
        };
        // after age: survivors newishBig(80)+newBig(80)=160, cap 100 ->
        // drop oldest survivor newishBig(80)->80, stop.
        var plan = CacheEviction.Plan(files, 100, Keep30, Now);
        Assert.Contains("stale", plan.Delete);
        Assert.Contains("newishBig", plan.Delete);
        Assert.DoesNotContain("newBig", plan.Delete);
        Assert.Equal("aged out and over the cap", plan.Reason);
    }

    [Fact]
    public void Delete_list_is_oldest_first()
    {
        var files = new[]
        {
            F("mid", 10, 40),
            F("oldest", 10, 100),
            F("newer", 10, 35),
        };
        var plan = CacheEviction.Plan(files, NoCap, Keep30, Now);
        Assert.Equal(new[] { "oldest", "mid", "newer" }, plan.Delete);
    }

    [Fact]
    public void Equal_timestamps_break_ties_by_path()
    {
        var t = Now - TimeSpan.FromDays(40);
        var files = new[]
        {
            new CacheFile("b", 10, t),
            new CacheFile("a", 10, t),
        };
        var plan = CacheEviction.Plan(files, NoCap, Keep30, Now);
        Assert.Equal(new[] { "a", "b" }, plan.Delete);
    }

    [Fact]
    public void A_future_timestamp_is_treated_as_fresh()
    {
        // Clock skew: a file stamped in the future reads as age zero and is kept -
        // the safe way to be wrong.
        var f = new CacheFile("future", 10, Now + TimeSpan.FromDays(5));
        var plan = CacheEviction.Plan(new[] { f }, NoCap, Keep30, Now);
        Assert.Empty(plan.Delete);
    }

    [Fact]
    public void Memory_sized_precious_bytes_are_irrelevant_because_they_are_never_passed()
    {
        // The device side hands this ONLY cache files. To make the invariant
        // explicit: even a huge, ancient entry is dropped without ceremony because
        // it IS cache - nothing here knows or cares about models or memory, which
        // never arrive in this list.
        var files = new[] { F("scratch", 5_000_000_000, 400) };
        var plan = CacheEviction.Plan(files, CacheEviction.MaxCacheDefaultBytes, Keep30, Now);
        Assert.Equal(new[] { "scratch" }, plan.Delete);
    }

    // ── the brain's folders, which no tidy goes into (2026-12-12) ──────────────────

    // A cache folder named, not made: the pure rules never touch the disk.
    private static readonly string Cache = Path.Combine(Path.GetTempPath(), "circleai-kept-cache");
    private static IReadOnlyList<string> Brain => CacheEviction.BrainFolders(Path.Combine(Cache, "CircleAI", "store"))!;

    [Fact]
    public void The_brains_folders_are_the_engines_store_folder_and_the_primed_starts_beside_it()
    {
        var store = ManagedChatGenerator.DefaultStoreDirectory;
        var folders = CacheEviction.BrainFolders(store);

        Assert.NotNull(folders);
        Assert.Equal(2, folders!.Count);
        Assert.Equal(Path.TrimEndingDirectorySeparator(store), folders[0]);

        // The engine's own default for its primed starts, restated - its constructor has no public name
        // for it (CacheEviction.PrimedFolder says so). Moving either default must move this.
        Assert.Equal(Path.Combine(Path.GetTempPath(), "CircleAI", "primed"), folders[1]);
    }

    [Fact]
    public void The_store_the_P30_lost_is_kept()
    {
        // The file every question failed on after "making room" deleted it under the loaded 2B.
        var store = ManagedChatGenerator.DefaultStoreDirectory;
        Assert.True(CacheEviction.Kept(Path.Combine(store, "Ternary-Bonsai-2-2B-PTQ1_0.gguf.ffn"), CacheEviction.BrainFolders(store)));
    }

    [Theory]
    [InlineData("CircleAI/store/Ternary-Bonsai-2-2B-PTQ1_0.gguf.ffn")]
    [InlineData("CircleAI/store/index/layer-07.units")]
    [InlineData("CircleAI/primed/3f2a.primed")]
    [InlineData("CircleAI/primed/3f2a.priming")]
    [InlineData("CircleAI/store")]
    [InlineData("CircleAI/store/")]
    [InlineData("CircleAI/Store/head.store")]   // another case: kept, the safe way to be wrong
    public void Inside_the_brains_folders_is_kept(string relative)
        => Assert.True(CacheEviction.Kept(Path.Combine(Cache, relative), Brain));

    [Theory]
    [InlineData("reply-0001.wav")]
    [InlineData("CircleAI/tts/reply-0002.wav")]
    [InlineData("CircleAI/store-old/head.store")]   // a name that only starts like it
    [InlineData("CircleAI/storeroom/x.bin")]
    [InlineData("CircleAI/primedx/x.bin")]
    [InlineData("CircleAI")]                        // the folder above them is not theirs
    public void Outside_the_brains_folders_is_not_kept(string relative)
        => Assert.False(CacheEviction.Kept(Path.Combine(Cache, relative), Brain));

    [Fact]
    public void Nothing_to_keep_keeps_nothing_and_no_path_is_not_kept()
    {
        Assert.False(CacheEviction.Kept(Path.Combine(Cache, "a.wav"), null));
        Assert.False(CacheEviction.Kept(Path.Combine(Cache, "a.wav"), []));
        Assert.False(CacheEviction.Kept(null, Brain));
        Assert.False(CacheEviction.Kept("", Brain));
    }

    [Fact]
    public void No_store_folder_names_no_brain_folders()
    {
        Assert.Null(CacheEviction.BrainFolders(null));
        Assert.Null(CacheEviction.BrainFolders(" "));
    }

    /// <summary>A cache folder on this machine's disk, laid out like the P30's, removed afterwards.</summary>
    private sealed class CacheTree : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "circleai-cachewalk-" + Guid.NewGuid().ToString("N"));

        public IReadOnlyList<string> Brain => CacheEviction.BrainFolders(Path.Combine(Root, "CircleAI", "store"))!;

        public string Write(string relative, int bytes, double ageDays = 0)
        {
            var path = Path.Combine(Root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, new byte[bytes]);
            var stamp = DateTime.UtcNow - TimeSpan.FromDays(ageDays);
            File.SetLastWriteTimeUtc(path, stamp);
            File.SetLastAccessTimeUtc(path, stamp);
            return path;
        }

        public void Dispose()
        {
            try { Directory.Delete(Root, recursive: true); }
            catch (IOException) { /* left for the temp folder's own tidy */ }
            catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public void The_walk_offers_the_scratch_and_never_the_brains_files()
    {
        using var tree = new CacheTree();
        var reply = tree.Write("reply-0001.wav", 3);
        var spoken = tree.Write(Path.Combine("CircleAI", "tts", "reply-0002.wav"), 5);
        var lookalike = tree.Write(Path.Combine("CircleAI", "store-old", "head.store"), 7);
        tree.Write(Path.Combine("CircleAI", "store", "Ternary-Bonsai-2-2B-PTQ1_0.gguf.ffn"), 11);
        tree.Write(Path.Combine("CircleAI", "store", "index", "layer-07.units"), 13);
        tree.Write(Path.Combine("CircleAI", "primed", "3f2a.primed"), 17);

        var files = CacheEviction.Walk(tree.Root, tree.Brain);

        Assert.Equal(
            new[] { reply, spoken, lookalike }.OrderBy(p => p, StringComparer.Ordinal),
            files.Select(f => f.Path).OrderBy(p => p, StringComparer.Ordinal));
        Assert.Equal(3 + 5 + 7, files.Sum(f => f.Bytes));
    }

    [Fact]
    public void A_cap_over_the_walk_never_reaches_the_brain_however_old_and_big_its_files_are()
    {
        // The store is the oldest and largest file in the folder - the first the cap took before.
        using var tree = new CacheTree();
        var store = tree.Write(Path.Combine("CircleAI", "store", "Ternary-Bonsai-2-2B-PTQ1_0.gguf.ffn"), 4096, ageDays: 400);
        var audio = tree.Write("reply-0001.wav", 10, ageDays: 1);

        var plan = CacheEviction.Plan(CacheEviction.Walk(tree.Root, tree.Brain), maxBytes: 1, Keep30, DateTime.UtcNow);

        Assert.Equal(new[] { audio }, plan.Delete);
        Assert.DoesNotContain(store, plan.Delete);
        Assert.Equal(10, plan.FreedBytes);
    }

    [Fact]
    public void A_walk_that_cannot_name_the_brains_folders_offers_nothing()
    {
        // Rather than everything: a tidy that frees nothing leaves a full cache, one that frees the
        // brain's files leaves a brain that cannot answer.
        using var tree = new CacheTree();
        tree.Write("reply-0001.wav", 3);
        Assert.Empty(CacheEviction.Walk(tree.Root, null));
    }

    [Fact]
    public void A_cache_folder_that_is_not_there_is_an_empty_walk()
        => Assert.Empty(CacheEviction.Walk(Path.Combine(Path.GetTempPath(), "circleai-no-such-" + Guid.NewGuid().ToString("N")), []));
}
