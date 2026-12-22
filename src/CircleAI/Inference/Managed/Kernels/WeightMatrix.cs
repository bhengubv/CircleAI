// WeightMatrix.cs
//
// A weight read in place from the mapped GGUF - one row of Columns values per output, held as
// Q8_0 blocks, fp16 or fp32 - times a batch of activation rows, the way the pinned fork's CPU
// ggml_mul_mat computes it: the activations first take the form the weight type's dot product
// reads (ggml's vec_dot_type), then each output is one dot product, plus the bias if there is one.
//
//   Q8_0  activations quantised to Q8_0 exactly as Q8Activations rounds them. Each block's 32
//         products are summed as an exact integer, then sum += isum * (dw * dx), block by block:
//         the order of the fork's generic ggml_vec_dot_q8_0_q8_0, which its shipped Windows build
//         (compiled without AVX) runs. The vector paths sum each block in lanes and then
//         exactly, so they equal the scalar path to the last bit.
//   F16   activations rounded to fp16, the vec_dot_type of F16. A product of two fp16 values is
//         exact in fp32; the products are summed in double, as the fork's scalar path sums them.
//   F32   fp32 products summed in double, as the fork's scalar ggml_vec_dot_f32.
//
// A batch is many rows - an image's patches - so the work is shared out by output rows: tiles of
// rows claimed from one counter by the pool's threads, so a slow core never holds up the rest.
// A tile's rows stay in cache while every activation row passes them, and each output is summed
// in the same order whichever thread takes its tile.
//
// A PHONE HAS A PATH OF ITS OWN (2026-12-17). These products ran "scalar or AVX2", and a phone has no
// AVX2: on the P30 the 2B's eyes took a photo's 1,024 patches one multiplication at a time, were not
// done after 185 seconds on four big cores, and the person was told "that took me too long". The
// 128-bit path multiplies with the processor's own dot product or widening multiply where it has one.
//
// One product at a time per ProductScratch: it holds the converted activations and the threads'
// share-out.

using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using CircleAI.Inference.Managed.Gguf;
using CircleAI.Inference.Managed.Runtime;

namespace CircleAI.Inference.Managed.Kernels;

/// <summary>A Q8_0, F16 or F32 weight in the mapped file, multiplied by batches of activation rows.</summary>
public sealed unsafe class WeightMatrix
{
    /// <summary>Output rows one worker claims at a time.</summary>
    internal const int TileRows = 16;

    // Activation rows a tile's rows are summed against before the next of them: what a core's first cache
    // holds beside four rows of the widest weight, so neither is fetched again for every product.
    private const int TokenBlock = 16;

    private const int Q8Block = 32;
    private const int Q8BlockBytes = 34;

    private readonly GgufFile _file;
    private readonly GgufTensor _tensor;
    private readonly long _rowBytes;

    private WeightMatrix(GgufFile file, GgufTensor tensor, int columns, int rows)
    {
        _file = file;
        _tensor = tensor;
        Columns = columns;
        Rows = rows;
        _rowBytes = tensor.Type switch
        {
            GgmlType.Q8_0 => (long)columns / Q8Block * Q8BlockBytes,
            GgmlType.F16 => columns * 2L,
            _ => columns * 4L,
        };
    }

    /// <summary>
    /// Binds tensor <paramref name="name"/> of <paramref name="file"/> (which must stay open) as
    /// <paramref name="rows"/> rows of <paramref name="columns"/>. A tensor of more than two
    /// dimensions is read flattened - a convolution kernel's [kw, kh, channels, outputs] is one row
    /// of kw * kh * channels per output - so its first dimension must divide a row.
    /// </summary>
    public static WeightMatrix Bind(GgufFile file, string name, int columns, int rows)
    {
        ArgumentNullException.ThrowIfNull(file);
        var tensor = file.Tensor(name) ?? throw new InvalidDataException($"The model has no {name}.");
        if (tensor.Type is not (GgmlType.Q8_0 or GgmlType.F16 or GgmlType.F32))
            throw new NotSupportedException($"{name} is {tensor.Type}; weights are read as Q8_0, F16 or F32.");
        if (columns <= 0 || rows <= 0 || tensor.Elements != (long)columns * rows || columns % tensor.RowLength != 0)
            throw new InvalidDataException($"{name} is [{string.Join(", ", tensor.Dimensions)}], not {rows} rows of {columns}.");
        if (tensor.Type == GgmlType.Q8_0 && columns % Q8Block != 0)
            throw new InvalidDataException($"{name}: a row of {columns} is not whole Q8_0 blocks.");
        return new WeightMatrix(file, tensor, columns, rows);
    }

