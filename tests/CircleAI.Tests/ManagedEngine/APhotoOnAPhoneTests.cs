// APhotoOnAPhoneTests.cs
//
// WHAT A 500x512 PHOTO MET ON THE P30 ON 2026-12-17. The 2B took it with its own vision tower, and turning it into tokens was
// not done after 185 seconds on four big cores: the tower's products had no path for a phone's processor, its attention's
// vectors were a PC's width, and the 256 tokens were to go into the model one at a time after that. Nothing said it was getting
// anywhere, so the ask was stopped at its two minutes; nothing could stop the work, so the process was ended for it.
//
// Held here, on a tower of random weights (SyntheticTower): the phone's path makes the plain path's tokens; each layer is
// progress and a stop lands between two; a picture's tokens go in together with the results they have one at a time; and a turn
// with a photo says it is looking, then reading, and leaves the brain fit for the next question when it is stopped.

using CircleAI.Assistant.Requests;
using CircleAI.Inference;
using CircleAI.Inference.Managed;
using CircleAI.Inference.Managed.Gguf;
using CircleAI.Inference.Managed.Kernels;
using CircleAI.Inference.Managed.Model;
using CircleAI.Inference.Managed.Runtime;
using CircleAI.Inference.Managed.Vision;
using CircleAI.Vision;
using Xunit;

namespace CircleAI.Tests;

public sealed class APhotoOnAPhoneTests : IDisposable
{
    private readonly string _store = Directory.CreateTempSubdirectory("circleai-photo-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_store, recursive: true); }
        catch { /* a mapped file may take a moment to let go */ }
    }

    // ---- the tower ----

    [Theory]
    [InlineData(160, 128)]   // 5x4 tokens, 80 patches: the attention's tiled arithmetic
    [InlineData(128, 96)]    // 4x3 tokens, 48 patches: the small pictures' own
    public void A_phones_vectors_make_the_tokens_the_plain_sums_make(int width, int height)
    {
        GgufBuilder.Read(SyntheticTower.Build(), file =>
        {
            using var pool = new WorkerPool(3);
            var plain = VisionTower.Load(file, pool, KernelPath.Scalar);
            var phone = VisionTower.Load(file, pool, KernelPath.Vector128);
            Assert.Equal(KernelPath.Vector128, phone.Kernel);   // it agreed with the plain sums as it opened

            var want = plain.Encode(Photo(width, height), width * height);
            var got = phone.Encode(Photo(width, height), width * height);
            Assert.Equal((width / SyntheticTower.TokenSide, height / SyntheticTower.TokenSide), (got.Columns, got.Rows));
            var top = want.Values.Max(MathF.Abs);
            for (var i = 0; i < want.Values.Length; i++)
                Assert.True(MathF.Abs(want.Values[i] - got.Values[i]) <= 2e-4f * top, $"value {i}: {got.Values[i]} against {want.Values[i]}");
        });
    }

    [Fact]
    public void Every_layer_is_said_as_it_ends_and_a_stop_lands_between_two()
    {
        GgufBuilder.Read(SyntheticTower.Build(layers: 5), file =>
        {
            var tower = VisionTower.Load(file);
            var said = new List<(int, int)>();
            tower.Encode(Photo(96, 64), 96 * 64, (done, of) => said.Add((done, of)));
            Assert.Equal([(1, 5), (2, 5), (3, 5), (4, 5), (5, 5)], said);

            using var stop = new CancellationTokenSource();
            said.Clear();
            Assert.Throws<OperationCanceledException>(() => tower.Encode(Photo(96, 64), 96 * 64, (done, of) =>
            {
                said.Add((done, of));
                if (done == 2) stop.Cancel();
            }, stop.Token));
            Assert.Equal([(1, 5), (2, 5)], said);
        });
    }

    // ---- its tokens into the model ----

    [Theory]
    [InlineData(8)]
    [InlineData(3)]
    [InlineData(20)]
    public void A_pictures_tokens_go_in_together_with_the_results_they_have_one_at_a_time(int together)
    {
        const int columns = 5, rows = 4, width = SyntheticQwen35.Embedding;
        var random = new Random(20261217);
        var picture = new float[columns * rows * width];
        for (var i = 0; i < picture.Length; i++) picture[i] = (float)(random.NextDouble() * 2 - 1) * 0.5f;

        GgufBuilder.Read(SyntheticQwen35.Build(GgmlType.PTQ1_0), file =>
        {
            using var pool = new WorkerPool(2);
            var model = LanguageModel.Load(file, pool);
            var one = model.NewState(64);
            var many = model.NewState(64);
            var wanted = new float[model.Config.Vocabulary];
            var got = new float[model.Config.Vocabulary];
            foreach (var state in new[] { one, many })
            {
                model.Forward(3, state);
                model.Forward(4, state);
            }

            for (var j = 0; j < columns * rows; j++)
                model.ForwardImageToken(picture.AsSpan(j * width, width), j, columns, rows, one, j == columns * rows - 1 ? wanted : default);
            for (var j = 0; j < columns * rows; j += together)
            {
                var n = Math.Min(together, columns * rows - j);
                var logits = new float[]?[n];
                if (j + n == columns * rows) logits[n - 1] = got;
                model.ForwardImageBatch(picture.AsSpan(j * width, n * width), j, columns, rows, many, logits);
                Assert.Equal(2 + (j + n == columns * rows ? Math.Max(columns, rows) : 0), many.RopePosition);   // until its last token, where it started
            }
            Assert.Equal(wanted, got);
            Assert.Equal((one.Position, one.RopePosition), (many.Position, many.RopePosition));

            // And the words after it stand where they would have.
            model.Forward(5, one, wanted);
            model.Forward(5, many, got);
            Assert.Equal(wanted, got);
        });
    }

