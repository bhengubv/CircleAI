// HousekeepingSweepTests.cs
//
// The half of housekeeping that deletes bytes rather than rows.
//
// THE CASE THESE COME FROM. A 21.2 GB model was offered on an unmeasured mmap
// claim, fetched to 2.9 GB, and then refused by the corrected fit rule. Nothing on
// the device would ever load it again, and nothing would ever remove it either: the
// reclaim policy reasons about INSTALLED models and a half-fetched bundle was never
// installed, while the storage census counts downloaded models as precious.
//
// THE DANGEROUS CASE IS THE ONE THAT MUST PASS. This runs at start-up, and a
// download in flight is a .tmp being written to that second. A sweep that cannot
// tell those apart would end a fetch somebody is watching a progress bar for, which
// is far worse than the disk it reclaims.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CircleAI.Inference;
using CircleAI.Inference.Managed.Store;
using Xunit;

namespace CircleAI.Tests;

public class HousekeepingSweepTests : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "circleai-sweep-" + Guid.NewGuid().ToString("N"));

    public HousekeepingSweepTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
        GC.SuppressFinalize(this);
    }

    private string Leftover(string name, long bytes, TimeSpan age)
    {
        var model = Path.Combine(_dir, "Qwen3.6-35B-A3B-MNN");
        Directory.CreateDirectory(model);
        var path = Path.Combine(model, name);
        File.WriteAllBytes(path, new byte[bytes]);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow - age);
        return path;
    }

    private string Orphan(string folder, TimeSpan age, params (string Name, long Bytes)[] files)
    {
        var dir = Path.Combine(_dir, folder);
        Directory.CreateDirectory(dir);
        foreach (var (name, bytes) in files)
        {
            var path = Path.Combine(dir, name);
            File.WriteAllBytes(path, new byte[bytes]);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow - age);
        }
        Directory.SetLastWriteTimeUtc(dir, DateTime.UtcNow - age);
        return dir;
    }

    [Fact]
    public void An_abandoned_download_is_swept()
    {
        var stale = Leftover("llm.mnn.weight.tmp", 4096, TimeSpan.FromHours(6));

        var freed = CatalogueHousekeeping.SweepAbandoned(_dir, TimeSpan.FromHours(1));

        Assert.Equal(4096, freed);
        Assert.False(File.Exists(stale));
    }

    [Fact]
    public void A_download_still_in_flight_is_left_alone()
    {
        // THE ONE THAT MATTERS. Written seconds ago, which is what an active fetch
        // looks like: the sweep runs at start-up and must not kill it.
        var live = Leftover("llm.mnn.weight.tmp", 4096, TimeSpan.FromSeconds(5));

        var freed = CatalogueHousekeeping.SweepAbandoned(_dir, TimeSpan.FromHours(1));

        Assert.Equal(0, freed);
        Assert.True(File.Exists(live));
    }

    [Fact]
    public void A_finished_model_file_is_never_touched()
    {
        // Only .tmp is leftovers. The bundle itself is the thing somebody waited for.
        var model = Path.Combine(_dir, "Qwen3.5-2B-MNN");
        Directory.CreateDirectory(model);
        var weight = Path.Combine(model, "llm.mnn.weight");
        File.WriteAllBytes(weight, new byte[2048]);
        File.SetLastWriteTimeUtc(weight, DateTime.UtcNow - TimeSpan.FromDays(30));

        Assert.Equal(0, CatalogueHousekeeping.SweepAbandoned(_dir, TimeSpan.FromHours(1)));
        Assert.True(File.Exists(weight));
    }

    [Fact]
    public void A_store_that_is_not_there_is_not_an_error()
    {
        // Runs on first launch, before anything has been downloaded.
        Assert.Equal(0, CatalogueHousekeeping.SweepAbandoned(
            Path.Combine(_dir, "nope"), TimeSpan.FromHours(1)));
        Assert.Equal(0, CatalogueHousekeeping.SweepEmptyFolders(
            Path.Combine(_dir, "nope"), TimeSpan.FromHours(1)));
    }

    [Fact]
    public void An_empty_model_folder_a_stopped_download_left_is_removed_and_nothing_else_is()
    {
        // OPEN-GAPS E29: the P30's store held an empty Ternary-Bonsai-2-2B for a download that
        // stopped before its first byte, and the soak's engine check took it for the model.
        var empty = Path.Combine(_dir, "Ternary-Bonsai-2-2B");
        Directory.CreateDirectory(empty);
        Directory.SetLastWriteTimeUtc(empty, DateTime.UtcNow - TimeSpan.FromHours(6));

        // A download starting this minute: its folder is empty too, and new.
        var starting = Path.Combine(_dir, "Ternary-Bonsai-2-4B");
        Directory.CreateDirectory(starting);

        // A resumable partial, and an installed model: never empty, never touched.
        var partial = Leftover("llm.mnn.weight.tmp", 4096, TimeSpan.FromDays(2));
        var installed = Path.Combine(_dir, "Qwen3.5-0.8B-MNN");
        Directory.CreateDirectory(installed);
        File.WriteAllBytes(Path.Combine(installed, "llm.mnn"), new byte[16]);
        Directory.SetLastWriteTimeUtc(installed, DateTime.UtcNow - TimeSpan.FromDays(30));

        Assert.Equal(1, CatalogueHousekeeping.SweepEmptyFolders(_dir, TimeSpan.FromHours(1)));
        Assert.False(Directory.Exists(empty));
        Assert.True(Directory.Exists(starting));
        Assert.True(File.Exists(partial));
        Assert.True(File.Exists(Path.Combine(installed, "llm.mnn")));
    }

    [Fact]
    public void A_resumable_download_is_not_litter_however_long_it_has_sat()
    {
        // THE 8.6 GB. Measured on a Circle OS device, 2026-10-04: an eight-socket
        // fetch of a 21.3 GB weight file stopped, this sweep deleted the .tmp an
        // hour later because idle looked like abandoned, and the next attempt
        // started the 21.3 GB from zero. Then stopped. Then got swept. For three
        // days, with a 2 B model answering in its place.
        //
        // A marker beside the file is the owner's progress, not rubbish: they chose
        // this model with its size written next to it, and re-fetching bytes already
        // paid for is the worse outcome - the same judgement the reclaim policy
        // already makes about an installed model that stopped fitting.
        var stale = Leftover("llm.mnn.weight.tmp", 4096, TimeSpan.FromDays(3));
        var marker = stale + ".parts";
        File.WriteAllLines(marker, ["0,2048,2047", "2048,2048,4095"]);

        var freed = CatalogueHousekeeping.SweepAbandoned(_dir, TimeSpan.FromHours(1));

        Assert.Equal(0, freed);
        Assert.True(File.Exists(stale), "deleted a download that could have been resumed");
        Assert.True(File.Exists(marker));
    }

    [Fact]
    public void A_sweep_never_leaves_a_marker_without_its_bytes()
    {
        // The invariant, from both ends: what gets swept has no marker to begin
        // with, and what has a marker does not get swept. Either way the pair
        // "marker, no file" must not exist when this returns.
        Leftover("llm.mnn.weight.tmp", 4096, TimeSpan.FromHours(6));              // no marker
        var keep = Leftover("embeddings_bf16.bin.tmp", 2048, TimeSpan.FromDays(3)); // marker
        File.WriteAllText(keep + ".parts", "0,1024,2047\n");

        CatalogueHousekeeping.SweepAbandoned(_dir, TimeSpan.FromHours(1));

        foreach (var marker in Directory.EnumerateFiles(_dir, "*.parts", SearchOption.AllDirectories))
            Assert.True(File.Exists(marker[..^".parts".Length]),
                "left a resume marker for bytes that are gone: " + marker);
    }

    [Fact]
    public void A_marker_left_behind_by_the_old_sweep_is_cleared()
    {
        // Every device that ran the old sweep is carrying one of these: 278 bytes
        // describing bytes that no longer exist. It does not heal itself, and the
        // next resume that trusts it writes into a hole.
        var model = Path.Combine(_dir, "Qwen3.6-35B-A3B-MNN");
        Directory.CreateDirectory(model);
        var orphan = Path.Combine(model, "llm.mnn.weight.tmp.parts");
        File.WriteAllText(orphan, "1304821760,1656591935,3809989682\n");

        var freed = CatalogueHousekeeping.SweepAbandoned(_dir, TimeSpan.FromHours(1));

        Assert.False(File.Exists(orphan), "left a resume marker for bytes that are gone");
        Assert.True(freed > 0);
    }

    [Fact]
    public void An_incomplete_orphan_folder_nothing_is_finishing_is_swept()
    {
        // OPEN-GAPS F4: a few finished files, no .tmp, not the whole model, nothing resuming it.
        // The engine looked there first and answered NotInstalled while the real brain sat elsewhere.
        var orphan = Orphan("Ternary-Bonsai-2-2B", TimeSpan.FromHours(6),
            ("tokenizer.json", 512), ("config.json", 256));

        var freed = CatalogueHousekeeping.SweepIncompleteOrphans(
            _dir, TimeSpan.FromHours(1), keepModel: _ => false);

        Assert.Equal(768, freed);
        Assert.False(Directory.Exists(orphan));
    }

    [Fact]
    public void A_complete_model_is_never_swept_as_an_orphan()
    {
        // keepModel is the one owner of "is it here" (ModelPresent). It says keep; the bytes stay.
        var model = Orphan("Qwen3.5-0.8B-MNN", TimeSpan.FromDays(30),
            ("llm.mnn.weight", 4096), ("config.json", 256));

        var freed = CatalogueHousekeeping.SweepIncompleteOrphans(
            _dir, TimeSpan.FromHours(1), keepModel: name => name == "Qwen3.5-0.8B-MNN");

        Assert.Equal(0, freed);
        Assert.True(Directory.Exists(model));
    }

    [Fact]
    public void An_incomplete_folder_with_a_resumable_partial_is_left_alone()
    {
        // THE 8.6 GB LESSON, AGAIN. A paused multi-file download: a finished file beside the
        // in-progress .tmp and its sidecar, all old enough that only the guard — not the clock —
        // saves it. Incomplete per keepModel, and still not an orphan.
        var dir = Orphan("Ternary-Bonsai-2-4B", TimeSpan.FromDays(2), ("mmproj.gguf", 1024));
        var tmp = Path.Combine(dir, "model.gguf.tmp");
        File.WriteAllBytes(tmp, new byte[2048]);
        File.SetLastWriteTimeUtc(tmp, DateTime.UtcNow - TimeSpan.FromDays(2));
        File.WriteAllText(DownloadSidecar.For(tmp), "0,1024,2047\n");
        File.SetLastWriteTimeUtc(DownloadSidecar.For(tmp), DateTime.UtcNow - TimeSpan.FromDays(2));

        var freed = CatalogueHousekeeping.SweepIncompleteOrphans(
            _dir, TimeSpan.FromHours(1), keepModel: _ => false);

        Assert.Equal(0, freed);
        Assert.True(Directory.Exists(dir), "deleted a download that could have been resumed");
    }

    [Fact]
    public void A_folder_written_to_this_minute_is_left_alone()
    {
        // An install renaming its parts into place: incomplete right now, but not an orphan.
        var dir = Orphan("Ternary-Bonsai-2-2B", TimeSpan.FromSeconds(5), ("config.json", 256));

        var freed = CatalogueHousekeeping.SweepIncompleteOrphans(
            _dir, TimeSpan.FromHours(1), keepModel: _ => false);

        Assert.Equal(0, freed);
        Assert.True(Directory.Exists(dir));
    }

    [Fact]
    public void An_unknown_folder_the_store_should_not_judge_is_kept()
    {
        // keepModel returns true for a name the registry does not know: a folder nothing
        // catalogues — a sideloaded model, say — is not this rule's to delete.
        var dir = Orphan("something-sideloaded", TimeSpan.FromDays(5), ("weights.bin", 4096));

        var freed = CatalogueHousekeeping.SweepIncompleteOrphans(
            _dir, TimeSpan.FromHours(1), keepModel: name => name == "something-sideloaded");

        Assert.Equal(0, freed);
        Assert.True(Directory.Exists(dir));
    }

    [Fact]
    public void An_empty_folder_is_left_to_the_other_sweep()
    {
        // Empty is SweepEmptyFolders' job; this sweep is about the bytes a folder DOES hold.
        var empty = Path.Combine(_dir, "Ternary-Bonsai-2-2B");
        Directory.CreateDirectory(empty);
        Directory.SetLastWriteTimeUtc(empty, DateTime.UtcNow - TimeSpan.FromHours(6));

        var freed = CatalogueHousekeeping.SweepIncompleteOrphans(
            _dir, TimeSpan.FromHours(1), keepModel: _ => false);

        Assert.Equal(0, freed);
        Assert.True(Directory.Exists(empty));
    }

    // ── the brain's working files ────────────────────────────────────────────
    //
    // THE CASE THESE COME FROM (the owner, 2026-12-22: "housekeeping should be doing its job - the full phone means it has
    // been failing"). The P30 stood at 99% full; 5.1 GB of its 22.4 GB was the engine's working files - the stores, the
    // index, copies a load began - in a folder every tidy walks around since 2026-12-12, and a model's stores went only with
    // the model. The engine's own lines named 724 MB of it; nothing named the rest.

    private const string TwoB = "Ternary-Bonsai-2-2B-PTQ1_0.gguf";
    private const string NineB = "Ternary-Bonsai-2-9B-PTQ1_0.gguf";
    private const string TwentySevenB = "Ternary-Bonsai-2-27B-PTQ1_0.gguf";

    private static readonly DateTime Now = new(2026, 12, 22, 4, 0, 0, DateTimeKind.Utc);

    private static WorkingFile Working(string name, long bytes = 1000, TimeSpan? age = null)
        => new(name, bytes, Now - (age ?? TimeSpan.FromDays(3)));

    [Theory]
    [InlineData(TwoB + ".head", TwoB)]
    [InlineData(TwoB + ".ffn", TwoB)]
    [InlineData(TwentySevenB + ".ffn.partial", TwentySevenB)]
    [InlineData(NineB + ".ffn-fired", NineB)]
    [InlineData("model.GGUF.head", "model.GGUF")]
    [InlineData("flash-profile.txt", null)]
    [InlineData(".gguf.head", null)]
    [InlineData("notes.gguf", null)]
    [InlineData("", null)]
    public void A_working_file_names_the_model_it_was_made_of(string name, string? model)
        => Assert.Equal(model, CatalogueHousekeeping.ModelFileOf(name));

    [Fact]
    public void What_was_made_of_a_model_no_brain_runs_goes_and_the_record_of_its_index_stays()
    {
        var record = IndexingQueue.RecordName(NineB);
        var files = new[]
        {
            Working(NineB + ".head", 275_000_000),
            Working(NineB + ".ffn", 1_296_000_000),
            Working(NineB + ".ffn-fired", 4_000),
            Working(record, 300),
        };

        var plan = CatalogueHousekeeping.PlanWorkingFiles(files, model => model == TwoB, Now, TimeSpan.FromHours(1));

        Assert.Equal(new[] { NineB + ".head", NineB + ".ffn", NineB + ".ffn-fired" }, plan.Select(p => p.Name));
        Assert.Equal(1_571_004_000, plan.Sum(p => p.Bytes));
        Assert.DoesNotContain(plan, p => p.Name == record);
        Assert.All(plan, p => Assert.Contains("no brain here runs", p.Reason, StringComparison.Ordinal));
    }

    [Fact]
    public void A_brain_in_use_keeps_its_working_files()
    {
        // The P30's floor: the 2B's head and feed-forward, read every turn.
        var files = new[] { Working(TwoB + ".head", 138_000_000), Working(TwoB + ".ffn", 243_000_000) };

        Assert.Empty(CatalogueHousekeeping.PlanWorkingFiles(files, model => model == TwoB, Now, TimeSpan.FromHours(1)));
    }

    [Fact]
    public void A_copy_a_load_began_and_stopped_writing_goes_even_for_a_brain_in_use()
    {
        // The watchdog ends a load mid-write and the clean-up beside the write never runs: a .partial nothing writes to.
        var files = new[]
        {
            Working(TwentySevenB + ".head", 343_000_000),
            Working(TwentySevenB + ".ffn.partial", 4_400_000_000, TimeSpan.FromHours(30)),
            Working(TwentySevenB + ".head.partial", 100_000_000, TimeSpan.FromHours(2)),
        };

        var plan = CatalogueHousekeeping.PlanWorkingFiles(files, model => model == TwentySevenB, Now, TimeSpan.FromHours(1));

        Assert.Equal(new[] { TwentySevenB + ".ffn.partial", TwentySevenB + ".head.partial" }, plan.Select(p => p.Name));
        Assert.All(plan, p => Assert.Contains("stopped writing", p.Reason, StringComparison.Ordinal));
    }

    [Fact]
    public void A_copy_being_written_now_stays()
    {
        var files = new[] { Working(TwentySevenB + ".ffn.partial", 2_000_000_000, TimeSpan.FromMinutes(2)) };

        Assert.Empty(CatalogueHousekeeping.PlanWorkingFiles(files, model => model == TwentySevenB, Now, TimeSpan.FromHours(1)));
    }

    [Fact]
    public void An_index_piece_the_indexing_carries_on_from_is_never_swept_for_a_brain_in_use()
    {
        // THE 8.6 GB LESSON, IN THE ENGINE'S FOLDER. The indexing opens its core's .partial to go on, the way a download goes
        // on from its .tmp: idle is what a paused index looks like, not a cut-off copy.
        var files = new[] { Working(NineB + ".core.partial", 3_000_000_000, TimeSpan.FromDays(5)) };

        Assert.Empty(CatalogueHousekeeping.PlanWorkingFiles(files, model => model == NineB, Now, TimeSpan.FromHours(1)));
    }

    [Fact]
    public void The_device_s_own_files_are_never_swept()
    {
        // The flash's measured speeds and the kernels' are made of no model: nothing removes them.
        var files = new[] { Working("flash.profile"), Working("kernels.txt"), Working("ffn-surface") };

        Assert.Empty(CatalogueHousekeeping.PlanWorkingFiles(files, _ => false, Now, TimeSpan.FromHours(1)));
    }

    [Fact]
    public void A_reading_of_what_is_in_use_that_fails_keeps_the_files()
    {
        var files = new[] { Working(TwoB + ".head"), Working(TwoB + ".ffn.partial", age: TimeSpan.FromDays(2)) };

        var plan = CatalogueHousekeeping.PlanWorkingFiles(files, _ => throw new IOException("catalogue busy"), Now, TimeSpan.FromHours(1));

        // In use, so the head stays; the cut-off copy still goes - it is begun again from nothing either way.
        Assert.Equal(new[] { TwoB + ".ffn.partial" }, plan.Select(p => p.Name));
    }

    [Fact]
    public void The_sweep_removes_what_serves_nobody_and_says_what_the_brain_s_folders_held()
    {
        var store = Path.Combine(_dir, "store");
        var primed = Path.Combine(_dir, "primed");
        Directory.CreateDirectory(store);
        Directory.CreateDirectory(primed);

        string Put(string folder, string name, int bytes, TimeSpan age)
        {
            var path = Path.Combine(folder, name);
            File.WriteAllBytes(path, new byte[bytes]);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow - age);
            return path;
        }

        var keptHead = Put(store, TwoB + ".head", 4096, TimeSpan.FromDays(3));
        var goneHead = Put(store, NineB + ".head", 2048, TimeSpan.FromDays(3));
        var record = Put(store, IndexingQueue.RecordName(NineB), 64, TimeSpan.FromDays(3));
        var cutOff = Put(store, TwoB + ".ffn.partial", 1024, TimeSpan.FromHours(5));
        var device = Put(store, "flash.profile", 128, TimeSpan.FromDays(30));
        var start = Put(primed, "0123456789abcdef.primed", 512, TimeSpan.FromDays(1));
        var said = new List<string>();

        var freed = CatalogueHousekeeping.SweepWorkingFiles(store, model => model == TwoB, TimeSpan.FromHours(1), said.Add, [primed]);

        Assert.Equal(2048 + 1024, freed);
        Assert.False(File.Exists(goneHead));
        Assert.False(File.Exists(cutOff));
        Assert.True(File.Exists(keptHead));
        Assert.True(File.Exists(record));
        Assert.True(File.Exists(device));
        Assert.True(File.Exists(start), "a primed start is the engine's to let go, never this sweep's");

        // SAID EVERY TIME: what each model's files hold, each file that went and why, and the total.
        Assert.Contains(said, s => s.StartsWith($"working files of {TwoB}:", StringComparison.Ordinal));
        Assert.Contains(said, s => s.StartsWith($"removed {NineB}.head", StringComparison.Ordinal));
        Assert.Contains(said, s => s.StartsWith("working files in primed:", StringComparison.Ordinal));
        Assert.Contains(said, s => s.StartsWith("the brain's working files held", StringComparison.Ordinal) && s.Contains("2 to remove", StringComparison.Ordinal));
    }

    [Fact]
    public void A_sweep_of_working_files_that_are_not_there_is_not_an_error()
    {
        var said = new List<string>();
        Assert.Equal(0, CatalogueHousekeeping.SweepWorkingFiles(Path.Combine(_dir, "nope"), _ => false, TimeSpan.FromHours(1), said.Add));
        Assert.Equal(0, CatalogueHousekeeping.SweepWorkingFiles(null, _ => false, TimeSpan.FromHours(1), said.Add));
        Assert.Contains(said, s => s.StartsWith("the brain's working files held 0 MB", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(1_800_000_000L, 108_000_000_000L, true)]    // the P30: 1.8 GB free of 108, a tenth is 10.8
    [InlineData(11_000_000_000L, 108_000_000_000L, false)]
    [InlineData(1_800_000_000L, 0L, false)]                 // the total unknown: not hurried on a guess
    [InlineData(0L, 108_000_000_000L, false)]               // the free space unknown
    public void A_phone_below_a_tenth_free_is_short_of_space(long free, long total, bool shortOfSpace)
        => Assert.Equal(shortOfSpace, CatalogueHousekeeping.ShortOfSpace(free, total));
}