    /// <summary>The tensor's name.</summary>
    public string Name => _tensor.Name;

    /// <summary>How the weights are held.</summary>
    public GgmlType Type => _tensor.Type;

    /// <summary>Values in a row: the width of an activation row.</summary>
    public int Columns { get; }

    /// <summary>Rows: the width of an output row.</summary>
    public int Rows { get; }

    /// <summary>
    /// The fastest path for a product on this CPU and runtime - or the plain sums while
    /// <see cref="KernelChoice.ScalarOnly"/> holds vector instructions off (S6).
    /// </summary>
    public static KernelPath Best => KernelChoice.Pick(
        Avx2.IsSupported ? KernelPath.Avx2 : Vector128.IsHardwareAccelerated ? KernelPath.Vector128 : KernelPath.Scalar);

    /// <summary>What <paramref name="path"/> multiplies with here, as a log line names it.</summary>
    public static string Named(KernelPath path) => path switch
    {
        KernelPath.Avx2 => "AVX2",
        KernelPath.Vector128 when Dp.IsSupported => "dot-product instructions",
        KernelPath.Vector128 when AdvSimd.Arm64.IsSupported => "widening multiplies",
        KernelPath.Vector128 => "128-bit vectors",
        _ => "plain sums",
    };

    /// <summary>
    /// <paramref name="y"/>[t * Rows + r] = row r of the weight dotted with row t of
    /// <paramref name="x"/> (Columns values each), plus <paramref name="bias"/>[r] when given,
    /// for the first <paramref name="tokens"/> rows, on <paramref name="path"/> (the fastest here
    /// unless given).
    /// </summary>
    public void Multiply(float[] x, int tokens, float[] y, float[]? bias, ProductScratch scratch, WorkerPool? pool, KernelPath? path = null) =>
        Multiply(x, tokens, y, bias, scratch, pool, path ?? Best, (Rows + TileRows - 1) / TileRows);

    /// <summary>
    /// Whether <paramref name="path"/> gives the plain sums' answers on this weight here: its first rows against five
    /// made-up activation rows - four together and one over - both ways. To the last bit for Q8_0, whose blocks are whole
    /// numbers.
    /// </summary>
    /// <remarks>
    /// A PHONE CHECKS ITS OWN VECTORS BEFORE IT TRUSTS THEM. The instructions a phone multiplies with run on no machine this is
    /// built on, so nothing there can say they are right; this says it on the phone itself, in well under a millisecond, and
    /// a wrong answer costs the speed and never the picture.
    /// </remarks>
    internal bool Agrees(KernelPath path)
    {
        const int tokens = 5;
        var random = new Random(Columns);
        var x = new float[tokens * Columns];
        for (var i = 0; i < x.Length; i++) x[i] = (float)(random.NextDouble() * 2 - 1);
        var plain = new float[tokens * Rows];
        var quick = new float[tokens * Rows];
        var scratch = new ProductScratch();
        Multiply(x, tokens, plain, null, scratch, null, KernelPath.Scalar, tiles: 1);
        Multiply(x, tokens, quick, null, scratch, null, path, tiles: 1);
        for (var i = 0; i < plain.Length; i++)
        {
            var near = Type == GgmlType.Q8_0 ? plain[i] == quick[i] : MathF.Abs(plain[i] - quick[i]) <= 1e-5f * MathF.Max(1f, MathF.Abs(plain[i]));
            if (!near) return false;
        }
        return true;
    }

