// LayerReadAhead.cs
//
// THE NEXT LAYERS ASKED OF THE FLASH WHILE THIS ONE COMPUTES, for a model whose layers are read where they lie in its mapped
// file (LanguageModel.Paired false: the 32-bit kernels on StarDust, any PQ2_0 file). Such a layer comes in through the
// mapping a page fault at a time, and on a phone whose RAM cannot hold every layer the pages of the layers ahead have left
// since the last pass. On StarDust on 2026-12-14 a cold answer's first pass faulted 831,951 pages in from flash over 28
// tokens - about 116 MB a token, 4 KB at a time, each fault a read the products stood and waited for - and wrote at 6.2 s a
// token, against 2.8 s for the same answer warm. That flash gives 23 MB/s to 4 KB reads on four readers and 233 MB/s to
// 1 MB reads.
//
// So while layer L computes, the layers after it are asked of the OS (POSIX_FADV_WILLNEED) on a thread of its own: the
// kernel reads what of them is not in RAM in the background, many reads at once, and the products find their pages there.
// What is in RAM already is not read again, and nothing is copied: the pages land in the OS's cache, where the mapping
// reads them. The read goes on a file descriptor of its own, so it never touches the mapping itself.
//
// IN PIECES OF 128 KB, because the kernel reads no more than its read-ahead window for one ask (force_page_cache_ra caps a
// request at the larger of the device's read-ahead and its largest transfer, and 128 KB is the kernel's default window):
// one ask for a whole layer would bring in its first 128 KB and none of the rest, and say nothing.
//
// TWO LAYERS AHEAD, going on into the next pass at the end of this one, so the first layers come in while the head is
// scored. A layer is asked once a pass. A pass after a pause asks again: what was asked before the pause may have left RAM
// while the engine was idle. An ask the pass has already gone past by the time the thread reaches it is passed over.
//
// Nothing off Linux: there is no call to make there. debug.circleai.readahead=0 turns it off without a rebuild, for a
// measurement with and without.

using System.Diagnostics;
using System.Globalization;
using CircleAI.Core.Logging;
using CircleAI.Inference.Managed.Gguf;

namespace CircleAI.Inference.Managed.Store;

/// <summary>A model's layers asked of the flash ahead of the one computing, where they are read in place from its mapped file.</summary>
public sealed class LayerReadAhead : IDisposable
{
    /// <summary>What one ask covers: the kernel's default read-ahead window, the most one ask is sure to have read.</summary>
    public const int PieceBytes = 128 * 1024;

    /// <summary>Layers asked ahead of the one computing.</summary>
    public const int Ahead = 2;

    /// <summary>
    /// Whether models read in place ask for their layers ahead: on, unless debug.circleai.readahead is 0 - the off switch for
    /// a measurement with and without, read once per process. Off Linux there is nothing to ask either way.
    /// </summary>
    public static bool Enabled { get; set; } = FlashFile.Property("debug.circleai.readahead") != "0";

    // A pause longer than this between two layers, and the next pass asks again for what was asked before it.
    internal static readonly TimeSpan Pause = TimeSpan.FromSeconds(1);

    private readonly (long Offset, long Length)[][] _layers;
    private readonly Func<long, long, int> _advise;
    private readonly Func<long> _clock;
    private readonly long _pauseTicks;
    private readonly IDisposable? _owned;
    private readonly long[] _askedFor;   // by layer: the pass it was last asked for
    private readonly Queue<(int Layer, long Pass)> _queue = new();
    private readonly object _gate = new();
    private readonly Thread _thread;
    private long _pass;
    private int _at = -1;     // the layer computing now
    private long _lastAt;     // when it began (the clock's ticks)
    private bool _busy;       // the thread is asking for a layer
    private bool _stopping;
    private int _failed;      // what the OS said to the first ask it refused; 0 while none was

    // What was asked since the last TakeCounts.
    private long _asked, _passedOver, _bytes, _asks, _askingTicks;

    /// <summary>
    /// A read-ahead over <paramref name="layers"/> - each layer's ranges of the file, in file offsets - that asks for a range
    /// through <paramref name="advise"/> (offset, length: 0 when asked, else the OS's error number). <paramref name="clock"/>
    /// tells the time in Stopwatch ticks (the Stopwatch's own unless given); <paramref name="owned"/> goes with it.
    /// </summary>
    internal LayerReadAhead((long Offset, long Length)[][] layers, Func<long, long, int> advise, Func<long>? clock = null, IDisposable? owned = null)
    {
        ArgumentNullException.ThrowIfNull(layers);
        ArgumentNullException.ThrowIfNull(advise);
        _layers = layers;
        _advise = advise;
        _clock = clock ?? Stopwatch.GetTimestamp;
        _pauseTicks = (long)(Pause.TotalSeconds * Stopwatch.Frequency);
        _owned = owned;
        _askedFor = new long[layers.Length];
        Array.Fill(_askedFor, -1);
        Bytes = layers.Sum(spans => spans.Sum(s => s.Length));
        _thread = new Thread(Run) { IsBackground = true, Name = "layer-read-ahead" };
        _thread.Start();
    }

