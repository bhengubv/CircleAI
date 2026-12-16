// LayerReadAheadTests.cs
//
// The layers asked of the flash ahead of the one computing (LayerReadAhead), against a recording of the asks in the OS's
// place: where each layer lies in the file, which layers are asked when and in what pieces, each once a pass, again after
// a pause, never a skipped one, none the pass has already left, and nothing more once the OS refuses one. And a model that
// reads ahead computes exactly what it computed without, its read-ahead told of every layer it runs.

using System.Collections.Concurrent;
using System.Diagnostics;
using CircleAI.Inference.Managed.Gguf;
using CircleAI.Inference.Managed.Model;
using CircleAI.Inference.Managed.Runtime;
using CircleAI.Inference.Managed.Store;
using Xunit;

namespace CircleAI.Tests;

public sealed class LayerReadAheadTests
{
    private const long Megabyte = 1048576;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    // Layers of `bytes` each, a megabyte apart and off a page boundary: layer il from (il + 1) MB and 100 bytes.
    private static (long Offset, long Length)[][] Places(int layers, long bytes = 300 * 1024) =>
        [.. Enumerable.Range(0, layers).Select(il => new[] { ((il + 1) * Megabyte + 100, bytes) })];

    // The asks the OS would have had, in order: each layer's first piece starts on its megabyte, the rest past it.
    private sealed class Asks
    {
        public ConcurrentQueue<(long Offset, long Length)> All { get; } = new();

        public int Advise(long offset, long length)
        {
            All.Enqueue((offset, length));
            return 0;
        }

        // The layers asked for, in the order they were asked.
        public int[] Layers() => [.. All.Where(a => a.Offset % Megabyte == 0).Select(a => (int)(a.Offset / Megabyte) - 1)];
    }

    // A clock that moves only when told.
    private sealed class Clock
    {
        public long Now { get; set; }

        public void Pass(TimeSpan time) => Now += (long)(time.TotalSeconds * Stopwatch.Frequency);
    }

    // Each layer computed in turn, waiting for the asks each time, so the order of the asks is the order of the layers.
    private static void Run(LayerReadAhead ahead, Clock clock, IEnumerable<int> layers, bool[]? skip = null)
    {
        foreach (var il in layers)
        {
            clock.Pass(TimeSpan.FromMilliseconds(10));
            ahead.Computing(il, skip);
            Assert.True(ahead.WaitIdle(Patience), $"the asks for layer {il} did not finish");
        }
    }

    [Fact]
    public void A_layer_is_its_own_tensors_and_the_MTP_heads_block_is_none()
    {
        GgufBuilder.Read(SyntheticQwen35.Build(GgmlType.PTQ1_0, layers: 4, mtp: true), file =>
        {
            var spans = LayerReadAhead.SpansOf(file, 4);
            Assert.Equal(4, spans.Length);
            for (var il = 0; il < 4; il++)
            {
                // The builder lays a layer's tensors out one after another, so they are one run.
                var span = Assert.Single(spans[il]);
                var own = file.Tensors.Where(t => t.Name.StartsWith($"blk.{il}.", StringComparison.Ordinal)).ToList();
                Assert.NotEmpty(own);
                Assert.Equal(own.Min(t => t.Offset), span.Offset);
                Assert.Equal(own.Max(t => t.Offset + t.ByteCount), span.Offset + span.Length);
                foreach (var other in file.Tensors.Except(own))
                    Assert.True(other.Offset + other.ByteCount <= span.Offset || other.Offset >= span.Offset + span.Length,
                        $"{other.Name} lies inside layer {il}'s run");
            }
            Assert.Contains(file.Tensors, t => t.Name.StartsWith("blk.4.", StringComparison.Ordinal)); // the head is there, and in no layer
        });
    }

    [Fact]
    public void Asks_for_the_layer_computing_and_the_two_after_it_in_whole_pages_no_more_than_the_kernel_reads_at_once()
    {
        var asks = new Asks();
        var places = Places(5);
        using var ahead = new LayerReadAhead(places, asks.Advise);

        ahead.Computing(0, null);
        Assert.True(ahead.WaitIdle(Patience));

        Assert.Equal([0, 1, 2], asks.Layers());
        var page = Environment.SystemPageSize;
        foreach (var il in new[] { 0, 1, 2 })
        {
            var (offset, length) = places[il][0];
            var pieces = asks.All.Where(a => a.Offset / Megabyte - 1 == il).ToList();
            Assert.Equal(offset / page * page, pieces[0].Offset);
            Assert.Equal(offset + length, pieces[^1].Offset + pieces[^1].Length);
            for (var i = 0; i < pieces.Count; i++)
            {
                Assert.Equal(0, pieces[i].Offset % page);
                Assert.InRange(pieces[i].Length, 1, LayerReadAhead.PieceBytes);
                if (i > 0) Assert.Equal(pieces[i - 1].Offset + pieces[i - 1].Length, pieces[i].Offset);
            }
        }
        var counts = ahead.TakeCounts();
        Assert.Equal(3, counts.Layers);
        Assert.Equal(asks.All.Count, counts.Asks);
        Assert.Equal(asks.All.Sum(a => a.Length), counts.Bytes);
        Assert.Equal(0, ahead.TakeCounts().Layers); // the count starts again
    }