    private void Multiply(float[] x, int tokens, float[] y, float[]? bias, ProductScratch scratch, WorkerPool? pool, KernelPath kernel, int tiles)
    {
        ArgumentNullException.ThrowIfNull(x);
        ArgumentNullException.ThrowIfNull(y);
        ArgumentNullException.ThrowIfNull(scratch);
        ArgumentOutOfRangeException.ThrowIfNegative(tokens);
        if (x.Length < (long)tokens * Columns) throw new ArgumentException($"{tokens} rows of {Columns} do not fit {x.Length} values.", nameof(x));
        if (y.Length < (long)tokens * Rows) throw new ArgumentException($"{tokens} rows of {Rows} do not fit {y.Length} values.", nameof(y));
        if (bias is not null && bias.Length != Rows) throw new ArgumentException($"A bias takes {Rows} values.", nameof(bias));
        if (kernel is not (KernelPath.Scalar or KernelPath.Vector128 or KernelPath.Avx2))
            throw new ArgumentOutOfRangeException(nameof(kernel), kernel, "Products run Scalar, Vector128 or Avx2.");
        if (kernel == KernelPath.Avx2 && !Avx2.IsSupported) throw new PlatformNotSupportedException("AVX2 is not available here.");
        if (tokens == 0) return;

        // The activations in the form this weight's dot product reads.
        var workers = Math.Max(1, pool?.Threads ?? 1);
        switch (Type)
        {
            case GgmlType.Q8_0:
                scratch.Reserve(quants: (long)tokens * Columns, scales: (long)tokens * (Columns / Q8Block), rounded: 0,
                    workers, tileFloats: TileRows * (Columns / Q8Block));
                Q8Activations.QuantizeInto(x.AsSpan(0, tokens * Columns), scratch.Scales, scratch.Quants);
                break;
            case GgmlType.F16:
                scratch.Reserve(quants: 0, scales: 0, rounded: (long)tokens * Columns, workers, tileFloats: TileRows * Columns);
                for (var i = 0; i < tokens * Columns; i++) scratch.Rounded[i] = (float)(Half)x[i];
                break;
            default:
                scratch.Reserve(quants: 0, scales: 0, rounded: 0, workers, tileFloats: 0);
                break;
        }

        var work = scratch.Job;
        work.Set(this, Type == GgmlType.F32 ? x : scratch.Rounded, tokens, y, bias, kernel, tiles);
        try
        {
            if (pool is null) work.Execute(0, 1);
            else pool.Run(work);
        }
        finally
        {
            work.Clear();
        }
    }

    // Output rows [r0, r1) for every activation row, on worker `worker`.
    internal void RunTile(ProductScratch.Work job, int worker, int r0, int r1)
    {
        var data = _file.Pointer(_tensor);
        var tile = job.Scratch.TileFloats[worker];
        var tokens = job.Tokens;
        var bias = job.Bias;
        fixed (float* y = job.Y)
        fixed (float* t = tile)
        {
            if (Type == GgmlType.Q8_0)
            {
                // The tile's weight scales once - every activation row reads them - laid out four
                // rows side by side per block: t[(group * blocks + b) * 4 + row in group].
                var blocks = Columns / Q8Block;
                for (var r = r0; r < r1; r++)
                {
                    var row = data + r * _rowBytes;
                    var at = t + (r - r0) / 4 * blocks * 4 + (r - r0) % 4;
                    for (var b = 0; b < blocks; b++) at[b * 4] = (float)Unsafe.ReadUnaligned<Half>(row + b * Q8BlockBytes);
                }
                fixed (sbyte* xq = job.Scratch.Quants)
                fixed (float* xs = job.Scratch.Scales)
                fixed (float* add = bias)   // null when there is none
                {
                    // FOUR ROWS OF THE WEIGHT AGAINST A FEW ACTIVATION ROWS, then the next four: the widest weight's tile is
                    // 70 KB, more than a phone's first cache, and a whole tile for each activation row fetched it every time.
                    for (var from = 0; from < tokens; from += TokenBlock)
                    {
                        var to = Math.Min(tokens, from + TokenBlock);
                        var r = r0;
                        for (; job.Path != KernelPath.Scalar && r + 4 <= r1; r += 4)
                        {
                            var rows4 = data + r * _rowBytes;
                            var ws = t + (r - r0) / 4 * blocks * 4;
                            if (job.Path == KernelPath.Avx2)
                            {
                                for (var tok = from; tok < to; tok++)
                                {
                                    var sums = DotQ8Avx2x4(rows4, _rowBytes, xq + (long)tok * Columns, xs + (long)tok * blocks, ws, blocks);
                                    if (add != null) sums = Sse.Add(sums, Sse.LoadVector128(add + r));
                                    Sse.Store(y + (long)tok * Rows + r, sums);
                                }
                                continue;
                            }
                            for (var tok = from; tok < to; tok += 4)
                            {
                                // Four activation rows together; where fewer are left, the last goes in again in their place.
                                int b = Math.Min(tok + 1, to - 1), c = Math.Min(tok + 2, to - 1), d = Math.Min(tok + 3, to - 1);
                                DotQ8x4x4(rows4, _rowBytes, ws, blocks, add == null ? null : add + r,
                                    new(xq + (long)tok * Columns, xs + (long)tok * blocks, y + (long)tok * Rows + r),
                                    new(xq + (long)b * Columns, xs + (long)b * blocks, y + (long)b * Rows + r),
                                    new(xq + (long)c * Columns, xs + (long)c * blocks, y + (long)c * Rows + r),
                                    new(xq + (long)d * Columns, xs + (long)d * blocks, y + (long)d * Rows + r));
                            }
                        }
                        for (; r < r1; r++)
                        {
                            var ws = t + (r - r0) / 4 * blocks * 4 + (r - r0) % 4;
                            for (var tok = from; tok < to; tok++)
                            {
                                var sum = DotQ8Scalar(data + r * _rowBytes, xq + (long)tok * Columns, xs + (long)tok * blocks, ws, blocks);
                                y[(long)tok * Rows + r] = add == null ? sum : sum + add[r];
                            }
                        }
                    }
                }
                return;
            }

            // F16 rows are widened once per tile; F32 rows are read where they lie.
            float* rows;
            if (Type == GgmlType.F16)
            {
                for (var r = r0; r < r1; r++)
                {
                    var src = (Half*)(data + r * _rowBytes);
                    var dst = t + (long)(r - r0) * Columns;
                    for (var i = 0; i < Columns; i++) dst[i] = (float)src[i];
                }
                rows = t;
            }
            else
            {
                rows = (float*)(data + r0 * _rowBytes);
            }

            fixed (float* x = job.X)
            {
                for (var tok = 0; tok < tokens; tok++)
                {
                    var xrow = x + (long)tok * Columns;
                    var yrow = y + (long)tok * Rows;
                    for (var r = r0; r < r1; r++)
                    {
                        var w = rows + (long)(r - r0) * Columns;
                        var sum = job.Path switch
                        {
                            KernelPath.Avx2 => DotFloatAvx(w, xrow, Columns),
                            KernelPath.Vector128 => DotFloat128(w, xrow, Columns),
                            _ => DotFloatScalar(w, xrow, Columns),
                        };
                        yrow[r] = bias is null ? sum : sum + bias[r];
                    }
                }
            }
        }
    }

