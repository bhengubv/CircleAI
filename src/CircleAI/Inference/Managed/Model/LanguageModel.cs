// LanguageModel.cs
//
// The qwen35 architecture - the whole Bonsai 2 fleet - run one token at a time in C#, the way
// the pinned fork's graph runs it (src/models/qwen35.cpp, delta-net-base.cpp, ggml-cpu ops):
//
//   x = the token's embedding row, turned back from the table's rotation - or, for an image token,
//       the vision tower's output as it comes (ForwardImageToken, ForwardImageBatch), placed by its row and column
//       through the h and w sections of the interleaved multi-section RoPE
//   each layer:  h = rms(x) * attn_norm
//                three of every four - Gated DeltaNet: qkv and z from h, beta and alpha from h
//                  unturned; a causal conv over 4 steps then silu; q and k L2-normalised per
//                  head; the delta rule on a 128x128 fp32 state per value head (the fork's fused
//                  gated_delta_net op, step for step); rms(o) * ssm_norm * silu(z); ssm_out
//                every fourth - full attention: attn_q gives each head [q | gate]; q and k
//                  RMS-normalised per head; RoPE on the first rope dims; grouped heads over an
//                  fp16 cache; the result times sigmoid(gate); attn_output
//                x += that;  h2 = rms(x) * post_attention_norm;  x += down(silu(gate(h2)) * up(h2))
//   logits = head(rms(x) * output_norm), the head being the embedding table read forward (tied)
//
// Every ternary product's input is turned first (PrismHadamard) and quantised as the fork pairs it
// with the file's packing - Q8_0 for PTQ1_0, Q8_K for PQ2_0 (Q8_0 where a width is not whole 256s) -
// and the products that read one activation share one lookup table. A file holds one packing
// throughout. Norms, gates and the recurrence repeat the fork's float operations; the attention and
// the PTQ1_0 products sum in their own order, so the logits agree with the fork's to within
// rounding, not to the bit.
//
// One Forward at a time per model: it works in buffers it owns. Each Forward's time is added up
// by part (TakeTimes), so a phone can say where a token's second goes.

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using CircleAI.Core;
using CircleAI.Core.Compression;
using CircleAI.Inference.Managed.Gguf;
using CircleAI.Inference.Managed.Kernels;
using CircleAI.Inference.Managed.Rotation;
using CircleAI.Inference.Managed.Runtime;
using CircleAI.Inference.Managed.Store;

namespace CircleAI.Inference.Managed.Model;

/// <summary>A qwen35 model (Bonsai 2) loaded from a mapped GGUF file, run one token at a time.</summary>
public sealed class LanguageModel
{
    private readonly PrismHadamard? _hadamard;
    private readonly WorkerPool? _pool;
    private readonly Layer[] _layers;
    private readonly float[] _outputNorm;
    private readonly TernaryMatrix _embedding; // the lookup table and, tied, the head
    private readonly TernaryMatrix? _output;   // an untied head's own table (the 27B's output.weight)
    private MtpHead? _mtp;                      // a PQ2_0-MTP file's draft head - the file's own, or one attached from a sibling (AttachMtp)

    // One turned buffer, one quantisation and one lookup table per product width.
    private readonly Dictionary<int, InputTables> _inputs = [];
    private readonly Dictionary<int, LaneTables> _lanes = [];
    private readonly bool _paired;
    private readonly LaneWork _laneWork = new();

    // Working buffers, sized once.
    private readonly float[] _x, _h, _qkv, _z, _conv, _o, _beta, _alpha;
    private readonly float[] _hRounded; // h rounded to BF16 for a BF16 gate's product, as the fork rounds it
    private readonly float[] _qg, _q, _k, _v, _gate, _attn, _cos, _sin;
    private readonly float[] _mixOut, _ffnGate, _ffnUp, _ffnOut;
    private readonly sbyte[] _weights = new sbyte[Ptq1.BlockWeights]; // one decoded embedding block (both packings hold 128)
    private readonly int[] _ropeSection; // per rotary pair: which of t, h, w turns it

    // The value heads of a DeltaNet layer, shared out to the pool's threads; each thread has its
    // own delta buffer.
    private readonly DeltaWork _deltaWork;
    private readonly ConvWork _convWork;
    private readonly GateWork _gateWork;
    private readonly float[][] _deltas;

    // The query heads of a full-attention layer, likewise.
    private readonly AttendWork _attendWork;
    private readonly TurboKvCache.Reader[] _readers;
    private readonly float[][] _attendScores;

    // Where the time went since the last TakeTimes, in Stopwatch ticks.
    private long _tTotal, _tTables, _tProducts, _tRecurrence, _tAttention, _tHead;
    private int _tokens;

    // The page faults of the same Forward calls: minor from RAM, major from flash.
    private long _faultsMinor, _faultsMajor;
    private bool _faultsKnown;

    // One chunk of a head surface's scores, before they go to their tokens, and the vector kernel over a
    // paired chunk where it lies.
    private float[] _headScores = [];
    private InputTables[] _headTables = []; // a checked batch's positions, each its own (ScoreHeads)
    private readonly Ptq1PairView _headView = new();

    private LanguageModel(GgufFile file, WorkerPool? pool, bool headFromStore, bool ffnFromStore, bool mixFromStore, bool? pairedOverride)
    {
        Config = ModelConfig.FromGguf(file);
        var c = Config;
        _hadamard = PrismHadamard.FromGguf(file);
        _pool = pool;

        Packing = PackingOf(file);

        // THE WEIGHTS REPACKED FOR THE VECTORS, WHERE THE RUNTIME HAS THEM (Ptq1Pair): the embedding's
        // lookups still read the file; its product as the head reads the copy - unless the head is read from
        // its store on flash (HeadStore), and then there is no copy of it in RAM at all.
        var paired = _paired = pairedOverride ?? WouldPair(file);
        HeadFromStore = headFromStore;
        if (ffnFromStore && !paired) throw new ArgumentException("The feed-forward is read from its store only in the vector kernel's tiles.", nameof(ffnFromStore));
        if (mixFromStore && !ffnFromStore) throw new ArgumentException("The mixing is read from its store only with the feed-forward: a stream serves whole layers.", nameof(mixFromStore));
        FfnFromStore = ffnFromStore;
        MixFromStore = mixFromStore;
        var packingStarted = Stopwatch.GetTimestamp();

        // AN UNTIED HEAD (the 27B): the head is a table of its own, its input turned as prism.hadamard lists it, and the
        // embedding table is only looked up - a token's row at a time, from the file - so nothing of it is kept for a
        // product.
        var untied = file.Tensor("output.weight") is not null;
        _embedding = new TernaryMatrix(file, "token_embd.weight", _hadamard, c.Embedding, c.Vocabulary, Packing,
            paired ? pool : null, paired && !headFromStore && !untied, lean: headFromStore || untied);
        if (untied)
        {
            _output = new TernaryMatrix(file, "output.weight", _hadamard, c.Embedding, c.Vocabulary, Packing,
                paired ? pool : null, paired && !headFromStore, lean: headFromStore);
        }
        _outputNorm = Floats(file, "output_norm.weight", c.Embedding);

        _layers = new Layer[c.Layers];
        for (var il = 0; il < c.Layers; il++) _layers[il] = new Layer(file, _hadamard, c, il, Packing, paired ? pool : null, paired, ffnFromStore, mixFromStore);
        if (c.MtpLayers == 1) _mtp = new MtpHead(file, c, c.Layers);
        if (paired)
        {
            var kept = (headFromStore, ffnFromStore, mixFromStore) switch
            {
                (true, true, true) => "; the head and every layer are read from their stores on flash, no copy of them in RAM",
                (false, true, true) => "; every layer is read from its stores on flash, no copy of them in RAM",
                (true, true, false) => "; the head and the feed-forward are read from their stores on flash, no copy of them in RAM",
                (true, false, _) => "; the head is read from its store on flash, no copy of it in RAM",
                (false, true, false) => "; the feed-forward is read from its store on flash, no copy of it in RAM",
                _ => string.Empty,
            };
            CircleAI.Core.Logging.CircleLog.Info("Engine", string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"the weights repacked for the vector kernel in {Stopwatch.GetElapsedTime(packingStarted).TotalMilliseconds:F0} ms{kept}"));
        }

        foreach (var width in new[] { c.Embedding, c.SsmInner, c.Heads * c.HeadDim, c.FeedForward }.Distinct())
            _inputs[width] = new InputTables(width, Packing, paired);

        _x = new float[c.Embedding];
        _h = new float[c.Embedding];
        _qkv = new float[c.ConvChannels];
        _z = new float[c.SsmInner];
        _conv = new float[c.ConvChannels];
        _o = new float[c.SsmInner];
        _beta = new float[c.SsmHeads];
        _alpha = new float[c.SsmHeads];
        _hRounded = new float[c.Embedding];
        _qg = new float[2 * c.Heads * c.HeadDim];
        _q = new float[c.Heads * c.HeadDim];
        _k = new float[c.KvHeads * c.HeadDim];
        _v = new float[c.KvHeads * c.HeadDim];
        _gate = new float[c.Heads * c.HeadDim];
        _attn = new float[c.Heads * c.HeadDim];
        _cos = new float[c.RopeDims / 2];
        _sin = new float[c.RopeDims / 2];
        _ropeSection = new int[c.RopeDims / 2];
        for (var pair = 0; pair < _ropeSection.Length; pair++) _ropeSection[pair] = c.RopeSection(pair);
        _mixOut = new float[c.Embedding];
        _ffnGate = new float[c.FeedForward];
        _ffnUp = new float[c.FeedForward];
        _ffnOut = new float[c.Embedding];

        _deltaWork = new DeltaWork(this);
        _convWork = new ConvWork(this);
        _gateWork = new GateWork();
        _deltas = new float[Math.Max(1, pool?.Threads ?? 1)][];
        for (var i = 0; i < _deltas.Length; i++) _deltas[i] = new float[c.SsmHeadDim];

