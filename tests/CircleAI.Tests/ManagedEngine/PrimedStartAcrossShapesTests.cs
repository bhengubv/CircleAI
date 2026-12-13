// PrimedStartAcrossShapesTests.cs
//
// STARDUST, 2026-12-12: the balance packs the brain's working memory tighter as the watch heats - four bits a coordinate,
// then three, then two - and a primed start was kept per working memory, so the tools turn read at four bits was no start
// for the brain at two: 609 tokens, twenty-five minutes, and tool turns answered without their tools until the watch
// cooled. A start kept at as many bits or more is now made into the tighter one's (ModelState.ReadAs,
// ManagedChatGenerator.ConvertPrimed), and the finest start of a system turn is kept beside the newest ones.
//
// Pinned with no model: the recurrent layers come over as they are; the same bits in another context are the same codes;
// fewer bits hold what a read at fewer bits would have held, to within one finer step; a finer working memory is never
// made from a coarser one, nor a start put in a context too short for it. And with the 2B, when it is on this machine
// (says SKIPPED otherwise): a brain at two bits takes up the start a brain at fp16 read and reads none of it again, and the
// fp16 start outlives three newer ones, so the brain that cools back to it finds it.

using CircleAI.Core;
using CircleAI.Core.Compression;
using CircleAI.Inference;
using CircleAI.Inference.Managed;
using CircleAI.Inference.Managed.Model;
using Xunit;
using Xunit.Abstractions;

namespace CircleAI.Tests;

public sealed class PrimedStartAcrossShapesTests(ITestOutputHelper output)
{
    // A qwen35 of four layers, the last full attention, with the 2B's two KV heads of 256.
    private static readonly ModelConfig Small = new(Layers: 4, Embedding: 16, FeedForward: 16, Heads: 4, KvHeads: 2, HeadDim: 256,
        RopeDims: 64, RopeBase: 10000f, RmsEps: 1e-6f, FullAttentionInterval: 4, ContextLength: 64, ConvKernel: 4,
        SsmInner: 8, SsmState: 4, SsmGroups: 1, SsmHeads: 2, Vocabulary: 32);

    private const int Attention = 3;   // the one full-attention layer of Small

    private static float[] Gaussian(int n, int seed)
    {
        var random = new Random(seed);
        var v = new float[n];
        for (var i = 0; i < n; i++)
            v[i] = (float)(Math.Sqrt(-2.0 * Math.Log(1.0 - random.NextDouble())) * Math.Cos(2.0 * Math.PI * random.NextDouble()));
        return v;
    }

    // A state as a brain at `mode` would hold `count` tokens: the recurrent layers something, every key and value Gaussian.
    private static (ModelState State, float[][] Keys) Filled(KvCompressionMode mode, int capacity, int count)
    {
        var state = new ModelState(Small, capacity, mode);
        var random = new Random(5);
        foreach (var layer in state.Conv.Where(l => l is not null)) for (var i = 0; i < layer.Length; i++) layer[i] = (float)random.NextDouble();
        foreach (var layer in state.Ssm.Where(l => l is not null)) for (var i = 0; i < layer.Length; i++) layer[i] = (float)random.NextDouble();
        var width = Small.KvHeads * Small.HeadDim;
        var keys = new float[count][];
        for (var t = 0; t < count; t++)
        {
            keys[t] = Gaussian(width, t);
            var values = Gaussian(width, 1000 + t);
            if (state.Turbo[Attention] is { } turbo)
            {
                turbo.Write(t, keys[t], values);
                continue;
            }
            for (var i = 0; i < width; i++)
            {
                state.Keys[Attention][t * width + i] = (Half)keys[t][i];
                state.Values[Attention][t * width + i] = (Half)values[i];
            }
        }
        state.Position = count;
        state.RopePosition = count;
        return (state, keys);
    }