    // The fork's generic Q8_0 x Q8_0 order: an exact integer per block, scaled, summed in order.
    // The row's weight scales are every fourth float from ws (the tile's interleaved layout).
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float DotQ8Scalar(byte* w, sbyte* x, float* xs, float* ws, int blocks)
    {
        var sum = 0f;
        for (var b = 0; b < blocks; b++)
        {
            var q = (sbyte*)(w + b * Q8BlockBytes + 2);
            var v = x + b * Q8Block;
            var isum = 0;
            for (var i = 0; i < Q8Block; i++) isum += q[i] * v[i];
            sum += isum * (ws[b * 4] * xs[b]);
        }
        return sum;
    }

    // Four rows at once, the same sums: each block's 32 products per row multiplied and paired in
    // vector lanes (|q| and v * sign(q) through maddubs - neither operand is -128, so no pair
    // saturates), the four rows' block totals added exactly across lanes together, then each row's
    // total scaled and added to that row's own running sum - one lane a row, block by block, in
    // the scalar order - so every row equals DotQ8Scalar to the last bit.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<float> DotQ8Avx2x4(byte* w, long rowBytes, sbyte* x, float* xs, float* ws, int blocks)
    {
        var ones = Vector256.Create((short)1);
        var sum = Vector128<float>.Zero;
        for (var b = 0; b < blocks; b++)
        {
            var v = Avx.LoadVector256(x + b * Q8Block);
            var at = w + b * Q8BlockBytes + 2;
            var q0 = Avx.LoadVector256((sbyte*)at);
            var q1 = Avx.LoadVector256((sbyte*)(at + rowBytes));
            var q2 = Avx.LoadVector256((sbyte*)(at + 2 * rowBytes));
            var q3 = Avx.LoadVector256((sbyte*)(at + 3 * rowBytes));
            var p0 = Avx2.MultiplyAddAdjacent(Avx2.MultiplyAddAdjacent(Avx2.Abs(q0), Avx2.Sign(v, q0)), ones);
            var p1 = Avx2.MultiplyAddAdjacent(Avx2.MultiplyAddAdjacent(Avx2.Abs(q1), Avx2.Sign(v, q1)), ones);
            var p2 = Avx2.MultiplyAddAdjacent(Avx2.MultiplyAddAdjacent(Avx2.Abs(q2), Avx2.Sign(v, q2)), ones);
            var p3 = Avx2.MultiplyAddAdjacent(Avx2.MultiplyAddAdjacent(Avx2.Abs(q3), Avx2.Sign(v, q3)), ones);
            var h = Avx2.HorizontalAdd(Avx2.HorizontalAdd(p0, p1), Avx2.HorizontalAdd(p2, p3));
            var totals = Sse2.Add(h.GetLower(), h.GetUpper()); // row 0, 1, 2, 3
            var scales = Sse.Multiply(Sse.LoadVector128(ws + b * 4), Vector128.Create(xs[b]));
            sum = Sse.Add(sum, Sse.Multiply(Sse2.ConvertToVector128Single(totals), scales));
        }
        return sum;
    }

