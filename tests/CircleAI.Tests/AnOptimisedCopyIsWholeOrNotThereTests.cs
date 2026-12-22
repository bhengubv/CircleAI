// AnOptimisedCopyIsWholeOrNotThereTests.cs
//
// ONNX Runtime's optimised copy of a model is written the first time the model is opened, which on a phone is when the process
// is likeliest to be ended. Half a copy used to be taken for a good one, and the model never opened again.
//
// Found on 2026-12-16, reading why one press on Find had ended the service on the P30: the copy of a 428 MB model was being
// written when Android ended the process. That time nothing of it had reached the disk.

using CircleAI.Voice;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Xunit;

namespace CircleAI.Tests;

public sealed class AnOptimisedCopyIsWholeOrNotThereTests : IDisposable
{
    // The smallest graph there is: y = x, one number.
    private static readonly byte[] Same = Convert.FromBase64String(
        "CAg6NwoQCgF4EgF5IghJZGVudGl0eRIBZ1oPCgF4EgoKCAgBEgQKAggBYg8KAXkSCgoICAESBAoCCAFCBAoAEA0=");

    private readonly string _root = Directory.CreateTempSubdirectory("optimised-copy-").FullName;
    private readonly string _model;

    public AnOptimisedCopyIsWholeOrNotThereTests()
    {
        _model = Path.Combine(_root, "model.onnx");
        File.WriteAllBytes(_model, Same);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void The_first_open_leaves_one_whole_copy_and_nothing_under_another_name()
    {
        using (var session = OnnxSessionFactory.Open(_model)) Assert.Equal(3f, Run(session, 3f));

        var copy = Copy();
        using var again = new InferenceSession(copy);
        Assert.Equal(5f, Run(again, 5f));
        Assert.Equal(2, Directory.GetFiles(_root).Length);
    }

    [Fact]
    public void Half_a_copy_is_thrown_away_and_the_model_opens_from_itself()
    {
        using (OnnxSessionFactory.Open(_model)) { }
        var copy = Copy();
        File.WriteAllBytes(copy, [.. Same.Take(40), .. new byte[4000]]);       // past the size that is taken for a copy
        Assert.Throws<OnnxRuntimeException>(() => new InferenceSession(copy));

        using (var session = OnnxSessionFactory.Open(_model)) Assert.Equal(7f, Run(session, 7f));
        using var mended = new InferenceSession(Copy());
        Assert.Equal(9f, Run(mended, 9f));
    }

    private string Copy() => Assert.Single(Directory.GetFiles(_root, "*.ort.onnx"));

    private static float Run(InferenceSession session, float x)
    {
        using var results = session.Run([NamedOnnxValue.CreateFromTensor("x", new DenseTensor<float>(new[] { x }, new[] { 1 }))]);
        return results.First().AsTensor<float>()[0];
    }
}