    private static byte[] Written(ModelState state)
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true)) state.Write(writer, Small);
        return stream.ToArray();
    }

    private static ModelState Converted(byte[] written, KvCompressionMode mode, int capacity, out KvCompressionMode from)
    {
        var target = new ModelState(Small, capacity, mode);
        using var reader = new BinaryReader(new MemoryStream(written));
        from = ModelState.ReadAs(reader, Small, target);
        return target;
    }

    [Fact]
    public void The_same_bits_in_another_context_are_the_same_codes_and_the_recurrent_layers_come_over_as_they_are()
    {
        // ShortContext: the same working memory in half the context.
        var (source, _) = Filled(KvCompressionMode.TurboQuant4Bit, capacity: 64, count: 20);
        var written = Written(source);

        var shorter = Converted(written, KvCompressionMode.TurboQuant4Bit, capacity: 32, out var from);

        Assert.Equal(KvCompressionMode.TurboQuant4Bit, from);
        Assert.Equal((20, 20), (shorter.Position, shorter.RopePosition));
        // Written again it is the same bytes, but for the capacity: the tenth number of its shape, after the magic.
        var again = Written(shorter);
        const int capacityAt = 8 + 9 * 4;
        Assert.Equal(written.Length, again.Length);
        Assert.Equal(written[..capacityAt], again[..capacityAt]);
        Assert.Equal(written[(capacityAt + 4)..], again[(capacityAt + 4)..]);
    }

    [Theory]
    [InlineData(KvCompressionMode.TurboQuant4Bit, KvCompressionMode.TurboQuant3Bit)]
    [InlineData(KvCompressionMode.TurboQuant4Bit, KvCompressionMode.TurboQuant2Bit)]
    [InlineData(KvCompressionMode.TurboQuant3Bit, KvCompressionMode.TurboQuant2Bit)]
    [InlineData(KvCompressionMode.Off, KvCompressionMode.TurboQuant2Bit)]
    public void Fewer_bits_hold_what_a_read_at_fewer_bits_would_have_held(KvCompressionMode finer, KvCompressionMode coarser)
    {
        const int count = 40;
        var (source, keys) = Filled(finer, capacity: 64, count);
        var converted = Converted(Written(source), coarser, capacity: 64, out var from);
        var (read, _) = Filled(coarser, capacity: 64, count);   // a brain that read the same tokens at the coarser one
        Assert.Equal(finer, from);

        // Code for code nearly all the same - they differ where a coordinate sat within one finer step of a coarser boundary -
        // and the norms as they were read.
        var dim = Small.HeadDim;
        var (mine, mineValue, theirs, theirsValue) = (new float[dim], new float[dim], new float[dim], new float[dim]);
        var (same, all) = (0, 0);
        for (var t = 0; t < count; t++)
        {
            for (var head = 0; head < Small.KvHeads; head++)
            {
                converted.Turbo[Attention]!.Coded(t, head, mine, out var keyNorm, mineValue, out var valueNorm);
                read.Turbo[Attention]!.Coded(t, head, theirs, out var readKeyNorm, theirsValue, out var readValueNorm);
                for (var j = 0; j < dim; j++)
                {
                    all += 2;
                    if (mine[j] == theirs[j]) same++;
                    if (mineValue[j] == theirsValue[j]) same++;
                }
                Assert.True(Math.Abs(keyNorm - readKeyNorm) <= 1e-2 * readKeyNorm, $"key norm {keyNorm} against {readKeyNorm}");
                Assert.True(Math.Abs(valueNorm - readValueNorm) <= 1e-2 * readValueNorm, $"value norm {valueNorm} against {readValueNorm}");
            }
        }
        var share = (double)same / all;

        // And attention on them follows exact attention as closely as a read at those bits does.
        var query = Gaussian(dim, 77);
        var (exact, fromConverted, fromRead) = (new float[count], new float[count], new float[count]);
        for (var t = 0; t < count; t++)
            for (var j = 0; j < dim; j++) exact[t] += query[j] * keys[t][dim + j];
        converted.Turbo[Attention]!.Scores(1, query, count, fromConverted);
        read.Turbo[Attention]!.Scores(1, query, count, fromRead);
        var (convertedFit, readFit) = (Correlation(fromConverted, exact), Correlation(fromRead, exact));

        output.WriteLine($"{finer} -> {coarser}: {share:P1} of the codes a coarser read's; scores correlate {convertedFit:F4}, a read's {readFit:F4}");
        Assert.True(share >= 0.9, $"only {share:P1} of the codes are what a read at {coarser} holds");
        Assert.True(convertedFit >= readFit - 0.02, $"scores correlate {convertedFit:F4} against a read's {readFit:F4}");

        // The recurrent layers as they were: no working memory holds them differently.
        for (var layer = 0; layer < Attention; layer++)
        {
            Assert.Equal(source.Conv[layer], converted.Conv[layer]);
            Assert.Equal(source.Ssm[layer], converted.Ssm[layer]);
        }
    }

    [Fact]
    public void A_finer_working_memory_is_never_made_from_a_coarser_one_nor_a_start_put_in_a_context_too_short_for_it()
    {
        var (two, _) = Filled(KvCompressionMode.TurboQuant2Bit, capacity: 64, count: 20);
        Assert.Throws<NotSupportedException>(() => Converted(Written(two), KvCompressionMode.TurboQuant4Bit, 64, out _));
        Assert.Throws<NotSupportedException>(() => Converted(Written(two), KvCompressionMode.Off, 64, out _));

        var (four, _) = Filled(KvCompressionMode.TurboQuant4Bit, capacity: 64, count: 20);
        Assert.Throws<InvalidDataException>(() => Converted(Written(four), KvCompressionMode.TurboQuant2Bit, 16, out _));

        // Nor into keys of the Prod form, whose residual the codes do not carry.
        var prod = new ModelState(Small, 64, KvCompressionMode.TurboQuant2Bit, TurboQuantForm.Prod);
        Assert.Throws<NotSupportedException>(() => ModelState.ReadAs(new BinaryReader(new MemoryStream(Written(four))), Small, prod));
    }

    private static double Correlation(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        double ma = 0, mb = 0;
        for (var i = 0; i < a.Length; i++)
        {
            ma += a[i];
            mb += b[i];
        }
        ma /= a.Length;
        mb /= b.Length;
        double ab = 0, aa = 0, bb = 0;
        for (var i = 0; i < a.Length; i++)
        {
            ab += (a[i] - ma) * (b[i] - mb);
            aa += (a[i] - ma) * (a[i] - ma);
            bb += (b[i] - mb) * (b[i] - mb);
        }
        return ab / Math.Sqrt(aa * bb);
    }

    // ── with the 2B ─────────────────────────────────────────────────────────

    private static readonly CircleAI.Tools.ToolDefinition[] Weather =
    [
        new()
        {
            Name = "get_weather",
            Description = "The weather now in a city",
            Parameters = new Dictionary<string, CircleAI.Tools.ToolParameter> { ["location"] = new() { Type = "string", Description = "The city" } },
            RequiredParameters = ["location"],
        },
    ];

    private static GenerationOptions Greedy(int maxTokens, TurnTimingRecorder? timing = null) =>
        new() { Temperature = 0, MaxTokens = maxTokens, Budget = PowerBudget.None, Timing = timing };

    private static ManagedChatGenerator Load(string path, string folder, KvCompressionMode mode) =>
        ManagedChatGenerator.Load(path, new ManagedGeneratorOptions { ContextLength = 1024, PrimedStartDirectory = folder, KvMode = mode });

    private static (ChatMessage[] Seed, ChatMessage[] Asked) Turns()
    {
        var persona = $"You are B!, an assistant on a phone. {Guid.NewGuid():N}";
        return ([new("system", persona), new("user", ".")], [new("system", persona), new("user", "What is the weather in Paris right now?")]);
    }

    private static string Folder() => Path.Combine(Path.GetTempPath(), $"circleai-shapes-{Guid.NewGuid():N}");

    private static void Gone(string folder)
    {
        try { Directory.Delete(folder, recursive: true); } catch (DirectoryNotFoundException) { }
    }

    [Fact]
    public async Task A_brain_at_two_bits_takes_up_the_start_read_at_fp16_without_reading_it_again()
    {
        var path = Bonsai2Model.TwoB();
        if (path is null)
        {
            output.WriteLine(Bonsai2Model.Missing);
            return;
        }

        var folder = Folder();
        try
        {
            var (seed, asked) = Turns();

            // Read in the gaps by the brain as built, cool.
            using (var cool = Load(path, folder, KvCompressionMode.Off))
                Assert.True(await cool.PrimeAsync(seed, Weather));

            // Built again at two bits, hot: the tools are not to read again.
            using (var hot = Load(path, folder, KvCompressionMode.TurboQuant2Bit))
            {
                Assert.InRange(hot.Unread(asked, Weather), 1, 40);
                var timing = new TurnTimingRecorder();
                var answer = await hot.GenerateAsync(asked, Greedy(12, timing).WithTools(Weather));
                Assert.Equal("primed-convert", timing.KvPath);
                Assert.False(string.IsNullOrWhiteSpace(answer));
                output.WriteLine($"{timing.PrefillMs} ms to read the question at two bits after the fp16 start: {answer}");
            }

            // And kept under the two-bit brain's own name: the next one reads it from disk.
            using var next = Load(path, folder, KvCompressionMode.TurboQuant2Bit);
            var again = new TurnTimingRecorder();
            await next.GenerateAsync(asked, Greedy(1, again).WithTools(Weather));
            Assert.Equal("primed-disk", again.KvPath);
        }
        finally
        {
            Gone(folder);
        }
    }

    [Fact]
    public async Task The_finest_start_of_a_system_turn_outlives_newer_starts_so_a_brain_that_cools_finds_it()
    {
        var path = Bonsai2Model.TwoB();
        if (path is null)
        {
            output.WriteLine(Bonsai2Model.Missing);
            return;
        }

        var folder = Folder();
        try
        {
            var (seed, asked) = Turns();

            // The tools turn read at two bits, then at fp16 - which is never made from two bits, so it is read too - and
            // the fp16 start the oldest file in the folder, as the start a brain stepped down from is.
            using (var hot = Load(path, folder, KvCompressionMode.TurboQuant2Bit)) Assert.True(await hot.PrimeAsync(seed, Weather));
            using (var cool = Load(path, folder, KvCompressionMode.Off)) Assert.True(await cool.PrimeAsync(seed, Weather));
            var starts = new DirectoryInfo(folder).GetFiles("*.primed").OrderBy(f => f.LastWriteTimeUtc).ToList();
            Assert.Equal(2, starts.Count);
            File.SetLastWriteTimeUtc(starts[1].FullName, DateTime.UtcNow.AddHours(-1));   // the fp16 one, written last

            // Three newer system turns at two bits: the newest four starts are kept, and the fp16 one beside them.
            using (var hot = Load(path, folder, KvCompressionMode.TurboQuant2Bit))
            {
                for (var i = 0; i < 3; i++)
                    await hot.GenerateAsync([new("system", $"You are B!, on a watch. {Guid.NewGuid():N}"), new("user", "Hello!")], Greedy(1));
            }
            Assert.Equal(5, Directory.GetFiles(folder, "*.primed").Length);

            // Cool again, the brain as built finds its own.
            using var cooled = Load(path, folder, KvCompressionMode.Off);
            var back = new TurnTimingRecorder();
            await cooled.GenerateAsync(asked, Greedy(1, back).WithTools(Weather));
            Assert.Equal("primed-disk", back.KvPath);
        }
        finally
        {
            Gone(folder);
        }
    }
}