    // One activation row: its quantised values, its blocks' scales, and where its four sums go.
    private readonly struct ActivationRow(sbyte* values, float* scales, float* sums)
    {
        public readonly sbyte* Values = values;
        public readonly float* Scales = scales;
        public readonly float* Sums = sums;
    }

    // Four rows against four activation rows on 128-bit vectors, a phone's width: each block's 32 products a row summed exactly
    // (Dot32), the rows' totals brought side by side, then scaled and added to each row's own running sum block by block, in
    // the scalar order - so every sum equals DotQ8Scalar's to the last bit. The bias is added as the sums are written.
    //
    // FETCHING IS WHAT A PHONE PAYS FOR. Measured on the P30's A73 on 2026-12-17 a widening multiply takes 1.25 cycles and a
    // vector load about two, and it is a multiply a cycle at best whatever else is done. Two activation rows to a fetch of the
    // weights left a photo's tower thirty seconds there, so four share it; more would not stay in the registers. Each local is
    // assigned once, because the JIT copies a register to take the lower half of one assigned twice (Ptq1Pair).
    private static void DotQ8x4x4(byte* w, long rowBytes, float* ws, int blocks, float* bias,
        ActivationRow a, ActivationRow b, ActivationRow c, ActivationRow d)
    {
        sbyte* xa = a.Values, xb = b.Values, xc = c.Values, xd = d.Values;
        float* sa = a.Scales, sb = b.Scales, sc = c.Scales, sd = d.Scales;
        var sumA = Vector128<float>.Zero;
        var sumB = Vector128<float>.Zero;
        var sumC = Vector128<float>.Zero;
        var sumD = Vector128<float>.Zero;
        for (var k = 0; k < blocks; k++)
        {
            var at = k * Q8Block;
            var a0 = Vector128.Load(xa + at);
            var a1 = Vector128.Load(xa + at + 16);
            var b0 = Vector128.Load(xb + at);
            var b1 = Vector128.Load(xb + at + 16);
            var c0 = Vector128.Load(xc + at);
            var c1 = Vector128.Load(xc + at + 16);
            var d0 = Vector128.Load(xd + at);
            var d1 = Vector128.Load(xd + at + 16);

            // The weight's rows, one after another: each against all four, then folded with the row before it.
            var row0 = (sbyte*)(w + k * Q8BlockBytes + 2);
            var row1 = row0 + rowBytes;
            var row2 = row1 + rowBytes;
            var row3 = row2 + rowBytes;

            var lo0 = Vector128.Load(row0);
            var hi0 = Vector128.Load(row0 + 16);
            var pa0 = Dot32(lo0, hi0, a0, a1);
            var pb0 = Dot32(lo0, hi0, b0, b1);
            var pc0 = Dot32(lo0, hi0, c0, c1);
            var pd0 = Dot32(lo0, hi0, d0, d1);
            var lo1 = Vector128.Load(row1);
            var hi1 = Vector128.Load(row1 + 16);
            var a01 = Pairs(pa0, Dot32(lo1, hi1, a0, a1));
            var b01 = Pairs(pb0, Dot32(lo1, hi1, b0, b1));
            var c01 = Pairs(pc0, Dot32(lo1, hi1, c0, c1));
            var d01 = Pairs(pd0, Dot32(lo1, hi1, d0, d1));

            var lo2 = Vector128.Load(row2);
            var hi2 = Vector128.Load(row2 + 16);
            var pa2 = Dot32(lo2, hi2, a0, a1);
            var pb2 = Dot32(lo2, hi2, b0, b1);
            var pc2 = Dot32(lo2, hi2, c0, c1);
            var pd2 = Dot32(lo2, hi2, d0, d1);
            var lo3 = Vector128.Load(row3);
            var hi3 = Vector128.Load(row3 + 16);
            var a23 = Pairs(pa2, Dot32(lo3, hi3, a0, a1));
            var b23 = Pairs(pb2, Dot32(lo3, hi3, b0, b1));
            var c23 = Pairs(pc2, Dot32(lo3, hi3, c0, c1));
            var d23 = Pairs(pd2, Dot32(lo3, hi3, d0, d1));

            var scales = Vector128.Load(ws + k * 4);
            sumA += Vector128.ConvertToSingle(Pairs(a01, a23)) * (scales * sa[k]);
            sumB += Vector128.ConvertToSingle(Pairs(b01, b23)) * (scales * sb[k]);
            sumC += Vector128.ConvertToSingle(Pairs(c01, c23)) * (scales * sc[k]);
            sumD += Vector128.ConvertToSingle(Pairs(d01, d23)) * (scales * sd[k]);
        }
        if (bias != null)
        {
            var add = Vector128.Load(bias);
            sumA += add;
            sumB += add;
            sumC += add;
            sumD += add;
        }
        sumA.Store(a.Sums);
        sumB.Store(b.Sums);
        sumC.Store(c.Sums);
        sumD.Store(d.Sums);
    }