    /// <summary>
    /// A read-ahead over <paramref name="file"/>'s first <paramref name="layers"/> layers (blk.0 to blk.{layers - 1}), on a
    /// file descriptor of its own; null off Linux, where the OS cannot be asked, or when <see cref="Enabled"/> is off.
    /// </summary>
    public static LayerReadAhead? For(GgufFile file, int layers)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (!Enabled || !FlashFile.Linux || layers <= 0) return null;
        FlashFile? flash = null;
        try
        {
            flash = FlashFile.Open(file.FilePath, direct: false);
            if (!flash.Advises) return null;
            var ahead = new LayerReadAhead(SpansOf(file, layers), flash.WillNeed, owned: flash);
            flash = null; // the read-ahead's now
            return ahead;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            CircleLog.Warn("Engine", $"the layers are not read ahead: the model's file did not open a second time ({ex.Message})");
            return null;
        }
        finally
        {
            flash?.Dispose();
        }
    }

    /// <summary>
    /// Where each of <paramref name="file"/>'s first <paramref name="layers"/> layers lies: its tensors' ranges in the file,
    /// in file order, those only the alignment's padding apart joined into one. A layer's tensors are blk.{layer}.*; the MTP
    /// head's block, after the trunk's last, is not one of them.
    /// </summary>
    internal static (long Offset, long Length)[][] SpansOf(GgufFile file, int layers)
    {
        var tensors = new List<(long Offset, long Length)>[layers];
        for (var il = 0; il < layers; il++) tensors[il] = [];
        foreach (var tensor in file.Tensors)
        {
            if (tensor.ByteCount <= 0 || LayerOf(tensor.Name) is not { } il || il >= layers) continue;
            tensors[il].Add((tensor.Offset, tensor.ByteCount));
        }
        var spans = new (long Offset, long Length)[layers][];
        for (var il = 0; il < layers; il++)
        {
            var joined = new List<(long Offset, long Length)>();
            foreach (var (offset, length) in tensors[il].OrderBy(t => t.Offset))
            {
                if (joined.Count > 0 && offset - (joined[^1].Offset + joined[^1].Length) <= file.Alignment)
                {
                    var last = joined[^1];
                    joined[^1] = (last.Offset, Math.Max(last.Offset + last.Length, offset + length) - last.Offset);
                }
                else
                {
                    joined.Add((offset, length));
                }
            }
            spans[il] = [.. joined];
        }
        return spans;
    }

    // "blk.12.ffn_up.weight" is layer 12.
    private static int? LayerOf(string name)
    {
        if (!name.StartsWith("blk.", StringComparison.Ordinal)) return null;
        var end = name.IndexOf('.', 4);
        return end > 4 && int.TryParse(name.AsSpan(4, end - 4), NumberStyles.None, CultureInfo.InvariantCulture, out var il) ? il : null;
    }

    /// <summary>Layers it reads ahead.</summary>
    public int Layers => _layers.Length;

    /// <summary>What a pass asks for: every layer's ranges.</summary>
    public long Bytes { get; }

    /// <summary>What the OS said to the first ask it refused (an error number), after which nothing more is asked; 0 while none was.</summary>
    public int Failure
    {
        get
        {
            lock (_gate) return _failed;
        }
    }

    /// <summary>The read-ahead in a line, for the log.</summary>
    public string Describe() => string.Create(CultureInfo.InvariantCulture,
        $"each layer asked of the flash {Ahead} layers ahead of its turn, in {PieceBytes / 1024} KB pieces: {Bytes / 1048576.0:F0} MB a pass over {Layers} layers");

    /// <summary>
    /// Layer <paramref name="layer"/> is computing now: it and the <see cref="Ahead"/> layers that run after it - those
    /// <paramref name="skip"/> does not pass over, going on into the next pass - are asked of the flash, each once a pass.
    /// A layer at or before the last one begun begins a new pass. Returns at once: the asking is the read-ahead's own thread's.
    /// </summary>
    public void Computing(int layer, bool[]? skip)
    {
        if ((uint)layer >= (uint)_layers.Length) return;
        var now = _clock();
        lock (_gate)
        {
            if (_stopping || _failed != 0) return;
            if (layer <= _at)
            {
                // A NEW PASS - and after a pause one more, so nothing asked before the pause counts as asked: its pages may
                // have left RAM while the engine was idle.
                _pass += now - _lastAt > _pauseTicks ? 2 : 1;
            }
            _at = layer;
            _lastAt = now;
            var queued = Ask(layer, _pass);
            var (next, pass) = (layer, _pass);
            for (var k = 0; k < Ahead && Following(ref next, ref pass, skip); k++) queued |= Ask(next, pass);
            if (queued) Monitor.PulseAll(_gate);
        }
    }

    // Under the gate: `layer` queued for `pass`, unless it was asked for that pass already.
    private bool Ask(int layer, long pass)
    {
        if (_askedFor[layer] == pass) return false;
        _askedFor[layer] = pass;
        _queue.Enqueue((layer, pass));
        return true;
    }

    // The layer that runs after `layer` - the next one `skip` does not pass over, past the last into the next pass. False
    // when every other layer is skipped.
    private bool Following(ref int layer, ref long pass, bool[]? skip)
    {
        for (var step = 0; step < _layers.Length; step++)
        {
            if (++layer == _layers.Length)
            {
                layer = 0;
                pass++;
            }
            if (skip is null || layer >= skip.Length || !skip[layer]) return true;
        }
        return false;
    }

    /// <summary>
    /// What was asked since the last call - the layers, their bytes, the asks they took and the time the asks took, and the
    /// layers passed over because the pass had gone past them - and starts counting again.
    /// </summary>
    public (long Layers, long Bytes, long Asks, TimeSpan Asking, long PassedOver) TakeCounts()
    {
        lock (_gate)
        {
            var counts = (_asked, _bytes, _asks, Stopwatch.GetElapsedTime(0, _askingTicks), _passedOver);
            _asked = _bytes = _asks = _askingTicks = _passedOver = 0;
            return counts;
        }
    }

    // Waits until nothing is queued and nothing is being asked; false when that took longer than `timeout`. For a test.
    internal bool WaitIdle(TimeSpan timeout)
    {
        var until = Stopwatch.GetTimestamp() + (long)(timeout.TotalSeconds * Stopwatch.Frequency);
        lock (_gate)
        {
            while (_queue.Count > 0 || _busy)
            {
                var left = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), until);
                if (left <= TimeSpan.Zero || !Monitor.Wait(_gate, left)) return _queue.Count == 0 && !_busy;
            }
            return true;
        }
    }

    // THE THREAD: each queued layer in turn, unless the pass has gone past it.
    private void Run()
    {
        while (true)
        {
            int layer;
            lock (_gate)
            {
                _busy = false;
                while (true)
                {
                    if (_stopping) return;
                    if (_queue.Count == 0)
                    {
                        Monitor.PulseAll(_gate); // nothing left to ask: whoever waits for that (WaitIdle) is told
                        Monitor.Wait(_gate);
                        continue;
                    }
                    var (queued, pass) = _queue.Dequeue();
                    if (pass < _pass || (pass == _pass && queued < _at))
                    {
                        _passedOver++;
                        continue;
                    }
                    layer = queued;
                    _busy = true;
                    break;
                }
            }
            AskOfTheFlash(layer);
        }
    }

    // One layer's ranges asked of the OS a piece at a time, each piece whole pages. An ask that throws is one refused: the
    // thread is the process's, and a read-ahead is never worth the process.
    private void AskOfTheFlash(int layer)
    {
        var page = Environment.SystemPageSize;
        var started = Stopwatch.GetTimestamp();
        long bytes = 0, asks = 0;
        var refused = 0;
        Exception? thrown = null;
        foreach (var (offset, length) in _layers[layer])
        {
            var end = offset + length;
            for (var at = offset / page * page; at < end && refused == 0; at += PieceBytes)
            {
                var piece = Math.Min(PieceBytes, end - at);
                try
                {
                    refused = _advise(at, piece);
                }
                catch (Exception ex)
                {
                    (refused, thrown) = (-1, ex);
                }
                asks++;
                if (refused == 0) bytes += piece;
            }
            if (refused != 0) break;
        }
        var took = Stopwatch.GetTimestamp() - started;
        lock (_gate)
        {
            _asked++;
            _bytes += bytes;
            _asks += asks;
            _askingTicks += took;
            if (refused != 0 && _failed == 0)
            {
                _failed = refused;
                _queue.Clear();
            }
        }
        if (refused != 0)
            CircleLog.Warn("Engine", string.Create(CultureInfo.InvariantCulture, $"the layers are no longer read ahead: the OS refused to read layer {layer} ahead ({(thrown is null ? $"error {refused}" : $"{thrown.GetType().Name}: {thrown.Message}")})"));
    }

    /// <summary>Stops the thread, once the ask in hand is done, and lets the file go.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_stopping) return;
            _stopping = true;
            _queue.Clear();
            Monitor.PulseAll(_gate);
        }
        _thread.Join();
        _owned?.Dispose();
    }
}
