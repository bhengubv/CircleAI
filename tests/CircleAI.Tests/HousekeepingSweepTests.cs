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
using System.IO;
using CircleAI.Inference;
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
}