    // 32 signed products summed four ways, exactly: by the dot-product instruction (ARMv8.2), else by the widening multiply
    // every 64-bit ARM has - two products of at most 128 x 127 fit in 16 bits, so a pair is added there before it is widened -
    // else by widening first, on any 128-bit vectors. What a lane holds differs; the four together are the same whole number.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Dot32(Vector128<sbyte> q0, Vector128<sbyte> q1, Vector128<sbyte> v0, Vector128<sbyte> v1)
    {
        if (Dp.IsSupported) return Dp.DotProduct(Dp.DotProduct(Vector128<int>.Zero, q0, v0), q1, v1);
        if (AdvSimd.Arm64.IsSupported)
        {
            var lo = AdvSimd.MultiplyWideningUpperAndAdd(AdvSimd.MultiplyWideningLower(q0.GetLower(), v0.GetLower()), q0, v0);
            var hi = AdvSimd.MultiplyWideningUpperAndAdd(AdvSimd.MultiplyWideningLower(q1.GetLower(), v1.GetLower()), q1, v1);
            return AdvSimd.AddPairwiseWideningAndAdd(AdvSimd.AddPairwiseWidening(lo), hi);
        }
        var p0 = Vector128.WidenLower(q0) * Vector128.WidenLower(v0) + Vector128.WidenUpper(q0) * Vector128.WidenUpper(v0);
        var p1 = Vector128.WidenLower(q1) * Vector128.WidenLower(v1) + Vector128.WidenUpper(q1) * Vector128.WidenUpper(v1);
        return Vector128.WidenLower(p0) + Vector128.WidenUpper(p0) + Vector128.WidenLower(p1) + Vector128.WidenUpper(p1);
    }

    // Each neighbouring pair of two vectors added: a's two sums, then b's.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<int> Pairs(Vector128<int> a, Vector128<int> b) =>
        AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.AddPairwise(a, b)
        : Ssse3.IsSupported ? Ssse3.HorizontalAdd(a, b)
        : Vector128.Create(a.GetElement(0) + a.GetElement(1), a.GetElement(2) + a.GetElement(3), b.GetElement(0) + b.GetElement(1), b.GetElement(2) + b.GetElement(3));

    // fp32 products summed in double, as the fork's scalar ggml_vec_dot_f32 and _f16.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float DotFloatScalar(float* w, float* x, int n)
    {
        double sum = 0;
        for (var i = 0; i < n; i++) sum += w[i] * x[i];
        return (float)sum;
    }

