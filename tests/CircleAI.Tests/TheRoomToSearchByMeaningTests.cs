// TheRoomToSearchByMeaningTests.cs
//
// Searching by meaning opens a 428 MB model, and it is opened only where there is room for it.
//
// ON THE P30 ON 2026-12-16 ONE PRESS ON FIND ENDED THE SERVICE, and some twenty other processes before it. The service was
// asked for a vector, found the model on the disk and opened it; nobody had asked what memory the phone had. The search by
// words that stands beside it needs none of that, and is what Find does where the model does not fit.

using System.Text;
using CircleAI.Embeddings;
using CircleAI.Inference.Managed.Runtime;
using Xunit;

namespace CircleAI.Tests;

// ALONE, because what memory there is, is said for the whole process.
[Collection(nameof(TheEngineAloneCollection))]
public sealed class TheRoomToSearchByMeaningTests : IDisposable
{
    private const long Mb = 1L << 20;
    private const long Granite = 428_102_968;   // the model's graph, as it is catalogued

    private readonly string _root = Directory.CreateTempSubdirectory("room-to-search-").FullName;
    private readonly Func<PhoneMemory>? _reading = MemoryNow.ReadingForTest;

    public void Dispose()
    {
        MemoryNow.ReadingForTest = _reading;
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Theory]
    [InlineData(737, false)]    // the P30 a minute after the service came back
    [InlineData(1106, false)]   // the most it was seen with that day, the brain's layers just let go
    [InlineData(1224, false)]
    [InlineData(1225, true)]    // three times the graph
    [InlineData(2600, true)]    // a phone with room
    public void It_is_opened_where_there_is_three_times_its_size(long available, bool opened) =>
        Assert.Equal(opened, MeaningModel.HasRoom(Granite, available * Mb));

    [Fact]
    public void A_device_that_does_not_say_what_it_has_is_not_refused() => Assert.True(MeaningModel.HasRoom(Granite, null));

    // THE ROOM IS ASKED EVERY TIME UNTIL THE MODEL IS OPEN: a phone that was short is asked again at the next search, and
    // one that had the room a moment ago may not have it now.
    [Fact]
    public void Short_of_memory_there_is_no_encoder_and_with_the_room_there_is_one()
    {
        var graph = Path.Combine(_root, "model.onnx");
        File.WriteAllBytes(graph, new byte[1000]);
        var pieces = Path.Combine(_root, "sentencepiece.bpe.model");
        File.WriteAllBytes(pieces, OnePiece());

        MemoryNow.ReadingForTest = () => new PhoneMemory(2999, null, null);
        Assert.Null(MeaningModel.Over(graph, pieces));

        MemoryNow.ReadingForTest = () => new PhoneMemory(3000, null, null);
        var encoder = MeaningModel.Over(graph, pieces);
        Assert.NotNull(encoder);
        Assert.False(encoder.IsOpen);                         // nothing has been embedded, so nothing is held
        Assert.Same(encoder, MeaningModel.Over(graph, pieces));

        MemoryNow.ReadingForTest = () => new PhoneMemory(2999, null, null);
        Assert.Null(MeaningModel.Over(graph, pieces));
    }

    // A SentencePiece model of one ordinary piece, as the format lays it out: field 1 a piece, with its text (1), its score
    // (2) and its type (3, where 1 is ordinary).
    private static byte[] OnePiece()
    {
        var text = Encoding.UTF8.GetBytes("a");
        byte[] piece = [0x0A, (byte)text.Length, .. text, 0x15, .. BitConverter.GetBytes(0f), 0x18, 1];
        return [0x0A, (byte)piece.Length, .. piece];
    }
}