        _attendWork = new AttendWork(this);
        _readers = new TurboKvCache.Reader[_deltas.Length];
        _attendScores = new float[_deltas.Length][];
        for (var i = 0; i < _readers.Length; i++)
        {
            _readers[i] = new TurboKvCache.Reader(c.HeadDim);
            _attendScores[i] = new float[256];
        }
    }

    /// <summary>The model's shape.</summary>
    public ModelConfig Config { get; }

    /// <summary>How the file packs its ternary weights: PTQ1_0 or PQ2_0, one packing throughout.</summary>
    public GgmlType Packing { get; }

    /// <summary>Whether the weights were repacked into a copy for the vector kernel (Ptq1Pair) rather than read where they lie.</summary>
    public bool Paired => _paired;

    /// <summary>
    /// Whether the head is read only from its store on flash: no copy of it is kept, so every call that wants
    /// logits must give the rows to score (<see cref="Head"/>).
    /// </summary>
    public bool HeadFromStore { get; }

    /// <summary>Whether a model loaded from <paramref name="file"/> here repacks its weights for the vector kernel.</summary>
    public static bool WouldPair(GgufFile file) => TernaryPackingOf(file) == GgmlType.PTQ1_0 && (Ptq1PairMatrix.Usable || PairedForTest);

    /// <summary>
    /// Whether the feed-forward is read only from its store on flash (<see cref="FfnStore"/>): no copy of it is kept,
    /// and no token runs until a warm one is armed (<see cref="ArmFfn"/>).
    /// </summary>
    public bool FfnFromStore { get; }

    /// <summary>Whether a warm feed-forward is armed, so tokens can run.</summary>
    public bool FfnArmed { get; private set; }

    /// <summary>
    /// Whether every layer's mixing is read from its store on flash too (<see cref="MixStore"/>): no copy of any layer is
    /// kept, and no token runs until a stream serves the layers (<see cref="Stream"/>).
    /// </summary>
    public bool MixFromStore { get; }

    private LayerStream? _stream;

    /// <summary>
    /// Where the layers' weights come from while it is set: a stream bringing each layer in from flash as the pass reaches
    /// it (<see cref="LayerStream"/>). For a model that reads its mixing and its feed-forward from their stores; null
    /// takes it away, and no token runs until one is set again.
    /// </summary>
    public LayerStream? Stream
    {
        get => _stream;
        set
        {
            if (value is not null)
            {
                if (!MixFromStore) throw new InvalidOperationException("A stream serves a model that reads every layer from its stores.");
                if (FfnArmed) throw new InvalidOperationException("A warm feed-forward is armed; it is released before a stream serves the layers.");
                if (value.Layers != _layers.Length) throw new ArgumentException($"The stream holds {value.Layers} layers; this model has {_layers.Length}.", nameof(value));
            }
            _stream = value;
        }
    }

    // A LAYER'S WEIGHTS IN RAM FOR ITS TURN: taken from the stream as the pass reaches it, given back when it is done.
    private void Bind(int il)
    {
        if (_stream is not { } stream) return;
        var tiles = stream.Acquire(il);
        var layer = _layers[il];
        Take(layer.Qkv, tiles.Mixing, 0, il);
        Take(layer.Z, tiles.Mixing, 1, il);
        Take(layer.SsmOut, tiles.Mixing, 2, il);
        Take(layer.Q, tiles.Mixing, 3, il);
        Take(layer.K, tiles.Mixing, 4, il);
        Take(layer.V, tiles.Mixing, 5, il);
        Take(layer.Output, tiles.Mixing, 6, il);
        if (Index is null)
        {
            Take(layer.FfnGate, tiles.FeedForward, 0, il);
            Take(layer.FfnUp, tiles.FeedForward, 1, il);
            Take(layer.FfnDown, tiles.FeedForward, 2, il);
        }
        else
        {
            // THE INDEX SERVES THE KNOWLEDGE LAYER: a word's gate, up and down come as its pieces. A stream that still
            // brings ffn_down whole has it read whole, to the bit; one that brings the mixing alone leaves it to the piece.
            layer.FfnDown.Pair = tiles.FeedForward[2];
        }

        static void Take(TernaryMatrix? matrix, Ptq1PairMatrix?[] tiles, int kind, int il)
        {
            if (matrix is null) return;
            matrix.Pair = tiles[kind] ?? throw new InvalidDataException($"The stream brought layer {il} without a tensor of kind {kind}.");
        }
    }

    private void Unbind(int il)
    {
        if (_stream is not { } stream) return;
        var layer = _layers[il];
        foreach (var matrix in new[] { layer.Qkv, layer.Z, layer.SsmOut, layer.Q, layer.K, layer.V, layer.Output, layer.FfnGate, layer.FfnUp, layer.FfnDown })
            if (matrix is not null) matrix.Pair = null;
        stream.Release(il);
    }

    /// <summary>The layers read <paramref name="warm"/>'s feed-forward where it lies, until <see cref="ReleaseFfn"/>.</summary>
    public void ArmFfn(FfnWarm warm)
    {
        ArgumentNullException.ThrowIfNull(warm);
        if (!FfnFromStore) throw new InvalidOperationException("This model keeps its own feed-forward.");
        if (_stream is not null) throw new InvalidOperationException("A stream serves this model's layers; it is taken away before a warm feed-forward is armed.");
        for (var il = 0; il < _layers.Length; il++)
        {
            _layers[il].FfnGate.Pair = warm.View(il, 0);
            _layers[il].FfnUp.Pair = warm.View(il, 1);
            _layers[il].FfnDown.Pair = warm.View(il, 2);
        }
        FfnArmed = true;
    }

    /// <summary>The layers let go of the feed-forward they were reading; no token runs until one is armed again.</summary>
    public void ReleaseFfn()
    {
        FfnArmed = false;
        if (!FfnFromStore) return;
        foreach (var layer in _layers)
        {
            layer.FfnGate.Pair = null;
            layer.FfnUp.Pair = null;
            layer.FfnDown.Pair = null;
        }
    }

    /// <summary>
    /// Which feed-forward neuron groups a word computes (<see cref="FfnSurface"/>); null for all of them. Read by single
    /// tokens on the vector kernel - a prompt's batch computes every group.
    /// </summary>
    public FfnSurface? FfnGroups { get; set; }

    /// <summary>
    /// Neurons in a feed-forward group: the Hadamard block that turns ffn_down's input; where there is none, the widest of
    /// 512, 256 and 128 that divides the feed-forward.
    /// </summary>
    public int FfnGroupSize => _layers[0].FfnDown.Input?.BlockSize
        ?? (Config.FeedForward % 512 == 0 ? 512 : Config.FeedForward % 256 == 0 ? 256 : 128);

    /// <summary>Whether each feed-forward group's activity is added up as tokens run (<see cref="TakeFfnActivity"/>).</summary>
    public bool RecordFfn { get; set; }

    /// <summary>
    /// The layers a word skips: true at a layer the word need not run (<see cref="Store.LayerSkip"/> marks the layers an
    /// easy word can skip - the design's "index which layers an easy word can skip"). A skipped layer adds nothing to the
    /// thought, which is lossless only where the layer's contribution is near zero. Null runs every layer.
    /// </summary>
    public bool[]? Skip
    {
        get => _skip;
        set
        {
            if (value is not null && value.Length != Config.Layers) throw new ArgumentException($"Skip is a flag per layer, {Config.Layers} of them, not {value.Length}.", nameof(value));
            _skip = value;
        }
    }

    private bool[]? _skip;

    /// <summary>
    /// A watch recording, for every word at every layer, the thought entering the feed-forward and the neurons it fired
    /// strongly (<see cref="ThoughtWatch"/>): the record the index is built from. Null when no watch is on.
    /// </summary>
    public ThoughtWatch? Watch { get; set; }

    /// <summary>
    /// The layers asked of the flash ahead of the one computing (<see cref="LayerReadAhead"/>), for a model that reads them
    /// where they lie in its mapped file - one that does not pair: told of each layer as a pass - a batch's or one token's -
    /// begins it, so the layers after it are in RAM by the time the products reach them. Null asks nothing. Its owner
    /// disposes it.
    /// </summary>
    public LayerReadAhead? ReadAhead { get; set; }

    /// <summary>
    /// Asked before each layer of a pass - a batch's (ForwardBatch) or one token's (Forward): true stops the pass there
    /// with an <see cref="OperationCanceledException"/>, the state it was reading into left part-read for the caller to
    /// reset or rewind. For work that must stand aside for a question - the indexing queue's Watch - and for a turn whose
    /// answer is no longer wanted while it reads its prompt. Null never stops a pass.
    /// </summary>
    public Func<bool>? Interrupt { get; set; }

    /// <summary>
    /// The index serving the knowledge layers (<see cref="IndexedFeedForward"/>): a word's thought finds its group, and only
    /// that group's neurons are computed - their gate and up, and their down unless a stream brings the layer's own ffn_down
    /// whole - from RAM, the cached index or the core, every other neuron zero. Null
    /// computes every neuron. The vector kernel's: a model that does not pair cannot take one.
    /// </summary>
    public IndexedFeedForward? Index
    {
        get => _index;
        set
        {
            if (value is not null && !_paired) throw new InvalidOperationException("The index's pieces are the vector kernel's tiles; this model does not pair.");
            if (value is not null && value.Core.FeedForward != Config.FeedForward) throw new ArgumentException("The index was built for another feed-forward.", nameof(value));
            _index = value;
        }
    }

    private IndexedFeedForward? _index;
    private float[] _indexGate = [], _indexUp = [];

    // THE INDEX'S GATE AND UP: the thought's group's neurons from its piece, scattered into full width, every other neuron zero.
    private void IndexedScatter(IndexPiece piece, Ptq1PairInput input, float[] gate, float[] up)
    {
        var n = piece.Neurons.Length;
        if (_indexGate.Length < n)
        {
            _indexGate = new float[n];
            _indexUp = new float[n];
        }
        var started = Stopwatch.GetTimestamp();
        piece.Gate.MatVec(input, _indexGate.AsSpan(0, n), _pool);
        piece.Up.MatVec(input, _indexUp.AsSpan(0, n), _pool);
        _tProducts += Stopwatch.GetTimestamp() - started;
        Array.Clear(gate);
        Array.Clear(up);
        var neurons = piece.Neurons;
        for (var i = 0; i < n; i++)
        {
            gate[neurons[i]] = _indexGate[i];
            up[neurons[i]] = _indexUp[i];
        }
    }

    private double[]? _ffnActivity;
    private long _ffnActivityTokens;

    /// <summary>
    /// What each layer's feed-forward groups have done since the last call - the sum of the size of their activations,
    /// layer by layer, group by group - and over how many tokens; the count starts again.
    /// </summary>
    public (double[] Activity, long Tokens) TakeFfnActivity()
    {
        var groups = Config.FeedForward / FfnGroupSize;
        var taken = _ffnActivity ?? new double[Config.Layers * groups];
        var tokens = _ffnActivityTokens;
        _ffnActivity = null;
        _ffnActivityTokens = 0;
        return (taken, tokens);
    }

    // One token's feed-forward activations at layer il, added to its groups' activity.
    private void RecordGroups(int il, float[] activations)
    {
        if (!RecordFfn) return;
        var size = FfnGroupSize;
        var groups = activations.Length / size;
        _ffnActivity ??= new double[Config.Layers * groups];
        for (var g = 0; g < groups; g++)
        {
            double sum = 0;
            for (var i = g * size; i < (g + 1) * size; i++) sum += MathF.Abs(activations[i]);
            _ffnActivity[il * groups + g] += sum;
        }
        if (il == Config.Layers - 1) _ffnActivityTokens++;
    }

    // No token runs on layers that are not there.
    private void CheckFfn()
    {
        if (_stream is not null) return;
        if (MixFromStore)
            throw new InvalidOperationException("This model's layers are read from their stores on flash: a stream serves them before a token runs.");
        if (FfnFromStore && !FfnArmed && Index is null)
            throw new InvalidOperationException("This model's feed-forward is read from its store on flash: a warm one is armed, or an index serves it, before a token runs.");
    }

    /// <summary>
    /// The rows of the head to score in place of the whole table - a turn's surface of the head's store by
    /// script (<see cref="HeadStore"/>) - or null for the whole table. A token outside it gets -inf; a token
    /// in it gets the whole table's own logit, to the bit. The lookup-table kernels read it; a paired model
    /// scores its whole table.
    /// </summary>
    public IHeadRows? Head { get; set; }

    /// <summary>
    /// The head's top-matches search (<see cref="Store.HeadSearch"/>): when set, a word's thought finds the head's likeliest
    /// chunks and only those are read and scored, every other token -inf - the output step as a search, not a full scan
    /// (the indexed mind). Null scores every row. Used on the single-token path; a checked batch scores the whole head.
    /// </summary>
    public HeadSearch? HeadSearch { get; set; }

    private readonly HashSet<int> _searchChunks = [];

    /// <summary>
    /// The ternary packing <paramref name="file"/>'s weights are in, read off its embedding table; null
    /// when it is not one this engine reads (PTQ1_0 or PQ2_0).
    /// </summary>
    public static GgmlType? TernaryPackingOf(GgufFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        return file.Tensor("token_embd.weight")?.Type is { } type && type is GgmlType.PTQ1_0 or GgmlType.PQ2_0 ? type : null;
    }

    private static GgmlType PackingOf(GgufFile file) => TernaryPackingOf(file)
        ?? throw new NotSupportedException($"token_embd.weight is {file.Tensor("token_embd.weight")?.Type.ToString() ?? "missing"}; this engine reads PTQ1_0 and PQ2_0.");

    /// <summary>
    /// Binds every weight of <paramref name="file"/> (which must stay open while the model is used)
    /// and checks every shape. Products share <paramref name="pool"/>'s threads when one is given.
    /// </summary>
    public static LanguageModel Load(GgufFile file, WorkerPool? pool = null) => Load(file, pool, headFromStore: false);

    /// <summary>
    /// As <see cref="Load(GgufFile, WorkerPool?)"/>; with <paramref name="headFromStore"/> the head's weights are not
    /// copied into RAM, because its store on flash serves them (<see cref="HeadFromStore"/>).
    /// </summary>
    public static LanguageModel Load(GgufFile file, WorkerPool? pool, bool headFromStore) => Load(file, pool, headFromStore, ffnFromStore: false);

    /// <summary>
    /// As <see cref="Load(GgufFile, WorkerPool?, bool)"/>; with <paramref name="ffnFromStore"/> the feed-forward's
    /// weights are not copied into RAM either, because its store on flash serves them (<see cref="FfnFromStore"/>).
    /// </summary>
    public static LanguageModel Load(GgufFile file, WorkerPool? pool, bool headFromStore, bool ffnFromStore) =>
        Load(file, pool, headFromStore, ffnFromStore, pairedOverride: null);

    /// <summary>
    /// As <see cref="Load(GgufFile, WorkerPool?, bool, bool)"/>; with <paramref name="mixFromStore"/> every layer's mixing
    /// is not copied into RAM either - no layer is - because the stores on flash serve whole layers through a stream
    /// (<see cref="MixFromStore"/>, <see cref="Stream"/>).
    /// </summary>
    public static LanguageModel Load(GgufFile file, WorkerPool? pool, bool headFromStore, bool ffnFromStore, bool mixFromStore) =>
        Load(file, pool, headFromStore, ffnFromStore, pairedOverride: null, mixFromStore);

    // The same, with the vector kernel's repack forced on or off. For tests.
    internal static LanguageModel Load(GgufFile file, WorkerPool? pool, bool headFromStore, bool? pairedOverride) =>
        Load(file, pool, headFromStore, ffnFromStore: false, pairedOverride);

    internal static LanguageModel Load(GgufFile file, WorkerPool? pool, bool headFromStore, bool ffnFromStore, bool? pairedOverride, bool mixFromStore = false)
    {
        ArgumentNullException.ThrowIfNull(file);
        return new LanguageModel(file, pool, headFromStore, ffnFromStore, mixFromStore, pairedOverride);
    }

    /// <summary>A new, empty conversation state holding up to <paramref name="capacity"/> tokens.</summary>
    public ModelState NewState(int capacity) => NewState(capacity, KvCompressionMode.Off, TurboQuantForm.Mse);

    /// <summary>
    /// A new, empty conversation state holding up to <paramref name="capacity"/> tokens, its attention
    /// keys and values held in <paramref name="kvMode"/> - the keys in <paramref name="keyForm"/>
    /// when compressed.
    /// </summary>
    public ModelState NewState(int capacity, KvCompressionMode kvMode, TurboQuantForm keyForm) =>
        new(Config, Math.Min(capacity, Config.ContextLength), kvMode, keyForm);

    /// <summary>
    /// A new, empty conversation whose full-attention keys and values spill to flash in <paramref name="spillDirectory"/>,
    /// so its memory grows past <paramref name="capacity"/> tokens held in RAM (the indexed mind's attention on the SSD).
    /// The state is disposed to let the flash go.
    /// </summary>
    public ModelState NewState(int capacity, string spillDirectory) =>
        new(Config, Math.Min(capacity, Config.ContextLength), KvCompressionMode.Off, TurboQuantForm.Mse, spillDirectory);

    /// <summary>Whether the file carries a multi-token-prediction head (Bonsai 2's PQ2_0-MTP files).</summary>
    public bool HasMtp => _mtp is not null;

    /// <summary>
    /// Reads an MTP head (blk.{n_layer}) from <paramref name="mtpFile"/> - a sibling file that packs the SAME trunk as
    /// this one (a Bonsai 2 PQ2_0-MTP file beside this trunk's PTQ1_0) - and drafts with it, so a streamed trunk whose own
    /// file carries no head can still draft for itself. The head's weights are trained on this trunk's hidden states; the
    /// two trunks must be the same model, which the caller proves. <paramref name="mtpFile"/> must outlive this model (its
    /// bytes stay mapped). Throws if this model already has a head, if the file carries none, or if its shape differs.
    /// </summary>
    public void AttachMtp(GgufFile mtpFile)
    {
        ArgumentNullException.ThrowIfNull(mtpFile);
        if (_mtp is not null) throw new InvalidOperationException("This model already has an MTP head.");
        if (!ModelConfig.HasMtpHead(mtpFile)) throw new ArgumentException("The file carries no MTP head (no nextn_predict_layers).", nameof(mtpFile));
        var theirs = ModelConfig.FromGguf(mtpFile);
        if (theirs.Embedding != Config.Embedding || theirs.Layers != Config.Layers || theirs.Heads != Config.Heads
            || theirs.KvHeads != Config.KvHeads || theirs.HeadDim != Config.HeadDim || theirs.FeedForward != Config.FeedForward
            || theirs.Vocabulary != Config.Vocabulary)
            throw new ArgumentException("The MTP file's trunk is a different shape from this model's; its head would not fit.", nameof(mtpFile));
        _mtp = new MtpHead(mtpFile, Config, Config.Layers);
    }

    /// <summary>A new, empty key/value cache for the MTP head, up to <paramref name="capacity"/> positions.</summary>
    public MtpState NewMtpState(int capacity)
    {
        if (_mtp is null) throw new InvalidOperationException("This model has no MTP head.");
        return new MtpState(Config, Math.Min(capacity, Config.ContextLength));
    }

    /// <summary>
    /// Runs the MTP head at <paramref name="position"/> on <paramref name="token"/> and
    /// <paramref name="previous"/> - the h_nextn of the position before it, from the trunk (or, while
    /// drafting further ahead, from the head itself) - as the fork's qwen35 MTP graph does: the
    /// token's embedding and the hidden state normed and joined, eh_proj, one full-attention block
    /// over the head's own cache, its norm and the tied head. The head's keys and values at the
    /// position are written (or written again) into <paramref name="mtp"/>.
    /// </summary>
    /// <param name="token">The token at the position.</param>
    /// <param name="previous">The hidden state of the position before.</param>
    /// <param name="mtp">The head's cache.</param>
    /// <param name="position">Where the token is.</param>
    /// <param name="logits">When given, the head's logits: its guess at the token after the next.</param>
    /// <param name="hidden">When given, the head's own h_nextn, for drafting one further.</param>
    public void ForwardMtp(int token, ReadOnlySpan<float> previous, MtpState mtp, int position, Span<float> logits = default, Span<float> hidden = default)
    {
        var m = _mtp ?? throw new InvalidOperationException("This model has no MTP head.");
        ArgumentNullException.ThrowIfNull(mtp);
        var c = Config;
        var e = c.Embedding;
        if ((uint)token >= (uint)c.Vocabulary) throw new ArgumentOutOfRangeException(nameof(token), token, $"The vocabulary holds {c.Vocabulary}.");
        if (previous.Length != e) throw new ArgumentException($"The hidden state takes {e} values.", nameof(previous));
        if ((uint)position >= (uint)mtp.Capacity) throw new ArgumentOutOfRangeException(nameof(position), position, $"The MTP cache holds {mtp.Capacity}.");
        if (logits.Length != 0 && logits.Length != c.Vocabulary) throw new ArgumentException($"Logits take {c.Vocabulary} values.", nameof(logits));
        if (hidden.Length != 0 && hidden.Length != e) throw new ArgumentException($"The hidden state takes {e} values.", nameof(hidden));

        var started = Stopwatch.GetTimestamp();
        Embed(token, m.Embedded);
        RmsNorm(m.Embedded, m.ENorm, m.Concat.AsSpan(0, e), c.RmsEps);
        RmsNorm(previous, m.HNorm, m.Concat.AsSpan(e, e), c.RmsEps);
        m.Wide.Quantize(m.Concat);
        m.EhProj.MatVec(m.Wide, m.Cur, _pool);
        m.Cur.CopyTo(m.Residual, 0);

        RmsNorm(m.Cur, m.AttnNorm, m.Normed, c.RmsEps);
        m.Narrow.Quantize(m.Normed);
        m.Q.MatVec(m.Narrow, m.Qg, _pool);
        m.K.MatVec(m.Narrow, _k, _pool);
        m.V.MatVec(m.Narrow, _v, _pool);
        // The head drafts text: its rotary position is the cell's (a conversation with a picture in it
        // places text further on - the head's drafts there may miss, and the trunk decides).
        RopeAngles(position, position, position);
        QueriesAndKeys(m.Qg, m.QNorm, m.KNorm);
        AttendFp16(mtp.Keys, mtp.Values, position);
        m.Heads.Quantize(_attn);
        m.Output.MatVec(m.Heads, m.Out, _pool);
        for (var i = 0; i < e; i++) m.Cur[i] = m.Out[i] + m.Residual[i];

        m.Cur.CopyTo(m.Residual, 0);
        RmsNorm(m.Cur, m.PostNorm, m.Normed, c.RmsEps);
        m.Narrow.Quantize(m.Normed);
        m.FfnGate.MatVec(m.Narrow, m.Ffn, _pool);
        m.FfnUp.MatVec(m.Narrow, m.Up, _pool);
        for (var i = 0; i < m.Ffn.Length; i++) m.Ffn[i] = Silu(m.Ffn[i]) * m.Up[i];
        m.Hidden.Quantize(m.Ffn);
        m.FfnDown.MatVec(m.Hidden, m.Out, _pool);
        for (var i = 0; i < e; i++) m.Cur[i] = m.Out[i] + m.Residual[i];

        RmsNorm(m.Cur, m.HeadNorm ?? _outputNorm, _h, c.RmsEps);
        if (hidden.Length != 0) _h.CopyTo(hidden);
        if (logits.Length != 0) ScoreHead(Prepare(_h, HeadTable.Input), logits);
        _tMtp += Stopwatch.GetTimestamp() - started;
    }

    private long _tMtp;

    /// <summary>The time the MTP head has taken since the last call, and the count starts again.</summary>
    public TimeSpan TakeMtpTime()
    {
        var time = TimeSpan.FromSeconds((double)_tMtp / Stopwatch.Frequency);
        _tMtp = 0;
        return time;
    }

    /// <summary>The time the Forward calls since the last call took, by part; the count starts again.</summary>
    public ForwardTimes TakeTimes()
    {
        var times = new ForwardTimes(_tokens, Elapsed(_tTotal), Elapsed(_tTables), Elapsed(_tProducts),
            Elapsed(_tRecurrence), Elapsed(_tAttention), Elapsed(_tHead),
            _faultsKnown ? _faultsMajor : -1, _faultsKnown ? _faultsMinor : -1);
        _tTotal = _tTables = _tProducts = _tRecurrence = _tAttention = _tHead = 0;
        _tokens = 0;
        _faultsMinor = _faultsMajor = 0;
        _faultsKnown = false;
        return times;

        static TimeSpan Elapsed(long ticks) => TimeSpan.FromSeconds((double)ticks / Stopwatch.Frequency);
    }

    /// <summary>
    /// Runs <paramref name="token"/> at the state's next position. When <paramref name="logits"/> is
    /// given (one value per vocabulary token) it receives the next-token logits; leave it empty for
    /// a prompt token whose logits nobody reads, and the head is not run. When
    /// <paramref name="nextn"/> is given (one value per embedding dimension) it receives the final
    /// hidden state after the output norm - what the fork calls h_nextn, the MTP head's input.
    /// </summary>
    public void Forward(int token, ModelState state, Span<float> logits = default, Span<float> nextn = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        var c = Config;
        if ((uint)token >= (uint)c.Vocabulary) throw new ArgumentOutOfRangeException(nameof(token), token, $"The vocabulary holds {c.Vocabulary}.");
        Check(state, logits);
        CheckFfn();
        if (nextn.Length != 0 && nextn.Length != c.Embedding) throw new ArgumentException($"The hidden state takes {c.Embedding} values.", nameof(nextn));

        var started = Stopwatch.GetTimestamp();
        Embed(token, _x);
        var p = state.RopePosition;
        Step(state, p, p, p, logits, nextn, started);
        state.RopePosition = p + 1;
    }

    /// <summary>
    /// Runs token <paramref name="index"/> of an image - its tokens row by row over a grid of
    /// <paramref name="columns"/> x <paramref name="rows"/>, each <paramref name="embedding"/> taken
    /// as the input in place of a token's row - at the state's next position, placed as the fork
    /// places image tokens (mtmd_image_tokens_get_decoder_pos): from p, where the image starts,
    /// (t, h, w) = (p, p + row, p + column). After its last token the next text sits at
    /// p + max(columns, rows). Logits as <see cref="Forward(int, ModelState, Span{float}, Span{float})"/>.
    /// </summary>
    public void ForwardImageToken(ReadOnlySpan<float> embedding, int index, int columns, int rows, ModelState state, Span<float> logits = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        var c = Config;
        if (embedding.Length != c.Embedding) throw new ArgumentException($"An image token is {c.Embedding} values, not {embedding.Length}.", nameof(embedding));
        if (columns <= 0 || rows <= 0) throw new ArgumentOutOfRangeException(nameof(columns), $"A grid of {columns}x{rows} holds no tokens.");
        if ((uint)index >= (uint)(columns * rows)) throw new ArgumentOutOfRangeException(nameof(index), index, $"The image holds {columns * rows} tokens.");
        Check(state, logits);
        CheckFfn();

        var started = Stopwatch.GetTimestamp();
        embedding.CopyTo(_x); // the primal basis already: the Hadamard turn belongs to the token table alone
        var p = state.RopePosition; // where the image starts, until its last token has run
        Step(state, p, p + index / columns, p + index % columns, logits, default, started);
        if (index == columns * rows - 1) state.RopePosition = p + Math.Max(columns, rows);
    }

    /// <summary>
    /// Runs several of an image's tokens at the state's next positions, each placed as <see cref="ForwardImageToken"/> places
    /// it and with its result to the last bit, but layer by layer: every product reads its weights once for all of them
    /// (<see cref="ForwardBatch"/>).
    /// </summary>
    /// <remarks>
    /// A PHOTO IS 256 TOKENS, AND THEY WENT IN ONE AT A TIME (2026-12-17) where words are read eight together - and on a device
    /// that streams its layers from flash, every one of them was a pass over all the layers.
    /// </remarks>
    /// <param name="embeddings">The tokens' values, one token after another.</param>
    /// <param name="first">The first one's place in the image.</param>
    /// <param name="columns">The image's tokens across.</param>
    /// <param name="rows">The image's tokens down.</param>
    /// <param name="state">The state they extend.</param>
    /// <param name="logits">Per token: its next-token logits, or null when nobody reads them.</param>
    public void ForwardImageBatch(ReadOnlySpan<float> embeddings, int first, int columns, int rows, ModelState state, IReadOnlyList<float[]?> logits)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(logits);
        var c = Config;
        if (embeddings.Length % c.Embedding != 0) throw new ArgumentException($"Image tokens are {c.Embedding} values each; {embeddings.Length} is not whole tokens.", nameof(embeddings));
        var n = embeddings.Length / c.Embedding;
        if (n == 0) return;
        if (columns <= 0 || rows <= 0) throw new ArgumentOutOfRangeException(nameof(columns), $"A grid of {columns}x{rows} holds no tokens.");
        if (first < 0 || first + n > columns * rows) throw new ArgumentOutOfRangeException(nameof(first), first, $"The image holds {columns * rows} tokens.");
        if (logits.Count != n) throw new ArgumentException("One logits slot per token.", nameof(logits));
        if (state.Position + n > state.Capacity) throw new InvalidOperationException($"The state holds {state.Capacity} tokens; {n} more do not fit.");
        CheckFfn();

        var started = Stopwatch.GetTimestamp();
        var faults = PageFaults.Now();
        var b = Batch(n);
        var p = state.RopePosition; // where the image starts, until its last token has run
        for (var i = 0; i < n; i++)
        {
            embeddings.Slice(i * c.Embedding, c.Embedding).CopyTo(b.X[i]);
            b.Place[i] = (p, p + (first + i) / columns, p + (first + i) % columns);
        }
        RunBatch(b, n, state, logits, null, started, faults);
        if (first + n == columns * rows) state.RopePosition = p + Math.Max(columns, rows);
    }

    private void Check(ModelState state, Span<float> logits)
    {
        if (state.Position >= state.Capacity && state.Spill is null) throw new InvalidOperationException($"The state holds {state.Capacity} tokens and is full.");
        if (logits.Length != 0 && logits.Length != Config.Vocabulary) throw new ArgumentException($"Logits take {Config.Vocabulary} values.", nameof(logits));
    }

    /// <summary>
    /// Handed each layer's output - the residual after its feed-forward, the fork's "l_out" - as a
    /// single token runs (Forward), for the per-layer checksums the plan holds the engine to
    /// (S0, LayerChecksumTests). Null in the engine itself.
    /// </summary>
    internal Action<int, float[]>? LayerOutput { get; set; }

    // One position through every layer, its input in _x and its rotary position (t, h, w); then the
    // head when logits (or the MTP head's input, h_nextn) are wanted.
    private void Step(ModelState state, int t, int h, int w, Span<float> logits, Span<float> nextn, long started)
    {
        var c = Config;
        var faults = PageFaults.Now();
        RopeAngles(t, h, w);
        for (var il = 0; il < c.Layers; il++)
        {
            // A STOP BEFORE EACH LAYER OF ONE TOKEN TOO (2026-12-12), as a batch has: on StarDust a token is two and a half
            // seconds, and a cancelled prompt read a token at a time waited for the whole of each. The caller goes back to a
            // whole point (ManagedChatGenerator.Unwind).
            if (Interrupt?.Invoke() == true) throw Stopped(started, faults, "The pass was asked to stop.");
            if (_skip is { } skip && skip[il])
            {
                // A SKIPPED LAYER: the thought passes through unchanged. Lossless where the layer adds nothing.
                LayerOutput?.Invoke(il, _x);
                continue;
            }
            ReadAhead?.Computing(il, _skip);
            var layer = _layers[il];
            Bind(il);
            try
            {
                RmsNorm(_x, layer.AttnNorm, _h, c.RmsEps);
                if (c.IsRecurrent(il)) DeltaNet(il, layer, state);
                else Attention(il, layer, state);
                Add(_x, _mixOut);

                RmsNorm(_x, layer.PostNorm, _h, c.RmsEps);
                FeedForward(il, layer);
                Add(_x, _ffnOut);
            }
            finally
            {
                Unbind(il);
            }
            LayerOutput?.Invoke(il, _x);
        }
        state.Position++;

        if (logits.Length != 0 || nextn.Length != 0)
        {
            var head = Stopwatch.GetTimestamp();
            RmsNorm(_x, _outputNorm, _h, c.RmsEps);
            if (nextn.Length != 0) _h.CopyTo(nextn);
            if (logits.Length != 0) ScoreHead(Prepare(_h, HeadTable.Input), logits, _h);
            _tHead += Stopwatch.GetTimestamp() - head;
        }
        _tTotal += Stopwatch.GetTimestamp() - started;
        _tokens++;
        CountFaults(faults);
    }

    // A PASS STOPPED PART-WAY COUNTS ITS TIME AND ITS FAULTS, BUT NO TOKEN (2026-12-15). On StarDust the read-ahead's cold
    // run hit its deadline while the answer read, and nothing said where that pass's five minutes had gone: a pass added its
    // time and its page faults only once it finished. The stop that ends it says so now, and it goes out as before.
    private OperationCanceledException Stopped(long started, (long Minor, long Major)? faults, string why)
    {
        _tTotal += Stopwatch.GetTimestamp() - started;
        CountFaults(faults);
        return new OperationCanceledException(why);
    }

    // The faults since `before`, added to the count TakeTimes hands out.
    private void CountFaults((long Minor, long Major)? before)
    {
        if (before is not { } was || PageFaults.Now() is not { } now) return;
        _faultsMinor += now.Minor - was.Minor;
        _faultsMajor += now.Major - was.Major;
        _faultsKnown = true;
    }

    // The table the head scores with: its own (untied), else the embedding table read forward (tied).
    private TernaryMatrix HeadTable => _output ?? _embedding;

    /// <summary>Whether the output head is a table of its own (output.weight) rather than the embedding table read forward.</summary>
    public bool UntiedHead => _output is not null;

    // THE HEAD: the whole table read forward (tied) or its own table (untied), or only the rows of the turn's surface
    // (Head) - each chunk's rows through the same kernel and tables, their scores sent to their tokens, every other
    // token -inf. A row is summed block by block in the same order either way, so a token in the surface
    // gets the whole table's logit to the bit.
    private void ScoreHead(InputTables tables, Span<float> logits) => ScoreHead(tables, logits, default);

    private void ScoreHead(InputTables tables, Span<float> logits, ReadOnlySpan<float> query)
    {
        var head = Head;
        var fits = head is not null && head.Layout == (_paired ? HeadLayout.Paired : HeadLayout.Rows);
        if (!fits)
        {
            if (HeadFromStore)
                throw new InvalidOperationException(head is null
                    ? "This model's head is read from its store on flash: a turn sets Head before it asks for logits."
                    : $"The head's rows are {head.Layout}, and this model computes {(_paired ? "paired" : "rows")}.");
            HeadTable.MatVec(tables, logits, _pool);
            return;
        }
        logits.Fill(float.NegativeInfinity);
        if (_headScores.Length < head!.MostRows) _headScores = new float[head.MostRows];

        // THE OUTPUT STEP AS A SEARCH: the thought's likeliest chunks only, every other token left -inf.
        if (HeadSearch is { } search && query.Length >= Config.Embedding)
        {
            search.Candidates(query, _searchChunks);
            foreach (var ci in _searchChunks)
            {
                head.Chunk(ci, out var rows, out var scales, out var tokens);
                ScoreChunk(rows, scales, tokens, tables, logits);
            }
            return;
        }
        for (var chunk = 0; chunk < head.ChunkCount; chunk++)
        {
            head.Chunk(chunk, out var rows, out var scales, out var tokens);
            ScoreChunk(rows, scales, tokens, tables, logits);
        }
    }

    // SEVERAL POSITIONS FROM ONE READ OF THE HEAD'S ROWS: chunk by chunk, every position scored on the chunk in hand. A
    // head read from flash as it is scored (HeadStream) reads its rows once for a checked batch, not once a position.
    // Each position has tables of its own, built as Prepare builds them, so its logits are ScoreHead's to the bit.
    private void ScoreHeads(float[][] inputs, int heads, float[][] outputs)
    {
        var head = Head;
        if (heads == 1 || head is null || head.Layout != (_paired ? HeadLayout.Paired : HeadLayout.Rows))
        {
            for (var j = 0; j < heads; j++) ScoreHead(Prepare(inputs[j], HeadTable.Input), outputs[j]);
            return;
        }
        if (_headTables.Length < heads)
        {
            var grown = new InputTables[heads];
            _headTables.CopyTo(grown, 0);
            for (var j = _headTables.Length; j < heads; j++) grown[j] = new InputTables(Config.Embedding, Packing, _paired);
            _headTables = grown;
        }
        for (var j = 0; j < heads; j++)
        {
            PrepareInto(_headTables[j], inputs[j], HeadTable.Input);
            outputs[j].AsSpan().Fill(float.NegativeInfinity);
        }
        if (_headScores.Length < head.MostRows) _headScores = new float[head.MostRows];
        for (var chunk = 0; chunk < head.ChunkCount; chunk++)
        {
            head.Chunk(chunk, out var rows, out var scales, out var tokens);
            for (var j = 0; j < heads; j++) ScoreChunk(rows, scales, tokens, _headTables[j], outputs[j]);
        }
    }

    // One chunk of the head's rows through the kernel, its scores sent to their tokens.
    private void ScoreChunk(ReadOnlySpan<byte> rows, ReadOnlySpan<float> scales, ReadOnlySpan<int> tokens, InputTables tables, Span<float> logits)
    {
        var scores = _headScores.AsSpan(0, tokens.Length);
        if (_paired) _headView.MatVec(rows, scales, tokens.Length, Config.Embedding, tables.Pair, scores, _pool);
        else if (Packing == GgmlType.PQ2_0)
        {
            if (_pool is null) tables.Pq2.MatVec(rows, scales, scores);
            else tables.Pq2.MatVec(rows, scales, scores, _pool);
        }
        else if (_pool is null) tables.Ptq1.MatVec(rows, scales, scores);
        else tables.Ptq1.MatVec(rows, scales, scores, _pool);
        for (var i = 0; i < tokens.Length; i++)
        {
            var token = tokens[i];
            if (token >= 0) logits[token] = scores[i];
        }
    }

    /// <summary>
    /// Runs <paramref name="tokens"/> at the state's next positions, as <see cref="Forward"/> would run
    /// them one after another, but layer by layer: every product reads its weights once for all of
    /// them. Each token's results equal its own Forward's to the last bit - the per-token steps are
    /// the same code in the same order, and the products sum each row as the single product does.
    /// </summary>
    /// <param name="tokens">The tokens, in order.</param>
    /// <param name="state">The state they extend.</param>
    /// <param name="logits">Per token: its next-token logits, or null when nobody reads them.</param>
    /// <param name="nextn">Per token: its h_nextn (see <see cref="Forward"/>), or null.</param>
    public void ForwardBatch(ReadOnlySpan<int> tokens, ModelState state, IReadOnlyList<float[]?> logits, IReadOnlyList<float[]?>? nextn = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(logits);
        var c = Config;
        var n = tokens.Length;
        if (n == 0) return;
        if (logits.Count != n || (nextn is not null && nextn.Count != n)) throw new ArgumentException("One logits (and h) slot per token.");
        if (state.Position + n > state.Capacity) throw new InvalidOperationException($"The state holds {state.Capacity} tokens; {n} more do not fit.");
        CheckFfn();
        foreach (var token in tokens)
            if ((uint)token >= (uint)c.Vocabulary) throw new ArgumentOutOfRangeException(nameof(tokens), token, $"The vocabulary holds {c.Vocabulary}.");

        var started = Stopwatch.GetTimestamp();
        var faults = PageFaults.Now();
        var b = Batch(n);
        var rope = state.RopePosition; // text: each token one further, as Forward places it
        for (var i = 0; i < n; i++)
        {
            Embed(tokens[i], b.X[i]);
            b.Place[i] = (rope + i, rope + i, rope + i);
        }
        RunBatch(b, n, state, logits, nextn, started, faults);
        state.RopePosition = rope + n;
    }

    // The batch's n tokens, their inputs in b.X and their rotary places in b.Place, through every layer and - for those whose
    // logits or h_nextn are wanted - the head. The state stands after them; where the next token turns is the caller's to say.
    private void RunBatch(BatchBuffers b, int n, ModelState state, IReadOnlyList<float[]?> logits, IReadOnlyList<float[]?>? nextn, long started, (long Minor, long Major)? faults)
    {
        var c = Config;
        var position = state.Position;
        for (var il = 0; il < c.Layers; il++)
        {
            // WORK THAT STANDS ASIDE (the indexing queue's Watch): asked before each layer, so whoever is waiting for the
            // engine waits a layer of this batch, not the pass.
            if (Interrupt?.Invoke() == true) throw Stopped(started, faults, "The batch was asked to stand aside.");
            if (_skip is { } skip && skip[il]) continue;   // a skipped layer adds nothing to any of the batch's thoughts
            ReadAhead?.Computing(il, _skip);
            var layer = _layers[il];
            // A LAYER READ FROM FLASH ONCE FOR THE WHOLE BATCH: every token of it computes on the same tiles.
            Bind(il);
            try
            {
                for (var i = 0; i < n; i++) RmsNorm(b.X[i], layer.AttnNorm, b.H[i], c.RmsEps);
                if (c.IsRecurrent(il))
                {
                    Products(b.H, n, layer.Qkv!.Input, (layer.Qkv!, b.Qkv), (layer.Z!, b.Z));
                    // A CHECKED BATCH STEPS THIS LAYER ASIDE: on a copy of its state, the inputs kept for the tokens kept.
                    var (convState, ssmState) = _recording > 0 ? Aside(state, il) : (state.Conv[il], state.Ssm[il]);
                    for (var i = 0; i < n; i++)
                    {
                        b.H[i].CopyTo(_h, 0);
                        b.Qkv[i].CopyTo(_qkv, 0);
                        b.Z[i].CopyTo(_z, 0);
                        if (i < _recording) KeepInputs(il, i);
                        DeltaCore(layer, convState, ssmState);
                        _o.CopyTo(b.O[i], 0);
                    }
                    Products(b.O, n, layer.SsmOut!.Input, (layer.SsmOut!, b.Mix));
                }
                else
                {
                    Products(b.H, n, layer.Q!.Input, (layer.Q!, b.Qg), (layer.K!, b.K), (layer.V!, b.V));
                    for (var i = 0; i < n; i++)
                    {
                        b.Qg[i].CopyTo(_qg, 0);
                        b.K[i].CopyTo(_k, 0);
                        b.V[i].CopyTo(_v, 0);
                        RopeAngles(b.Place[i].T, b.Place[i].H, b.Place[i].W);
                        AttentionCore(il, layer, state, position + i);
                        _attn.CopyTo(b.Attn[i], 0);
                    }
                    Products(b.Attn, n, layer.Output!.Input, (layer.Output!, b.Mix));
                }
                for (var i = 0; i < n; i++)
                {
                    Add(b.X[i], b.Mix[i]);
                    RmsNorm(b.X[i], layer.PostNorm, b.H[i], c.RmsEps);
                }
                if (Index is { } index && layer.FfnDown.Pair is null)
                {
                    // THE INDEX SERVES THE WHOLE KNOWLEDGE LAYER: each word in full before the next, since one read buffer
                    // backs the pieces - its group's gate, up and down, every other neuron zero. The words a group at a
                    // time (Grouped), so each piece is read once for the batch; what Watch records, in the words' order.
                    var order = Grouped(index, il, b, n);
                    for (var k = 0; k < n; k++)
                    {
                        var i = order[k];
                        var piece = index.Piece(il, (int)(b.Keys[k] / n));
                        IndexedScatter(piece, Prepare(b.H[i], layer.FfnGate.Input).Pair, b.Gate[i], b.Up[i]);
                        Gate(b.Gate[i], b.Up[i]);
                        piece.Down.Project(b.Gate[i], piece.Neurons, b.Mix[i]);
                    }
                    for (var i = 0; i < n; i++)
                    {
                        RecordGroups(il, b.Gate[i]);
                        Watch?.Record(il, b.H[i], b.Gate[i]);
                    }
                }
                else
                {
                    if (Index is { } served)
                    {
                        var order = Grouped(served, il, b, n);
                        for (var k = 0; k < n; k++)
                        {
                            var i = order[k];
                            IndexedScatter(served.Piece(il, (int)(b.Keys[k] / n), down: false), Prepare(b.H[i], layer.FfnGate.Input).Pair, b.Gate[i], b.Up[i]);
                        }
                    }
                    else
                        Products(b.H, n, layer.FfnGate.Input, (layer.FfnGate, b.Gate), (layer.FfnUp, b.Up));
                    for (var i = 0; i < n; i++)
                    {
                        Gate(b.Gate[i], b.Up[i]);
                        RecordGroups(il, b.Gate[i]);
                        Watch?.Record(il, b.H[i], b.Gate[i]);
                    }
                    Products(b.Gate, n, layer.FfnDown.Input, (layer.FfnDown, b.Mix));
                }
                for (var i = 0; i < n; i++) Add(b.X[i], b.Mix[i]);
            }
            finally
            {
                Unbind(il);
            }
        }
        state.Position += n;

        var head = Stopwatch.GetTimestamp();
        var heads = 0;
        for (var i = 0; i < n; i++)
        {
            if (logits[i] is null && nextn?[i] is null) continue;
            RmsNorm(b.X[i], _outputNorm, b.H[i], c.RmsEps);
            if (nextn?[i] is { } h) b.H[i].CopyTo(h, 0);
            if (logits[i] is not null) b.Head[heads++] = i;
        }
        if (heads > 0)
        {
            var inputs = new float[heads][];
            var outputs = new float[heads][];
            for (var j = 0; j < heads; j++)
            {
                inputs[j] = b.H[b.Head[j]];
                outputs[j] = logits[b.Head[j]]!;
                if (outputs[j].Length != c.Vocabulary) throw new ArgumentException($"Logits take {c.Vocabulary} values.", nameof(logits));
            }
            if (Head is not null || HeadFromStore)
            {
                ScoreHeads(inputs, heads, outputs);
            }
            else
            {
                Products(inputs, heads, HeadTable.Input, (HeadTable, outputs));
            }
        }
        _tHead += Stopwatch.GetTimestamp() - head;
        _tTotal += Stopwatch.GetTimestamp() - started;
        _tokens += n;
        CountFaults(faults);
    }

    // ---- the batch's buffers and products ----

    // THE BATCH'S WORDS A GROUP AT A TIME at layer il: each word's group - its thought - asked of the index once, and the
    // words ordered by it, then by place, so a piece read from flash serves every word of the batch that wants it before the
    // next is read: one read a prompt, not one a word (on the P30 on 2026-11-15, 32 words read one list's pieces 32 times
    // over, 20.7 GB). b.Keys[k] / n is the k-th word's group. Each word computes on its own buffers, so the order changes
    // nothing it computes.
    private static ReadOnlySpan<int> Grouped(IndexedFeedForward index, int il, BatchBuffers b, int n)
    {
        for (var i = 0; i < n; i++)
        {
            b.Keys[i] = (long)index.GroupOf(il, b.H[i], word: i) * n + i;
            b.Order[i] = i;
        }
        Array.Sort(b.Keys, b.Order, 0, n);
        return b.Order.AsSpan(0, n);
    }

    private BatchBuffers? _batch;

    private BatchBuffers Batch(int n)
    {
        if (_batch is null || _batch.Size < n) _batch = new BatchBuffers(Config, Math.Max(n, _batch?.Size ?? 0));
        return _batch;
    }

    // Per-token working buffers for ForwardBatch, sized for the largest batch seen.
    private sealed class BatchBuffers
    {
        public BatchBuffers(ModelConfig c, int size)
        {
            Size = size;
            float[][] Rows(int width)
            {
                var rows = new float[size][];
                for (var i = 0; i < size; i++) rows[i] = new float[width];
                return rows;
            }
            X = Rows(c.Embedding);
            H = Rows(c.Embedding);
            Qkv = Rows(c.ConvChannels);
            Z = Rows(c.SsmInner);
            O = Rows(c.SsmInner);
            Qg = Rows(2 * c.Heads * c.HeadDim);
            K = Rows(c.KvHeads * c.HeadDim);
            V = Rows(c.KvHeads * c.HeadDim);
            Attn = Rows(c.Heads * c.HeadDim);
            Mix = Rows(c.Embedding);
            Gate = Rows(c.FeedForward);
            Up = Rows(c.FeedForward);
            Head = new int[size];
            Keys = new long[size];
            Order = new int[size];
            Place = new (int, int, int)[size];
        }

        public int Size { get; }
        public float[][] X { get; }
        public float[][] H { get; }
        public float[][] Qkv { get; }
        public float[][] Z { get; }
        public float[][] O { get; }
        public float[][] Qg { get; }
        public float[][] K { get; }
        public float[][] V { get; }
        public float[][] Attn { get; }
        public float[][] Mix { get; }
        public float[][] Gate { get; }
        public float[][] Up { get; }
        public int[] Head { get; }
        public long[] Keys { get; }   // the index's words in the order it serves them: group, then place (Grouped)
        public int[] Order { get; }
        public (int T, int H, int W)[] Place { get; }   // each token's rotary position: the same three for a word
    }

    // The products of several weights that read the same activations, for each of the first n
    // inputs: each input turned and quantised once, its tables shared by every weight that reads it.
    // PQ2_0 builds one table per input and walks each weight once for all of them (Pq2BatchLut);
    // PTQ1_0 walks a weight once for as many as fill the lanes (Ptq1PairBatch), and runs the rest one
    // after another through its own tables.
    private void Products(float[][] inputs, int n, InputTransform? transform, params (TernaryMatrix Matrix, float[][] Outputs)[] products)
    {
        var started = Stopwatch.GetTimestamp();
        if (Packing == GgmlType.PQ2_0 && n > 1 && _inputs.ContainsKey(inputs[0].Length))
        {
            var batch = BatchTables(inputs[0].Length, n);
            for (var i = 0; i < n; i++)
            {
                var tables = _inputs[inputs[i].Length];
                if (transform is null) inputs[i].AsSpan(0, tables.Turned.Length).CopyTo(tables.Turned);
                else transform.Apply(inputs[i], tables.Turned);
                batch.Quantize(i, tables.Turned);
            }
            batch.Build(n, _pool);
            _tTables += Stopwatch.GetTimestamp() - started;
            var multiplied = Stopwatch.GetTimestamp();
            foreach (var (matrix, outputs) in products) matrix.MatVec(batch, n, outputs, _pool);
            _tProducts += Stopwatch.GetTimestamp() - multiplied;
            return;
        }

        var first = 0;
        for (; _paired && n - first >= LanesPayFrom; first += Ptq1PairBatch.Lanes)
        {
            var count = Math.Min(Ptq1PairBatch.Lanes, n - first);
            var lanes = Lanes(inputs[first].Length);
            var turning = Stopwatch.GetTimestamp();
            _laneWork.Set(lanes, inputs, first, count, transform);
            try
            {
                if (_pool is null) _laneWork.Execute(0, 1);
                else _pool.Run(_laneWork);
            }
            finally
            {
                _laneWork.Clear();
            }
            _tTables += Stopwatch.GetTimestamp() - turning;

            var multiplied = Stopwatch.GetTimestamp();
            foreach (var (matrix, outputs) in products) matrix.Pair!.MatVec(lanes.Batch, count, outputs, _pool, first);
            _tProducts += Stopwatch.GetTimestamp() - multiplied;
        }

        for (var i = first; i < n; i++)
        {
            var tables = Tables(inputs[i], transform);
            foreach (var (matrix, outputs) in products) Product(matrix, tables, outputs[i]);
        }
    }

    /// <summary>Tokens read together at most: what a pass of the lanes takes, so a question can stop them soon.</summary>
    public const int ReadTogether = Ptq1PairBatch.Lanes;

    // WHERE A PASS OF THE LANES BEGINS TO PAY. A pass costs the same however few lanes it fills, and a token
    // through the lanes cost 46 ms of products on the P30 on 2026-11-06 against 59 ms on its own.
    private const int LanesPayFrom = 7;

    /// <summary>Takes the vector kernel's path where the runtime has none, for a test.</summary>
    internal static bool PairedForTest { get; set; }

    private LaneTables Lanes(int width)
    {
        if (!_lanes.TryGetValue(width, out var tables))
            _lanes[width] = tables = new LaneTables(width, Math.Max(1, _pool?.Threads ?? 1));
        return tables;
    }

    // What the lanes read at one width, and each thread's room to turn and quantise an input in.
    private sealed class LaneTables
    {
        public LaneTables(int width, int workers)
        {
            Batch = new Ptq1PairBatch(width, workers);
            Turned = new float[workers][];
            Quantised = new Q8Activations[workers];
            for (var i = 0; i < workers; i++)
            {
                Turned[i] = new float[width];
                Quantised[i] = new Q8Activations(width);
            }
        }

        public Ptq1PairBatch Batch { get; }

        public float[][] Turned { get; }

        public Q8Activations[] Quantised { get; }
    }

    // A batch's inputs into its lanes, one to whichever thread is free.
    private sealed class LaneWork : WorkerPool.IWork
    {
        private LaneTables? _tables;
        private float[][]? _inputs;
        private InputTransform? _transform;
        private int _first;
        private int _count;
        private int _next;

        public void Set(LaneTables tables, float[][] inputs, int first, int count, InputTransform? transform)
        {
            _tables = tables;
            _inputs = inputs;
            _first = first;
            _count = count;
            _transform = transform;
            _next = 0;
        }

        public void Clear()
        {
            _tables = null;
            _inputs = null;
            _transform = null;
        }

        public void Execute(int worker, int workers)
        {
            var tables = _tables!;
            var turned = tables.Turned[worker];
            var quantised = tables.Quantised[worker];
            int lane;
            while ((lane = Interlocked.Increment(ref _next) - 1) < _count)
            {
                var input = _inputs![_first + lane];
                if (_transform is null) input.AsSpan(0, turned.Length).CopyTo(turned);
                else _transform.Apply(input, turned);
                quantised.Quantize(turned);
                tables.Batch.Set(lane, quantised);
            }
        }
    }

    private readonly Dictionary<int, Pq2BatchLut> _batchTables = [];

    private Pq2BatchLut BatchTables(int width, int n)
    {
        if (!_batchTables.TryGetValue(width, out var tables) || tables.Inputs < n)
            _batchTables[width] = tables = new Pq2BatchLut(width, Math.Max(n, tables?.Inputs ?? 0));
        return tables;
    }

    // ---- the parts of a token ----

    // The embedding row, dequantised (weight * scale, as the fork's dequantize_row does) and turned
    // back: h = s * (H z).
    private void Embed(int token, Span<float> x)
    {
        var pq2 = Packing == GgmlType.PQ2_0;
        var blockBytes = pq2 ? Pq2.BlockBytes : Ptq1.BlockBytes;
        var blocks = Config.Embedding / Ptq1.BlockWeights;
        var rowBytes = blocks * blockBytes;
        var row = _embedding.Bytes.Slice(token * rowBytes, rowBytes);
        for (var b = 0; b < blocks; b++)
        {
            var block = row.Slice(b * blockBytes, blockBytes);
            float scale;
            if (pq2)
            {
                Pq2.DecodeScalar(block, _weights);
                scale = Pq2.Scale(block);
            }
            else
            {
                Ptq1.DecodeScalar(block, _weights);
                scale = Ptq1.Scale(block);
            }
            for (var i = 0; i < Ptq1.BlockWeights; i++) x[b * Ptq1.BlockWeights + i] = _weights[i] * scale;
        }
        if (_hadamard is { InvertsEmbedding: true }) _hadamard.InvertLookup(x);
    }

    private void DeltaNet(int il, Layer layer, ModelState state)
    {
        var lut = Tables(_h, layer.Qkv!.Input);
        Product(layer.Qkv, lut, _qkv);
        Product(layer.Z!, lut, _z);
        DeltaCore(il, layer, state);
        Product(layer.SsmOut!, Tables(_o, layer.SsmOut!.Input), _mixOut);
    }

    // A CHECKED BATCH STEPS THE RECURRENCE ASIDE (Speculator): while recording, each DeltaNet layer runs the batch's tokens
    // on a scratch copy of its own state - one layer's worth, reused layer after layer - and keeps the h, qkv and z each
    // step read; the state's recurrent layers stay where they were. The tokens the trunk keeps then step the real state
    // from those inputs (ReplayRecurrence): no second pass over the weights - for a model whose layers stream from flash, a
    // pass is the whole cost of a word - and no checkpoint of every layer's state, which for the 27B is 157 MB.
    private float[][][]? _recorded;   // [layer][token]: h, then qkv, then z
    private int _recording;           // tokens of the next batch to keep the inputs of
    private float[]? _asideConv, _asideSsm;

    /// <summary>
    /// The batches that follow, until <see cref="StopRecording"/>, step their recurrent layers on a scratch copy and keep the
    /// inputs of their first <paramref name="tokens"/> tokens: the state's recurrent layers stay where they were, its
    /// attention layers and position move on, until <see cref="ReplayRecurrence"/> steps it through the tokens kept.
    /// </summary>
    internal void RecordRecurrence(int tokens)
    {
        var c = Config;
        var width = c.Embedding + c.ConvChannels + c.SsmInner;
        _recorded ??= new float[c.Layers][][];
        for (var il = 0; il < c.Layers; il++)
        {
            if (!c.IsRecurrent(il)) continue;
            var kept = _recorded[il];
            if (kept is null || kept.Length < tokens)
            {
                var grown = new float[tokens][];
                for (var i = 0; i < tokens; i++) grown[i] = kept is not null && i < kept.Length ? kept[i] : new float[width];
                _recorded[il] = grown;
            }
        }
        _recording = tokens;
    }

    /// <summary>Keeps no more inputs; what was kept stays until the next batch records over it.</summary>
    internal void StopRecording() => _recording = 0;

    /// <summary>
    /// Steps the recurrent layers of <paramref name="state"/> - still where they were before the last recorded batch -
    /// through the first <paramref name="count"/> tokens of it: the same steps on the same inputs, so the same state, bit for
    /// bit, as running those tokens. Then the state stands after them, at <paramref name="position"/> + count (its rotary
    /// position likewise, from <paramref name="rope"/>). The attention layers already hold those tokens: the batch wrote them.
    /// </summary>
    internal void ReplayRecurrence(ModelState state, int count, int position, int rope)
    {
        ArgumentNullException.ThrowIfNull(state);
        var c = Config;
        for (var il = 0; il < c.Layers; il++)
        {
            if (!c.IsRecurrent(il)) continue;
            var kept = _recorded?[il];
            if (kept is null || kept.Length < count) throw new InvalidOperationException($"No inputs were kept for {count} tokens of layer {il}.");
            for (var i = 0; i < count; i++)
            {
                kept[i].AsSpan(0, c.Embedding).CopyTo(_h);
                kept[i].AsSpan(c.Embedding, c.ConvChannels).CopyTo(_qkv);
                kept[i].AsSpan(c.Embedding + c.ConvChannels, c.SsmInner).CopyTo(_z);
                DeltaCore(_layers[il], state.Conv[il], state.Ssm[il]);
            }
        }
        state.Position = position + count;
        state.RopePosition = rope + count;
    }

    // Layer il's conv window and recurrent state, copied aside for a checked batch to step.
    private (float[] Conv, float[] Ssm) Aside(ModelState state, int il)
    {
        var conv = state.Conv[il];
        var ssm = state.Ssm[il];
        if (_asideConv is null || _asideConv.Length != conv.Length) _asideConv = new float[conv.Length];
        if (_asideSsm is null || _asideSsm.Length != ssm.Length) _asideSsm = new float[ssm.Length];
        conv.CopyTo(_asideConv, 0);
        ssm.CopyTo(_asideSsm, 0);
        return (_asideConv, _asideSsm);
    }

    // One token's inputs to a DeltaNet layer's step, kept while recording.
    private void KeepInputs(int il, int token)
    {
        var c = Config;
        var kept = _recorded![il][token];
        _h.AsSpan(0, c.Embedding).CopyTo(kept);
        _qkv.AsSpan(0, c.ConvChannels).CopyTo(kept.AsSpan(c.Embedding));
        _z.AsSpan(0, c.SsmInner).CopyTo(kept.AsSpan(c.Embedding + c.ConvChannels));
    }

    // One token's step through a DeltaNet layer, between its products: beta and alpha from _h, the
    // conv over _qkv, the delta rule and the gated norm with _z, into _o. The batched forward runs
    // the same step for each of its tokens in turn.
    private void DeltaCore(int il, Layer layer, ModelState state) => DeltaCore(layer, state.Conv[il], state.Ssm[il]);

    // The same step on the conv window and recurrent state given: the layer's own, or a checked batch's copy aside.
    private void DeltaCore(Layer layer, float[] convState, float[] ssmState)
    {
        var c = Config;
        var started = Stopwatch.GetTimestamp();
        layer.Beta!.MatVec(_h, _beta, _hRounded); // beta and alpha read h unturned: they are not folded
        layer.Alpha!.MatVec(_h, _alpha, _hRounded);

        // The causal conv, on the pool's threads: a channel reads only its own past.
        _convWork.Set(layer.ConvKernel!, convState);
        try
        {
            if (_pool is null) _convWork.Execute(0, 1);
            else _pool.Run(_convWork);
        }
        finally
        {
            _convWork.Clear();
        }

        // q heads then k heads, adjacent and of one width: each L2-normalised.
        var hk = c.SsmState;
        for (var head = 0; head < 2 * c.SsmGroups; head++) L2Norm(_conv.AsSpan(head * hk, hk), c.RmsEps);

        // The delta rule and the gated norm, value head by value head, on the pool's threads.
        _deltaWork.Set(layer, ssmState);
        try
        {
            if (_pool is null) _deltaWork.Execute(0, 1);
            else _pool.Run(_deltaWork);
        }
        finally
        {
            _deltaWork.Clear();
        }
        _tRecurrence += Stopwatch.GetTimestamp() - started;
    }

    // The causal conv (ggml_ssm_conv) of channels [first, end): each one's last kernel-1 inputs and
    // this one, then silu.
    private void Conv(float[] kernel, float[] conv, int first, int end)
    {
        var c = Config;
        var window = c.ConvKernel - 1;
        for (var ch = first; ch < end; ch++)
        {
            var past = conv.AsSpan(ch * window, window);
            var taps = kernel.AsSpan(ch * c.ConvKernel, c.ConvKernel);
            var sum = 0f;
            for (var t = 0; t < window; t++) sum += past[t] * taps[t];
            sum += _qkv[ch] * taps[window];
            for (var t = 0; t + 1 < window; t++) past[t] = past[t + 1];
            if (window > 0) past[window - 1] = _qkv[ch];
            _conv[ch] = Silu(sum);
        }
    }

    // One value head of a DeltaNet layer: the delta rule as the fork's fused op runs it with raw
    // gates, then the gated RMS norm - rms(o) * ssm_norm, times silu(z). Heads touch disjoint
    // parts of the state and of the output, so any thread may take any head; each head's sums run
    // in the same order whichever thread takes it.
    private unsafe void DeltaHead(Layer layer, float[] ssm, int h, float[] deltaBuffer)
    {
        var c = Config;
        var hk = c.SsmState;
        var group = h % c.SsmGroups;
        var beta = 1.0f / (1.0f + MathF.Exp(-_beta[h]));
        var x = _alpha[h] + layer.DtBias![h];
        var g = layer.A![h] * (x > 20.0f ? x : MathF.Log(1.0f + MathF.Exp(x)));
        var decay = MathF.Exp(g);
        var scale = 1.0f / MathF.Sqrt(hk);

        fixed (float* conv = _conv)
        fixed (float* states = ssm)
        fixed (float* delta = deltaBuffer)
        fixed (float* output = _o)
        {
            var q = conv + group * hk;
            var k = conv + (c.SsmGroups + group) * hk;
            var v = conv + 2 * c.SsmGroups * hk + h * hk;
            var m = states + (long)h * hk * hk; // row j of m is column j of the state
            DeltaRule(m, q, k, v, beta, decay, scale, hk, delta, output + h * hk);
        }

        var head = _o.AsSpan(h * hk, hk);
        RmsNorm(head, layer.SsmNorm!, head, c.RmsEps);
        var z = _z.AsSpan(h * hk, hk);
        for (var j = 0; j < hk; j++) head[j] = Silu(z[j]) * head[j];
    }

    // The delta rule itself, for one value head with its gates worked out: the state decays, what it
    // recalls at k is corrected toward v at strength beta, and it is read at q into o. m is the head's
    // hk x hk state - row j of m is column j of the state - and delta is hk floats of scratch.
    // DeltaRuleTests holds it to the rule written out.
    internal static unsafe void DeltaRule(float* m, float* q, float* k, float* v, float beta, float decay, float scale, int hk,
        float* delta, float* o)
    {
        if (Vectored && hk % 16 == 0)
        {
            DeltaRows(m, q, k, v, beta, decay, scale, hk, o);
            return;
        }

        var cells = hk * hk;
        for (var i = 0; i < cells; i++) m[i] *= decay;
        for (var j = 0; j < hk; j++) delta[j] = (v[j] - Dot(m + j * hk, k, hk)) * beta;
        for (var j = 0; j < hk; j++)
        {
            var row = m + j * hk;
            var d = delta[j];
            for (var i = 0; i < hk; i++) row[i] += k[i] * d;
        }
        for (var j = 0; j < hk; j++) o[j] = Dot(m + j * hk, q, hk) * scale;
    }

    // THE SAME RULE, A ROW AT A TIME. Nothing a row of the state does reads another row, so one pass does
    // all of it while the row is in the cache: four passes over 64 KB a head, on one lane each and every
    // sum waiting on the last, were most of what a DeltaNet layer cost on the P30.
    private static unsafe void DeltaRows(float* m, float* q, float* k, float* v, float beta, float decay, float scale, int hk, float* o)
    {
        var fade = Vector128.Create(decay);
        for (var j = 0; j < hk; j++)
        {
            var row = m + j * hk;
            Vector128<float> a0 = default, a1 = default, a2 = default, a3 = default;
            for (var i = 0; i < hk; i += 16)
            {
                var r0 = Vector128.Load(row + i) * fade;
                var r1 = Vector128.Load(row + i + 4) * fade;
                var r2 = Vector128.Load(row + i + 8) * fade;
                var r3 = Vector128.Load(row + i + 12) * fade;
                Vector128.Store(r0, row + i);
                Vector128.Store(r1, row + i + 4);
                Vector128.Store(r2, row + i + 8);
                Vector128.Store(r3, row + i + 12);
                a0 = Vector128.FusedMultiplyAdd(r0, Vector128.Load(k + i), a0);
                a1 = Vector128.FusedMultiplyAdd(r1, Vector128.Load(k + i + 4), a1);
                a2 = Vector128.FusedMultiplyAdd(r2, Vector128.Load(k + i + 8), a2);
                a3 = Vector128.FusedMultiplyAdd(r3, Vector128.Load(k + i + 12), a3);
            }

            var d = Vector128.Create((v[j] - Vector128.Sum(a0 + a1 + (a2 + a3))) * beta);
            Vector128<float> b0 = default, b1 = default, b2 = default, b3 = default;
            for (var i = 0; i < hk; i += 16)
            {
                var r0 = Vector128.FusedMultiplyAdd(Vector128.Load(k + i), d, Vector128.Load(row + i));
                var r1 = Vector128.FusedMultiplyAdd(Vector128.Load(k + i + 4), d, Vector128.Load(row + i + 4));
                var r2 = Vector128.FusedMultiplyAdd(Vector128.Load(k + i + 8), d, Vector128.Load(row + i + 8));
                var r3 = Vector128.FusedMultiplyAdd(Vector128.Load(k + i + 12), d, Vector128.Load(row + i + 12));
                Vector128.Store(r0, row + i);
                Vector128.Store(r1, row + i + 4);
                Vector128.Store(r2, row + i + 8);
                Vector128.Store(r3, row + i + 12);
                b0 = Vector128.FusedMultiplyAdd(r0, Vector128.Load(q + i), b0);
                b1 = Vector128.FusedMultiplyAdd(r1, Vector128.Load(q + i + 4), b1);
                b2 = Vector128.FusedMultiplyAdd(r2, Vector128.Load(q + i + 8), b2);
                b3 = Vector128.FusedMultiplyAdd(r3, Vector128.Load(q + i + 12), b3);
            }
            o[j] = Vector128.Sum(b0 + b1 + (b2 + b3)) * scale;
        }
    }

    // Whether this runtime has real vectors: the Mono that ships does not, and would pay to pretend.
    private static bool Vectored => AdvSimd.Arm64.IsSupported || Fma.IsSupported;

    private void Attention(int il, Layer layer, ModelState state)
    {
        var lut = Tables(_h, layer.Q!.Input);
        Product(layer.Q, lut, _qg);
        Product(layer.K!, lut, _k);
        Product(layer.V!, lut, _v);
        AttentionCore(il, layer, state, state.Position);
        Product(layer.Output!, Tables(_attn, layer.Output!.Input), _mixOut);
    }

    // One token's attention at <paramref name="position"/>, between its products: q [| gate], k and v
    // from _qg, _k, _v; norms, RoPE, this token's keys and values into the cache, attention over every
    // position up to it, the gate - into _attn.
    private void AttentionCore(int il, Layer layer, ModelState state, int position)
    {
        var c = Config;
        var hd = c.HeadDim;
        var started = Stopwatch.GetTimestamp();
        QueriesAndKeys(_qg, layer.QNorm!, layer.KNorm!);

        var count = position + 1;
        var scale = 1.0f / MathF.Sqrt(hd);
        var groupSize = c.Heads / c.KvHeads;
        if (state.Turbo[il] is { } turbo)
        {
            // A compressed mode: this token's keys and values join the cache as TurboQuant codes,
            // and each query head attends on the codes of its group's key/value head.
            // THE HEADS GO OUT TO THE POOL. On one thread the other workers slept through it: at 620
            // positions on the P30 attention took 100 of a token's 250 ms. A head touches only its own
            // output, so each thread's heads come out as they would on one. The Prod form's QJL keeps
            // its own buffers, so it stays on one thread.
            turbo.Write(position, _k, _v);
            _attendWork.Set(turbo, count, scale, groupSize);
            try
            {
                if (_pool is null || turbo.KeyForm != CircleAI.Core.Compression.TurboQuantForm.Mse) _attendWork.Execute(0, 1);
                else _pool.Run(_attendWork);
            }
            finally
            {
                _attendWork.Clear();
            }
            for (var i = 0; i < _attn.Length; i++) _attn[i] *= 1.0f / (1.0f + MathF.Exp(-_gate[i]));
            _tAttention += Stopwatch.GetTimestamp() - started;
            return;
        }

        if (state.Spill is { } spill)
        {
            // ATTENTION ON THE SSD: this token's keys and values go to flash, and the conversation up to here is read back to
            // attend over - the same keys and values, so the answer is the full memory's. The RAM holds only Capacity of them.
            var kvWidth = c.KvHeads * hd;
            spill.Write(il, position, _k.AsSpan(0, kvWidth), _v.AsSpan(0, kvWidth));
            var (keys, values) = spill.Read(il, position + 1);
            AttendOver(keys, values, position);
            _tAttention += Stopwatch.GetTimestamp() - started;
            return;
        }

        AttendFp16(state.Keys[il], state.Values[il], position);
        _tAttention += Stopwatch.GetTimestamp() - started;
    }

    // attn_q gives each head [q | gate]: q into _q and the gate into _gate; q and k (in _k) are
    // RMS-normalised per head; RoPE turns both by the angles RopeAngles last set - the caller sets
    // them for this token's rotary position (Step once per token, ForwardBatch and the MTP head per
    // token), which an image's tokens make differ from the cell the keys go in.
    private void QueriesAndKeys(float[] qg, float[] qNorm, float[] kNorm)
    {
        var c = Config;
        var hd = c.HeadDim;
        for (var h = 0; h < c.Heads; h++)
        {
            var q = _q.AsSpan(h * hd, hd);
            qg.AsSpan(h * 2 * hd, hd).CopyTo(q);
            RmsNorm(q, qNorm, q, c.RmsEps);
            qg.AsSpan(h * 2 * hd + hd, hd).CopyTo(_gate.AsSpan(h * hd, hd));
        }
        for (var g = 0; g < c.KvHeads; g++)
        {
            var k = _k.AsSpan(g * hd, hd);
            RmsNorm(k, kNorm, k, c.RmsEps);
        }

        for (var h = 0; h < c.Heads; h++) Rope(_q.AsSpan(h * hd, hd));
        for (var g = 0; g < c.KvHeads; g++) Rope(_k.AsSpan(g * hd, hd));
    }

    // This token's keys and values (_k, _v) into an fp16 cache at the position, as the fork's default
    // cache keeps them; each query head (_q) attends over every position so far through its group's
    // key/value head; the result, times sigmoid of the gate, into _attn.
    private void AttendFp16(Half[] keys, Half[] values, int position)
    {
        var c = Config;
        var kvWidth = c.KvHeads * c.HeadDim;
        for (var i = 0; i < kvWidth; i++)
        {
            keys[position * kvWidth + i] = (Half)_k[i];
            values[position * kvWidth + i] = (Half)_v[i];
        }
        AttendOver(keys, values, position);
    }

    // Attention over positions 0..position, whose keys and values are already in `keys` and `values` (one head group per
    // kvWidth): each query head on its group's keys and values, the result times sigmoid of the gate, into _attn.
    private void AttendOver(Half[] keys, Half[] values, int position)
    {
        var c = Config;
        var hd = c.HeadDim;
        var count = position + 1;
        var scores = Scores(count);
        var scale = 1.0f / MathF.Sqrt(hd);
        var groupSize = c.Heads / c.KvHeads;
        var kvWidth = c.KvHeads * hd;

        for (var h = 0; h < c.Heads; h++)
        {
            var g = h / groupSize;
            var q = _q.AsSpan(h * hd, hd);
            var max = float.NegativeInfinity;
            for (var t = 0; t < count; t++)
            {
                var key = keys.AsSpan(t * kvWidth + g * hd, hd);
                var s = 0f;
                for (var i = 0; i < hd; i++) s += q[i] * (float)key[i];
                s *= scale;
                scores[t] = s;
                if (s > max) max = s;
            }
            var sum = 0f;
            for (var t = 0; t < count; t++)
            {
                scores[t] = MathF.Exp(scores[t] - max);
                sum += scores[t];
            }
            var output = _attn.AsSpan(h * hd, hd);
            output.Clear();
            for (var t = 0; t < count; t++)
            {
                var weight = scores[t] / sum;
                var value = values.AsSpan(t * kvWidth + g * hd, hd);
                for (var i = 0; i < hd; i++) output[i] += weight * (float)value[i];
            }
        }

        for (var i = 0; i < _attn.Length; i++) _attn[i] *= 1.0f / (1.0f + MathF.Exp(-_gate[i]));
    }

    private void FeedForward(int il, Layer layer)
    {
        var lut = Tables(_h, layer.FfnGate.Input);

        // THE INDEX (the indexed mind): the thought's group's neurons only - their gate, up and down from the warm index, the
        // cached index or the core - every other neuron zero. ffn_down comes from the index too, unless a stream or a warm
        // feed-forward is giving the layer its own ffn_down (then it is read whole, to the bit).
        if (Index is { } index)
        {
            var piece = index.Piece(il, _h, down: layer.FfnDown.Pair is null);
            IndexedScatter(piece, lut.Pair, _ffnGate, _ffnUp);
            Gate(_ffnGate, _ffnUp);
            RecordGroups(il, _ffnGate);
            Watch?.Record(il, _h, _ffnGate);
            if (layer.FfnDown.Pair is not null)
                Product(layer.FfnDown, Tables(_ffnGate, layer.FfnDown.Input), _ffnOut);
            else
                piece.Down.Project(_ffnGate, piece.Neurons, _ffnOut);
            return;
        }

        // A SURFACE OF NEURON GROUPS (FfnGroups), on the vector kernel: only the kept groups' gate and up rows are read,
        // the rest of the activation is zero, and the down product skips the blocks those zeros would feed.
        if (FfnGroups is { } surface && layer.FfnGate.Pair is { } gate && layer.FfnUp.Pair is { } up && layer.FfnDown.Pair is { } down)
        {
            var keep = surface.Layer(il);
            var started = Stopwatch.GetTimestamp();
            Array.Clear(_ffnGate);
            Array.Clear(_ffnUp);
            gate.MatVecRanges(lut.Pair, _ffnGate, keep.Tiles, _pool);
            up.MatVecRanges(lut.Pair, _ffnUp, keep.Tiles, _pool);
            _tProducts += Stopwatch.GetTimestamp() - started;
            Gate(_ffnGate, _ffnUp);
            RecordGroups(il, _ffnGate);
            Watch?.Record(il, _h, _ffnGate);
            var tables = Tables(_ffnGate, layer.FfnDown.Input);
            started = Stopwatch.GetTimestamp();
            down.MatVecMasked(tables.Pair, _ffnOut, keep.Blocks, _pool);
            _tProducts += Stopwatch.GetTimestamp() - started;
            return;
        }

        Product(layer.FfnGate, lut, _ffnGate);
        Product(layer.FfnUp, lut, _ffnUp);
        Gate(_ffnGate, _ffnUp);
        RecordGroups(il, _ffnGate);
        Watch?.Record(il, _h, _ffnGate);
        Product(layer.FfnDown, Tables(_ffnGate, layer.FfnDown.Input), _ffnOut);
    }

    // silu(gate) * up in place, on the pool's threads: an exponential a value, six thousand a layer.
    private void Gate(float[] gate, float[] up)
    {
        _gateWork.Set(gate, up);
        try
        {
            if (_pool is null) _gateWork.Execute(0, 1);
            else _pool.Run(_gateWork);
        }
        finally
        {
            _gateWork.Clear();
        }
    }

    // An activation ready for the ternary products that read it: turned, quantised, tabled - the
    // tables built on the pool's threads.
    private InputTables Prepare(ReadOnlySpan<float> x, InputTransform? transform)
    {
        var tables = _inputs[x.Length];
        PrepareInto(tables, x, transform);
        return tables;
    }

    // Prepare, into tables of the caller's choosing.
    private void PrepareInto(InputTables tables, ReadOnlySpan<float> x, InputTransform? transform)
    {
        if (transform is null) x.CopyTo(tables.Turned);
        else transform.Apply(x, tables.Turned);
        tables.Build(_pool);
    }

    // Prepare, its time counted as the tables'.
    private InputTables Tables(ReadOnlySpan<float> x, InputTransform? transform)
    {
        var started = Stopwatch.GetTimestamp();
        var tables = Prepare(x, transform);
        _tTables += Stopwatch.GetTimestamp() - started;
        return tables;
    }

    // A ternary product, its time counted as the products'.
    private void Product(TernaryMatrix matrix, InputTables tables, Span<float> output)
    {
        var started = Stopwatch.GetTimestamp();
        matrix.MatVec(tables, output, _pool);
        _tProducts += Stopwatch.GetTimestamp() - started;
    }

    private float[] Scores(int count)
    {
        if (_scoresBuffer.Length < count) _scoresBuffer = new float[Math.Max(count, _scoresBuffer.Length * 2)];
        return _scoresBuffer;
    }

    private float[] _scoresBuffer = new float[256];

    // Scaled scores turned into attention weights, in place: softmax over them.
    private static void Weights(Span<float> scores, float scale)
    {
        var max = float.NegativeInfinity;
        for (var t = 0; t < scores.Length; t++)
        {
            scores[t] *= scale;
            if (scores[t] > max) max = scores[t];
        }
        var sum = 0f;
        for (var t = 0; t < scores.Length; t++)
        {
            scores[t] = MathF.Exp(scores[t] - max);
            sum += scores[t];
        }
        for (var t = 0; t < scores.Length; t++) scores[t] /= sum;
    }

    // ggml's IMROPE cache (ggml_mrope_cache_init, is_imrope): each component's angle starts at its
    // position and is multiplied by base^(-2/dims) pair by pair; each pair takes the angle of the
    // component its section names. For text t = h = w, so every pair's angle is the one rotate-half
    // RoPE gives - the same multiplications in the same order.
    private void RopeAngles(int t, int h, int w)
    {
        float byT = t, byH = h, byW = w;
        var thetaScale = MathF.Pow(Config.RopeBase, -2.0f / Config.RopeDims);
        for (var i = 0; i < _cos.Length; i++)
        {
            var theta = _ropeSection[i] switch { 1 => byH, 2 => byW, _ => byT };
            _cos[i] = MathF.Cos(theta);
            _sin[i] = MathF.Sin(theta);
            byT *= thetaScale;
            byH *= thetaScale;
            byW *= thetaScale;
        }
    }

    // Rotate-half RoPE over the first rope dims: pair (i, i + dims/2).
    private void Rope(Span<float> x)
    {
        var half = Config.RopeDims / 2;
        for (var i = 0; i < half; i++)
        {
            var x0 = x[i];
            var x1 = x[i + half];
            x[i] = x0 * _cos[i] - x1 * _sin[i];
            x[i + half] = x0 * _sin[i] + x1 * _cos[i];
        }
    }

    // ---- the fork's elementwise ops ----

    // ggml rms_norm then the weight: the squares summed in double, the scale in float.
    private static void RmsNorm(ReadOnlySpan<float> x, float[] weight, Span<float> y, float eps)
    {
        double sum = 0;
        for (var i = 0; i < x.Length; i++) sum += x[i] * x[i];
        var mean = (float)(sum / x.Length);
        var scale = 1.0f / MathF.Sqrt(mean + eps);
        for (var i = 0; i < x.Length; i++) y[i] = x[i] * scale * weight[i];
    }

    // ggml l2_norm: the squares summed in double, the root taken in float, never below eps.
    private static void L2Norm(Span<float> x, float eps)
    {
        double sum = 0;
        for (var i = 0; i < x.Length; i++) sum += x[i] * x[i];
        var scale = 1.0f / MathF.Max(MathF.Sqrt((float)sum), eps);
        for (var i = 0; i < x.Length; i++) x[i] *= scale;
    }

    private static float Silu(float x) => x / (1.0f + MathF.Exp(-x));

    private static void Add(Span<float> x, ReadOnlySpan<float> y)
    {
        for (var i = 0; i < x.Length; i++) x[i] += y[i];
    }

    // Through pointers: Mono checks every span index, and the delta rule takes four of these passes
    // over a 128x128 state per head where it has no vectors.
    private static unsafe float Dot(float* a, float* b, int n)
    {
        var s = 0f;
        var i = 0;
        if (Vectored && n >= 16)
        {
            Vector128<float> s0 = default, s1 = default, s2 = default, s3 = default;
            for (; i + 16 <= n; i += 16)
            {
                s0 = Vector128.FusedMultiplyAdd(Vector128.Load(a + i), Vector128.Load(b + i), s0);
                s1 = Vector128.FusedMultiplyAdd(Vector128.Load(a + i + 4), Vector128.Load(b + i + 4), s1);
                s2 = Vector128.FusedMultiplyAdd(Vector128.Load(a + i + 8), Vector128.Load(b + i + 8), s2);
                s3 = Vector128.FusedMultiplyAdd(Vector128.Load(a + i + 12), Vector128.Load(b + i + 12), s3);
            }
            s = Vector128.Sum(s0 + s1 + (s2 + s3));
        }
        for (; i < n; i++) s += a[i] * b[i];
        return s;
    }

    // A small F32 weight (rows of the input width) times x.
    private static unsafe void F32MatVec(float[] weight, ReadOnlySpan<float> x, Span<float> y)
    {
        fixed (float* w = weight)
        fixed (float* v = x)
        {
            for (var r = 0; r < y.Length; r++) y[r] = Dot(w + (long)r * x.Length, v, x.Length);
        }
    }

    private static float[] Floats(GgufFile file, string name, int length)
    {
        var tensor = file.Tensor(name) ?? throw new InvalidDataException($"The model has no {name}.");
        if (tensor.Type != GgmlType.F32) throw new NotSupportedException($"{name} is {tensor.Type}; it is read as F32.");
        if (tensor.Elements != length) throw new InvalidDataException($"{name} holds {tensor.Elements} values, not {length}.");
        return file.Floats(tensor).ToArray();
    }

    // One DeltaNet layer's value heads, handed out one at a time to whichever thread is free.
    // The query heads of a full-attention layer, shared out to the pool's threads; each thread has its
    // own reader of the cache and its own scores.
    private sealed class AttendWork(LanguageModel model) : WorkerPool.IWork
    {
        private TurboKvCache? _cache;
        private int _count;
        private float _scale;
        private int _groupSize;
        private int _next;

        public void Set(TurboKvCache cache, int count, float scale, int groupSize)
        {
            _cache = cache;
            _count = count;
            _scale = scale;
            _groupSize = groupSize;
            _next = 0;
        }

        public void Clear() => _cache = null;

        public void Execute(int worker, int workers)
        {
            int h;
            while ((h = Interlocked.Increment(ref _next) - 1) < model.Config.Heads)
                model.AttendHead(_cache!, h, _count, _scale, _groupSize, worker);
        }
    }

    private void AttendHead(TurboKvCache cache, int h, int count, float scale, int groupSize, int worker)
    {
        var hd = Config.HeadDim;
        if (_attendScores[worker].Length < count) _attendScores[worker] = new float[Math.Max(count, _attendScores[worker].Length * 2)];
        var scores = _attendScores[worker];
        var reader = _readers[worker];
        var g = h / groupSize;
        cache.Scores(g, _q.AsSpan(h * hd, hd), count, scores, reader);
        Weights(scores.AsSpan(0, count), scale);
        cache.Mix(g, scores, count, _attn.AsSpan(h * hd, hd), reader);
    }

    // A DeltaNet layer's conv, its channels in runs to whichever thread is free.
    private sealed class ConvWork(LanguageModel model) : WorkerPool.IWork
    {
        private const int Channels = 512;
        private float[]? _kernel;
        private float[]? _conv;
        private int _next;

        public void Set(float[] kernel, float[] conv)
        {
            _kernel = kernel;
            _conv = conv;
            _next = 0;
        }

        public void Clear()
        {
            _kernel = null;
            _conv = null;
        }

        public void Execute(int worker, int workers)
        {
            var all = model.Config.ConvChannels;
            int first;
            while ((first = (Interlocked.Increment(ref _next) - 1) * Channels) < all)
                model.Conv(_kernel!, _conv!, first, Math.Min(all, first + Channels));
        }
    }

    // The feed-forward's gate, in runs to whichever thread is free.
    private sealed class GateWork : WorkerPool.IWork
    {
        private const int Values = 1024;
        private float[]? _gate;
        private float[]? _up;
        private int _next;

        public void Set(float[] gate, float[] up)
        {
            _gate = gate;
            _up = up;
            _next = 0;
        }

        public void Clear()
        {
            _gate = null;
            _up = null;
        }

        public void Execute(int worker, int workers)
        {
            var gate = _gate!;
            var up = _up!;
            int first;
            while ((first = (Interlocked.Increment(ref _next) - 1) * Values) < gate.Length)
            {
                var end = Math.Min(gate.Length, first + Values);
                for (var i = first; i < end; i++) gate[i] = Silu(gate[i]) * up[i];
            }
        }
    }

    private sealed class DeltaWork(LanguageModel model) : WorkerPool.IWork
    {
        private Layer? _layer;
        private float[]? _ssm;
        private int _next;

        public void Set(Layer layer, float[] ssm)
        {
            _layer = layer;
            _ssm = ssm;
            _next = 0;
        }

        public void Clear()
        {
            _layer = null;
            _ssm = null;
        }

        public void Execute(int worker, int workers)
        {
            int h;
            while ((h = Interlocked.Increment(ref _next) - 1) < model.Config.SsmHeads)
                model.DeltaHead(_layer!, _ssm!, h, model._deltas[worker]);
        }
    }

    // ---- weights ----

    // One activation width's quantised form and lookup table for the file's packing: Q8_0 and a
    // Ptq1Lut for PTQ1_0; Q8_K and a Pq2Lut for PQ2_0 - or Q8_0 and a Pq2Lut at a width that is not
    // whole Q8_K blocks, as the fork falls back (ggml_cpu_pq2_needs_q8_0).
    private sealed class InputTables
    {
        private readonly Q8Activations? _q8;
        private readonly Q8KActivations? _q8k;
        private readonly Ptq1Lut? _ptq1;
        private readonly Ptq1PairInput? _pair;
        private readonly Pq2Lut? _pq2;

        public InputTables(int width, GgmlType packing, bool paired)
        {
            Turned = new float[width];
            if (packing == GgmlType.PTQ1_0)
            {
                _q8 = new Q8Activations(width);
                if (paired) _pair = new Ptq1PairInput(width);
                else _ptq1 = new Ptq1Lut(width);
                return;
            }
            if (width % Q8KActivations.BlockSize == 0) _q8k = new Q8KActivations(width);
            else _q8 = new Q8Activations(width);
            _pq2 = new Pq2Lut(width);
        }

        public float[] Turned { get; }

        public Ptq1Lut Ptq1 => _ptq1 ?? throw new InvalidOperationException("These tables are PQ2_0's.");

        public Ptq1PairInput Pair => _pair ?? throw new InvalidOperationException("These tables are the lookup kernels'.");

        public Pq2Lut Pq2 => _pq2 ?? throw new InvalidOperationException("These tables are PTQ1_0's.");

        // Quantises the turned activation and builds the tables, on the pool's threads when there is one.
        public void Build(WorkerPool? pool)
        {
            if (_q8k is not null)
            {
                _q8k.Quantize(Turned);
                if (pool is null) _pq2!.Build(_q8k);
                else _pq2!.Build(_q8k, pool);
                return;
            }
            _q8!.Quantize(Turned);
            if (_pair is not null)
            {
                _pair.Set(_q8);
                return;
            }
            if (_ptq1 is not null)
            {
                if (pool is null) _ptq1.Build(_q8);
                else _ptq1.Build(_q8, pool);
            }
            else if (pool is null) _pq2!.Build(_q8);
            else _pq2!.Build(_q8, pool);
        }
    }

    // A ternary weight, PTQ1_0 or PQ2_0: its bytes stay in the mapped file; its block scales are
    // decoded once.
    private sealed class TernaryMatrix
    {
        private readonly GgufFile _file;
        private readonly GgufTensor _tensor;

        public TernaryMatrix(GgufFile file, string name, PrismHadamard? hadamard, int columns, int rows, GgmlType packing, WorkerPool? pool = null,
            bool paired = false, bool lean = false)
        {
            _file = file;
            _tensor = file.Tensor(name) ?? throw new InvalidDataException($"The model has no {name}.");
            if (_tensor.Type != packing)
                throw new NotSupportedException($"{name} is {_tensor.Type} in a {packing} model; one packing throughout is read.");
            if (_tensor.RowLength != columns || _tensor.Rows != rows)
                throw new InvalidDataException($"{name} is {_tensor.RowLength}x{_tensor.Rows}, not {columns}x{rows}.");
            Packing = packing;
            Lean = lean;
            if (lean)
            {
                // NOTHING OF IT IS HELD FOR A PRODUCT: a store on flash serves that, or it has none (an untied model's
                // embedding table is only looked up). Its lookups read the file.
                Scales = [];
            }
            else if (paired)
            {
                Pair = new Ptq1PairMatrix(file.Bytes(_tensor), rows, columns, pool);
                Scales = [];
            }
            else
            {
                Scales = packing == GgmlType.PQ2_0 ? Pq2.BlockScales(file.Bytes(_tensor)) : Ptq1.BlockScales(file.Bytes(_tensor));
            }
            Input = hadamard?.InputOf(name);
        }

        // Whether nothing of it is held for its product (its store serves that).
        public bool Lean { get; }

        public GgmlType Packing { get; }

        public float[] Scales { get; }

        // The weights repacked for the vector kernel, where the runtime has one - its own copy, or a view of its store's
        // tiles while a warm feed-forward is armed.
        public Ptq1PairMatrix? Pair { get; set; }

        public InputTransform? Input { get; }

        public ReadOnlySpan<byte> Bytes => _file.Bytes(_tensor);

        public void MatVec(InputTables tables, Span<float> output, WorkerPool? pool)
        {
            if (Pair is { } pair)
            {
                pair.MatVec(tables.Pair, output, pool);
                return;
            }
            if (Lean) throw new InvalidOperationException($"{_tensor.Name}'s product is served from its store on flash, and none is armed.");
            if (Packing == GgmlType.PQ2_0)
            {
                if (pool is null) tables.Pq2.MatVec(Bytes, Scales, output);
                else tables.Pq2.MatVec(Bytes, Scales, output, pool);
                return;
            }
            if (pool is null) tables.Ptq1.MatVec(Bytes, Scales, output);
            else tables.Ptq1.MatVec(Bytes, Scales, output, pool);
        }

        // The products with several PQ2_0 inputs at once, each equal to its own MatVec.
        public void MatVec(Pq2BatchLut tables, int n, float[][] outputs, WorkerPool? pool) =>
            tables.MatVec(Bytes, Scales, n, outputs, pool);
    }

    // A DeltaNet gate's weight (ssm_beta, ssm_alpha): F32, copied once (the 2B), or BF16, read where it lies in the mapped
    // file and multiplied as the fork multiplies it (the 27B: its input rounded to BF16 first; Bf16).
    private sealed class GateWeight
    {
        private readonly float[]? _f32;
        private readonly GgufFile? _file;
        private readonly GgufTensor? _bf16;

        public GateWeight(GgufFile file, string name, int length)
        {
            var tensor = file.Tensor(name) ?? throw new InvalidDataException($"The model has no {name}.");
            if (tensor.Elements != length) throw new InvalidDataException($"{name} holds {tensor.Elements} values, not {length}.");
            switch (tensor.Type)
            {
                case GgmlType.F32:
                    _f32 = file.Floats(tensor).ToArray();
                    break;
                case GgmlType.BF16:
                    _file = file;
                    _bf16 = tensor;
                    break;
                default:
                    throw new NotSupportedException($"{name} is {tensor.Type}; it is read as F32 or BF16.");
            }
        }

        // y = W x; a BF16 weight rounds x into `rounded` first.
        public void MatVec(ReadOnlySpan<float> x, Span<float> y, Span<float> rounded)
        {
            if (_f32 is not null)
            {
                F32MatVec(_f32, x, y);
                return;
            }
            Bf16.Round(x, rounded);
            Bf16.MatVec(MemoryMarshal.Cast<byte, ushort>(_file!.Bytes(_bf16!)), rounded[..x.Length], y);
        }
    }

    // A Q8_0 weight (the MTP head's block): its bytes stay in the mapped file; block scales decoded once.
    private sealed class Q8Matrix
    {
        private readonly GgufFile _file;
        private readonly GgufTensor _tensor;

        public Q8Matrix(GgufFile file, string name, int columns, int rows)
        {
            _file = file;
            _tensor = file.Tensor(name) ?? throw new InvalidDataException($"The model has no {name}.");
            if (_tensor.Type != GgmlType.Q8_0) throw new NotSupportedException($"{name} is {_tensor.Type}; the MTP head is read as Q8_0.");
            if (_tensor.RowLength != columns || _tensor.Rows != rows)
                throw new InvalidDataException($"{name} is {_tensor.RowLength}x{_tensor.Rows}, not {columns}x{rows}.");
            Scales = Q8Weights.BlockScales(file.Bytes(_tensor));
        }

        public float[] Scales { get; }

        public void MatVec(Q8Activations x, Span<float> output, WorkerPool? pool) =>
            Q8Weights.MatVec(_file.Bytes(_tensor), Scales, x, output, pool);
    }

    // The multi-token-prediction head of a PQ2_0-MTP file (blk.{n_layer}): a full-attention block
    // with its own Q8_0 weights, fed [rms(embedding) * enorm | rms(h) * hnorm] through eh_proj, and
    // the trunk's tied head after its own norm - the fork's llama_model_qwen35::graph_mtp.
    private sealed class MtpHead
    {
        public MtpHead(GgufFile file, ModelConfig c, int il)
        {
            string Name(string part) => $"blk.{il}.{part}";
            var e = c.Embedding;
            var qWidth = c.Heads * c.HeadDim;
            ENorm = Floats(file, Name("nextn.enorm.weight"), e);
            HNorm = Floats(file, Name("nextn.hnorm.weight"), e);
            EhProj = new Q8Matrix(file, Name("nextn.eh_proj.weight"), 2 * e, e);
            AttnNorm = Floats(file, Name("attn_norm.weight"), e);
            Q = new Q8Matrix(file, Name("attn_q.weight"), e, 2 * qWidth);
            K = new Q8Matrix(file, Name("attn_k.weight"), e, c.KvHeads * c.HeadDim);
            V = new Q8Matrix(file, Name("attn_v.weight"), e, c.KvHeads * c.HeadDim);
            Output = new Q8Matrix(file, Name("attn_output.weight"), qWidth, e);
            QNorm = Floats(file, Name("attn_q_norm.weight"), c.HeadDim);
            KNorm = Floats(file, Name("attn_k_norm.weight"), c.HeadDim);
            PostNorm = Floats(file, Name("post_attention_norm.weight"), e);
            FfnGate = new Q8Matrix(file, Name("ffn_gate.weight"), e, c.FeedForward);
            FfnUp = new Q8Matrix(file, Name("ffn_up.weight"), e, c.FeedForward);
            FfnDown = new Q8Matrix(file, Name("ffn_down.weight"), c.FeedForward, e);
            if (file.Tensor(Name("nextn.embed_tokens.weight")) is not null || file.Tensor(Name("nextn.shared_head_head.weight")) is not null)
                throw new NotSupportedException("An MTP head with its own embedding or output table is not read: the fleet's heads share the trunk's.");
            HeadNorm = file.Tensor(Name("nextn.shared_head_norm.weight")) is not null
                ? Floats(file, Name("nextn.shared_head_norm.weight"), e)
                : null;

            Concat = new float[2 * e];
            Cur = new float[e];
            Residual = new float[e];
            Normed = new float[e];
            Embedded = new float[e];
            Qg = new float[2 * qWidth];
            Ffn = new float[c.FeedForward];
            Up = new float[c.FeedForward];
            Out = new float[e];
            Wide = new Q8Activations(2 * e);
            Narrow = new Q8Activations(e);
            Heads = new Q8Activations(qWidth);
            Hidden = new Q8Activations(c.FeedForward);
        }

        public float[] ENorm { get; }
        public float[] HNorm { get; }
        public Q8Matrix EhProj { get; }
        public float[] AttnNorm { get; }
        public Q8Matrix Q { get; }
        public Q8Matrix K { get; }
        public Q8Matrix V { get; }
        public Q8Matrix Output { get; }
        public float[] QNorm { get; }
        public float[] KNorm { get; }
        public float[] PostNorm { get; }
        public Q8Matrix FfnGate { get; }
        public Q8Matrix FfnUp { get; }
        public Q8Matrix FfnDown { get; }
        public float[]? HeadNorm { get; }

        public float[] Concat { get; }
        public float[] Cur { get; }
        public float[] Residual { get; }
        public float[] Normed { get; }
        public float[] Embedded { get; }
        public float[] Qg { get; }
        public float[] Ffn { get; }
        public float[] Up { get; }
        public float[] Out { get; }
        public Q8Activations Wide { get; }
        public Q8Activations Narrow { get; }
        public Q8Activations Heads { get; }
        public Q8Activations Hidden { get; }
    }

    private sealed class Layer
    {
        public Layer(GgufFile file, PrismHadamard? hadamard, ModelConfig c, int il, GgmlType packing, WorkerPool? pool, bool paired, bool ffnFromStore,
            bool mixFromStore)
        {
            string Name(string part) => $"blk.{il}.{part}";
            TernaryMatrix Ternary(string part, int columns, int rows) =>
                new(file, Name(part), hadamard, columns, rows, packing, pool, paired && !mixFromStore, lean: mixFromStore);
            TernaryMatrix Stored(string part, int columns, int rows) =>
                new(file, Name(part), hadamard, columns, rows, packing, pool, paired && !ffnFromStore, lean: ffnFromStore);
            AttnNorm = Floats(file, Name("attn_norm.weight"), c.Embedding);
            PostNorm = Floats(file, Name("post_attention_norm.weight"), c.Embedding);
            FfnGate = Stored("ffn_gate.weight", c.Embedding, c.FeedForward);
            FfnUp = Stored("ffn_up.weight", c.Embedding, c.FeedForward);
            FfnDown = Stored("ffn_down.weight", c.FeedForward, c.Embedding);

            if (c.IsRecurrent(il))
            {
                Qkv = Ternary("attn_qkv.weight", c.Embedding, c.ConvChannels);
                Z = Ternary("attn_gate.weight", c.Embedding, c.SsmInner);
                SsmOut = Ternary("ssm_out.weight", c.SsmInner, c.Embedding);
                Beta = new GateWeight(file, Name("ssm_beta.weight"), c.Embedding * c.SsmHeads);
                Alpha = new GateWeight(file, Name("ssm_alpha.weight"), c.Embedding * c.SsmHeads);
                ConvKernel = Floats(file, Name("ssm_conv1d.weight"), c.ConvKernel * c.ConvChannels);
                A = Floats(file, Name("ssm_a"), c.SsmHeads);
                DtBias = Floats(file, Name("ssm_dt.bias"), c.SsmHeads);
                SsmNorm = Floats(file, Name("ssm_norm.weight"), c.SsmState);
                if (!ReferenceEquals(Qkv.Input, Z.Input)) throw new NotSupportedException($"Layer {il}'s qkv and z read differently turned inputs.");
            }
            else
            {
                Q = Ternary("attn_q.weight", c.Embedding, 2 * c.Heads * c.HeadDim);
                K = Ternary("attn_k.weight", c.Embedding, c.KvHeads * c.HeadDim);
                V = Ternary("attn_v.weight", c.Embedding, c.KvHeads * c.HeadDim);
                Output = Ternary("attn_output.weight", c.Heads * c.HeadDim, c.Embedding);
                QNorm = Floats(file, Name("attn_q_norm.weight"), c.HeadDim);
                KNorm = Floats(file, Name("attn_k_norm.weight"), c.HeadDim);
                if (!ReferenceEquals(Q.Input, K.Input) || !ReferenceEquals(Q.Input, V.Input))
                    throw new NotSupportedException($"Layer {il}'s q, k and v read differently turned inputs.");
            }
            if (!ReferenceEquals(FfnGate.Input, FfnUp.Input)) throw new NotSupportedException($"Layer {il}'s ffn gate and up read differently turned inputs.");
        }

        public float[] AttnNorm { get; }
        public float[] PostNorm { get; }
        public TernaryMatrix FfnGate { get; }
        public TernaryMatrix FfnUp { get; }
        public TernaryMatrix FfnDown { get; }

        public TernaryMatrix? Qkv { get; }
        public TernaryMatrix? Z { get; }
        public TernaryMatrix? SsmOut { get; }
        public GateWeight? Beta { get; }
        public GateWeight? Alpha { get; }
        public float[]? ConvKernel { get; }
        public float[]? A { get; }
        public float[]? DtBias { get; }
        public float[]? SsmNorm { get; }

        public TernaryMatrix? Q { get; }
        public TernaryMatrix? K { get; }
        public TernaryMatrix? V { get; }
        public TernaryMatrix? Output { get; }
        public float[]? QNorm { get; }
        public float[]? KNorm { get; }
    }
}