    // The same products, eight at a time, summed in double lanes: equal to the scalar path but
    // for the order of the double additions.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float DotFloatAvx(float* w, float* x, int n)
    {
        var lo = Vector256<double>.Zero;
        var hi = Vector256<double>.Zero;
        var i = 0;
        for (; i + 8 <= n; i += 8)
        {
            var p = Avx.Multiply(Avx.LoadVector256(w + i), Avx.LoadVector256(x + i));
            lo = Avx.Add(lo, Avx.ConvertToVector256Double(p.GetLower()));
            hi = Avx.Add(hi, Avx.ConvertToVector256Double(p.GetUpper()));
        }
        var s = Avx.Add(lo, hi);
        double sum = s.GetElement(0) + s.GetElement(1) + s.GetElement(2) + s.GetElement(3);
        for (; i < n; i++) sum += w[i] * x[i];
        return (float)sum;
    }

    // The AVX path's sums on 128-bit vectors: the same eight products a step in the same lanes, so the same answer to the bit.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float DotFloat128(float* w, float* x, int n)
    {
        var s0 = Vector128<double>.Zero;
        var s1 = Vector128<double>.Zero;
        var s2 = Vector128<double>.Zero;
        var s3 = Vector128<double>.Zero;
        var i = 0;
        for (; i + 8 <= n; i += 8)
        {
            var lo = Vector128.Load(w + i) * Vector128.Load(x + i);
            var hi = Vector128.Load(w + i + 4) * Vector128.Load(x + i + 4);
            s0 += Vector128.WidenLower(lo);
            s1 += Vector128.WidenUpper(lo);
            s2 += Vector128.WidenLower(hi);
            s3 += Vector128.WidenUpper(hi);
        }
        s0 += s2;
        s1 += s3;
        double sum = s0.GetElement(0) + s0.GetElement(1) + s1.GetElement(0) + s1.GetElement(1);
        for (; i < n; i++) sum += w[i] * x[i];
        return (float)sum;
    }
}

/// <summary>
/// What a <see cref="WeightMatrix"/> product works in - the activations in the weight's dot-product
/// form and each worker's tile buffer - grown as needed and reused. One product at a time.
/// </summary>
public sealed class ProductScratch
{
    internal sbyte[] Quants = [];
    internal float[] Scales = [];
    internal float[] Rounded = [];
    internal float[][] TileFloats = [];

    internal Work Job { get; }

    /// <summary>An empty scratch; it grows to the products it is used for.</summary>
    public ProductScratch() => Job = new Work(this);

    internal void Reserve(long quants, long scales, long rounded, int workers, int tileFloats)
    {
        if (Quants.Length < quants) Quants = new sbyte[quants];
        if (Scales.Length < scales) Scales = new float[scales];
        if (Rounded.Length < rounded) Rounded = new float[rounded];
        if (TileFloats.Length < workers) Array.Resize(ref TileFloats, workers);
        for (var i = 0; i < workers; i++)
        {
            if (TileFloats[i] is null || TileFloats[i].Length < tileFloats) TileFloats[i] = new float[Math.Max(1, tileFloats)];
        }
    }

    // One product, its output-row tiles handed out to whichever worker is free.
    internal sealed class Work(ProductScratch scratch) : WorkerPool.IWork
    {
        private int _next;
        private int _tiles;

        public ProductScratch Scratch { get; } = scratch;
        public WeightMatrix? Matrix { get; private set; }
        public float[] X { get; private set; } = [];
        public int Tokens { get; private set; }
        public float[] Y { get; private set; } = [];
        public float[]? Bias { get; private set; }
        public KernelPath Path { get; private set; }

        public void Set(WeightMatrix matrix, float[] x, int tokens, float[] y, float[]? bias, KernelPath path, int tiles)
        {
            Matrix = matrix;
            X = x;
            Tokens = tokens;
            Y = y;
            Bias = bias;
            Path = path;
            _tiles = tiles;
            _next = 0;
        }

        public void Clear()
        {
            Matrix = null;
            X = [];
            Y = [];
            Bias = null;
        }

        public void Execute(int worker, int workers)
        {
            var matrix = Matrix!;
            int tile;
            while ((tile = Interlocked.Increment(ref _next) - 1) < _tiles)
            {
                var r0 = tile * WeightMatrix.TileRows;
                matrix.RunTile(this, worker, r0, Math.Min(matrix.Rows, r0 + WeightMatrix.TileRows));
            }
        }
    }
}