    // ---- a turn with a photo ----

    [Fact]
    public async Task A_turn_with_a_photo_says_it_is_looking_and_then_how_much_it_has_read()
    {
        using var brain = SeeingBrain();
        var timing = new TurnTimingRecorder();
        var steps = new List<TurnProgress>();
        timing.Progressed += () => { lock (steps) steps.Add(new TurnProgress(timing.Phase!, timing.ToRead, timing.Read, timing.Written)); };

        var reply = await brain.GenerateResponseAsync([new("user", "What is this?") { ImageBytes = Png(160, 128) }],
            new GenerationOptions { Temperature = 0, MaxTokens = 4, Budget = PowerBudget.None, Timing = timing });
        Assert.True(reply.TokensOut > 0);

        Assert.Equal([1, 2, 3], steps.Where(s => s.Phase == TurnProgress.Looking).Select(s => s.Read));
        Assert.All(steps.Where(s => s.Phase == TurnProgress.Looking), s => Assert.Equal(3, s.ToRead));
        var reading = steps.Where(s => s.Phase == TurnProgress.Reading).ToList();
        Assert.Equal(reply.TokensIn, reading[^1].ToRead);
        Assert.Equal(reading[^1].ToRead, reading[^1].Read);

        // Each step is further on than the one before it, which is what an ask's two minutes count (TurnProgress.Beyond).
        TurnProgress? told = null;
        foreach (var step in steps.Where(s => s.Phase == TurnProgress.Looking))
        {
            Assert.True(step.Beyond(told));
            told = step;
        }
        Assert.True(reading[^1].Beyond(told));
    }

    [Fact]
    public async Task A_photo_is_let_go_of_when_its_answer_is_stopped_and_the_next_question_is_answered()
    {
        using var brain = SeeingBrain();
        var quick = new GenerationOptions { Temperature = 0, MaxTokens = 4, Budget = PowerBudget.None };
        var before = await brain.GenerateResponseAsync([new("user", "Hello")], quick);

        using var stop = new CancellationTokenSource();
        var timing = new TurnTimingRecorder();
        var looked = 0;
        timing.Progressed += () =>
        {
            if (timing.Phase != TurnProgress.Looking) return;
            looked++;
            stop.Cancel();
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => brain.GenerateResponseAsync(
            [new("user", "What is this?") { ImageBytes = Png(160, 128) }],
            new GenerationOptions { Temperature = 0, MaxTokens = 4, Budget = PowerBudget.None, Timing = timing }, stop.Token));
        Assert.Equal(1, looked);   // one layer, not the picture

        var after = await brain.GenerateResponseAsync([new("user", "Hello")], quick);
        Assert.Equal(before.Text, after.Text);
    }

    // ---- the pieces ----

    private ManagedChatGenerator SeeingBrain()
    {
        var path = Path.Combine(_store, "Toy-PTQ1_0.gguf");
        var tower = Path.Combine(_store, "Toy-mmproj-Q8_0.gguf");
        File.WriteAllBytes(path, SyntheticQwen35.Build(GgmlType.PTQ1_0, speaks: true));
        File.WriteAllBytes(tower, SyntheticTower.Build());
        var brain = ManagedChatGenerator.Load(path, new ManagedGeneratorOptions { ContextLength = 256, Threads = 2, PrimedStartDirectory = "", VisionTowerPath = tower });
        Assert.True(brain.CanSee);
        return brain;
    }

    // Colours that run across and down, so no two patches are alike.
    private static RasterImage Photo(int width, int height)
    {
        var image = RasterImage.Filled(width, height, 0, 0, 0);
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
            image.Set(x, y, (byte)(x * 255 / width), (byte)(y * 255 / height), (byte)((x * 7 + y * 13) % 256));
        return image;
    }

    private static byte[] Png(int width, int height) => Photo(width, height).EncodePng();
}