/// <summary>Where the time of some <see cref="LanguageModel.Forward"/> calls went.</summary>
/// <param name="Tokens">Forward calls counted.</param>
/// <param name="Total">All of it.</param>
/// <param name="Tables">Turning, quantising and tabling the activations the ternary products read.</param>
/// <param name="Products">The ternary products, but for the output head's.</param>
/// <param name="Recurrence">The DeltaNet layers' gates, conv, delta rule and gated norm.</param>
/// <param name="Attention">The full-attention layers' norms, RoPE, cache and attention.</param>
/// <param name="Head">The output head, its table included.</param>
/// <param name="MajorFaults">Pages the process read from flash while they ran; -1 where that cannot be read.</param>
/// <param name="MinorFaults">Pages it found in RAM and only mapped; -1 where that cannot be read.</param>
public readonly record struct ForwardTimes(int Tokens, TimeSpan Total, TimeSpan Tables, TimeSpan Products,
    TimeSpan Recurrence, TimeSpan Attention, TimeSpan Head, long MajorFaults = -1, long MinorFaults = -1)
{
    /// <summary>Everything else: the embedding row, the layer norms, the residual adds, the feed-forward gate.</summary>
    public TimeSpan Rest => Total - Tables - Products - Recurrence - Attention - Head;

    /// <inheritdoc/>
    public override string ToString()
    {
        var faults = MajorFaults >= 0
            ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"; pages faulted in: {MajorFaults} from flash, {MinorFaults} from RAM")
            : string.Empty;
        return string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"{Tokens} tokens in {Total.TotalMilliseconds:F0} ms: products {Products.TotalMilliseconds:F0}, tables {Tables.TotalMilliseconds:F0}, recurrence {Recurrence.TotalMilliseconds:F0}, attention {Attention.TotalMilliseconds:F0}, head {Head.TotalMilliseconds:F0}, rest {Rest.TotalMilliseconds:F0}{faults}");
    }
}
