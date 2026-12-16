// AStoppedPassCountsItsTimeTests.cs
//
// STARDUST, THE READ-AHEAD'S COLD RUN (2026-12-15): the answer's reading hit the deadline part-way through a pass, and
// nothing said where that pass's five minutes had gone - the products, the tables, the flash - because a pass adds its
// time and its page faults to the counts only when it finishes. A pass stopped part-way (LanguageModel.Interrupt) counts
// them too now: its time is in TakeTimes' total and parts, and no token it did not finish is counted as one.

using CircleAI.Inference.Managed.Gguf;
using CircleAI.Inference.Managed.Model;
using CircleAI.Inference.Managed.Runtime;
using Xunit;

namespace CircleAI.Tests;

public sealed class AStoppedPassCountsItsTimeTests
{
    private const int Layers = 4;

    // Stops a pass before its `at`-th layer (counting from 1).
    private static Func<bool> StopBefore(int at)
    {
        var asked = 0;
        return () => ++asked == at;
    }

    [Fact]
    public void A_token_stopped_part_way_counts_its_time_and_no_token()
    {
        GgufBuilder.Read(SyntheticQwen35.Build(GgmlType.PTQ1_0, layers: Layers), file =>
        {
            using var pool = new WorkerPool(2);
            var model = LanguageModel.Load(file, pool, headFromStore: false, pairedOverride: false);
            var state = model.NewState(16);
            model.TakeTimes();

            model.Interrupt = StopBefore(3);   // two layers run, then the stop
            Assert.Throws<OperationCanceledException>(() => model.Forward(1, state));
            model.Interrupt = null;

            var times = model.TakeTimes();
            Assert.Equal(0, times.Tokens);
            Assert.True(times.Products > TimeSpan.Zero, "the two layers that ran did no products");
            Assert.True(times.Total >= times.Products, $"the stopped pass's time is not in the total: {times}");
        });
    }

    [Fact]
    public void A_batch_stopped_part_way_counts_its_time_and_no_token()
    {
        GgufBuilder.Read(SyntheticQwen35.Build(GgmlType.PTQ1_0, layers: Layers), file =>
        {
            using var pool = new WorkerPool(2);
            var model = LanguageModel.Load(file, pool, headFromStore: false, pairedOverride: false);
            var state = model.NewState(16);
            model.TakeTimes();

            model.Interrupt = StopBefore(3);
            Assert.Throws<OperationCanceledException>(() => model.ForwardBatch([3, 1, 4, 1], state, new float[]?[4]));
            model.Interrupt = null;

            var times = model.TakeTimes();
            Assert.Equal(0, times.Tokens);
            Assert.True(times.Products > TimeSpan.Zero, "the two layers that ran did no products");
            Assert.True(times.Total >= times.Products, $"the stopped pass's time is not in the total: {times}");
        });
    }

    [Fact]
    public void A_whole_pass_after_a_stopped_one_counts_as_before()
    {
        GgufBuilder.Read(SyntheticQwen35.Build(GgmlType.PTQ1_0, layers: Layers), file =>
        {
            using var pool = new WorkerPool(2);
            var model = LanguageModel.Load(file, pool, headFromStore: false, pairedOverride: false);
            var state = model.NewState(16);

            model.Interrupt = StopBefore(2);
            Assert.Throws<OperationCanceledException>(() => model.Forward(1, state));
            model.Interrupt = null;
            model.TakeTimes();

            var fresh = model.NewState(16);
            model.Forward(1, fresh);
            var times = model.TakeTimes();
            Assert.Equal(1, times.Tokens);
            Assert.True(times.Total >= times.Products);
        });
    }
}