    [Fact]
    public void Asks_for_each_layer_once_a_pass_the_next_passes_first_layers_while_this_one_ends()
    {
        var asks = new Asks();
        var clock = new Clock();
        using var ahead = new LayerReadAhead(Places(4), asks.Advise, () => clock.Now);

        Run(ahead, clock, [0, 1, 2, 3]);
        Assert.Equal([0, 1, 2, 3, 0, 1], asks.Layers());

        Run(ahead, clock, [0, 1, 2, 3]);
        Assert.Equal([0, 1, 2, 3, 0, 1, 2, 3, 0, 1], asks.Layers());
    }

    [Fact]
    public void A_pass_after_a_pause_asks_again_for_what_was_asked_before_it()
    {
        var asks = new Asks();
        var clock = new Clock();
        using var ahead = new LayerReadAhead(Places(4), asks.Advise, () => clock.Now);

        Run(ahead, clock, [0, 1, 2, 3]);
        Assert.Equal([0, 1, 2, 3, 0, 1], asks.Layers());

        // Layers 0 and 1 were asked for this pass before the pause, and may have left RAM since: asked again.
        clock.Pass(LayerReadAhead.Pause * 5);
        Run(ahead, clock, [0, 1]);
        Assert.Equal([0, 1, 2, 3, 0, 1, 0, 1, 2, 3], asks.Layers());
    }

    [Fact]
    public void Never_asks_for_a_layer_the_pass_skips()
    {
        var asks = new Asks();
        var clock = new Clock();
        using var ahead = new LayerReadAhead(Places(6), asks.Advise, () => clock.Now);
        bool[] skip = [false, true, true, false, false, true];

        Run(ahead, clock, [0, 3, 4], skip);

        Assert.Equal([0, 3, 4, 0, 3], asks.Layers());
    }

    [Fact]
    public void Passes_over_a_layer_the_pass_has_already_left()
    {
        var asks = new Asks();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var first = 1;
        int Advise(long offset, long length)
        {
            if (Interlocked.Exchange(ref first, 0) == 1)
            {
                entered.Set();
                release.Wait(Patience); // the read-ahead's own thread: what it found is asserted after
            }
            return asks.Advise(offset, length);
        }
        using var ahead = new LayerReadAhead(Places(6), Advise);

        // Layer 0's asks hold the thread while the pass runs on to layer 4: layers 1, 2 and 3 are behind it by then.
        ahead.Computing(0, null);
        Assert.True(entered.Wait(Patience));
        foreach (var il in new[] { 1, 2, 3, 4 }) ahead.Computing(il, null);
        release.Set();
        Assert.True(ahead.WaitIdle(Patience));

        Assert.Equal([0, 4, 5, 0], asks.Layers());
        Assert.Equal(3, ahead.TakeCounts().PassedOver);
    }

    [Fact]
    public void Asks_nothing_more_once_the_OS_refuses_an_ask()
    {
        var asked = 0;
        using var ahead = new LayerReadAhead(Places(4), (_, _) =>
        {
            Interlocked.Increment(ref asked);
            return 22; // EINVAL
        });

        ahead.Computing(0, null);
        Assert.True(ahead.WaitIdle(Patience));
        Assert.Equal(22, ahead.Failure);
        Assert.Equal(1, Volatile.Read(ref asked));

        ahead.Computing(1, null);
        Assert.True(ahead.WaitIdle(Patience));
        Assert.Equal(1, Volatile.Read(ref asked));
    }

    [Fact]
    public void Off_Linux_there_is_no_read_ahead_to_make()
    {
        GgufBuilder.Read(SyntheticQwen35.Build(GgmlType.PTQ1_0), file =>
        {
            using var ahead = LayerReadAhead.For(file, SyntheticQwen35.Layers);
            Assert.Equal(FlashFile.Linux && LayerReadAhead.Enabled, ahead is not null);
        });
    }

    [Fact]
    public void A_model_that_reads_ahead_computes_what_it_computed_without_and_asks_for_every_layer()
    {
        const int layers = 4;
        GgufBuilder.Read(SyntheticQwen35.Build(GgmlType.PTQ1_0, layers: layers), file =>
        {
            using var pool = new WorkerPool(2);
            var plain = LanguageModel.Load(file, pool, headFromStore: false, pairedOverride: false);
            var reading = LanguageModel.Load(file, pool, headFromStore: false, pairedOverride: false);
            var spans = LayerReadAhead.SpansOf(file, layers);
            var asked = new ConcurrentQueue<long>();
            using var ahead = new LayerReadAhead(spans, (offset, _) =>
            {
                asked.Enqueue(offset);
                return 0;
            });
            reading.ReadAhead = ahead;

            // A token's layers run in microseconds here, faster than any thread asks: each one waits for the asks it
            // made, so a pass of single tokens asks for every layer, as a phone's layers - a tenth of a second each - do.
            reading.LayerOutput = (_, _) => Assert.True(ahead.WaitIdle(Patience));

            int[] tokens = [3, 1, 4, 1, 5, 9, 2, 6];
            var a = plain.NewState(16);
            var b = reading.NewState(16);
            plain.ForwardBatch(tokens.AsSpan(0, 4), a, new float[]?[4]);
            reading.ForwardBatch(tokens.AsSpan(0, 4), b, new float[]?[4]);
            var expected = new float[plain.Config.Vocabulary];
            var actual = new float[reading.Config.Vocabulary];
            for (var i = 4; i < tokens.Length; i++)
            {
                plain.Forward(tokens[i], a, expected);
                reading.Forward(tokens[i], b, actual);
                Assert.Equal(expected, actual);
            }

            Assert.True(ahead.WaitIdle(Patience));
            var page = Environment.SystemPageSize;
            for (var il = 0; il < layers; il++)
            {
                var start = spans[il][0].Offset / page * page;
                Assert.Contains(start, asked);
            }
        });
    }
}
