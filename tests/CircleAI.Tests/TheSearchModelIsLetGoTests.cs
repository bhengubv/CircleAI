// TheSearchModelIsLetGoTests.cs
//
// The embedding model gives its memory back when nobody has searched for a while, and opens again when somebody does.
//
// It stayed open for as long as the service ran: 416 to 459 MB after one search (measured on a PC, 2026-12-16), on phones
// where the brain beside it is let go after three quiet minutes to give the person's other apps room.

using System.Text;
using CircleAI.Embeddings;
using Xunit;

namespace CircleAI.Tests;

public sealed class TheSearchModelIsLetGoTests : IDisposable
{
    // A sentence encoder in name only: ids and a mask in, one number for each position out.
    private static readonly byte[] Toy = Convert.FromBase64String(
        "CAg6yQEKHwoJaW5wdXRfaWRzEgFmIgRDYXN0KgkKAnRvGAGgAQIKJwoBZgoEYXhlcxIRbGFzdF9oaWRkZW5fc3RhdGUiCVVuc3F1ZWV6ZRIDdG95Kg0IARAHOgECQgRheGVzWhwKCWlucHV0X2lkcxIPCg0IBxIJCgIIAQoDEgFuWiEKDmF0dGVudGlvbl9tYXNrEg8KDQgHEgkKAggBCgMSAW5iKAoRbGFzdF9oaWRkZW5fc3RhdGUSEwoRCAESDQoCCAEKAxIBbgoCCAFCBAoAEA0=");

    private readonly string _root = Directory.CreateTempSubdirectory("let-go-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void After_its_rest_it_is_closed_and_the_next_sentence_opens_it_again()
    {
        using var encoder = Encoder();
        Assert.False(encoder.LetGoAfter(TimeSpan.Zero));          // nothing is open yet, so there is nothing to give back

        var before = encoder.Embed("a b");
        Assert.True(encoder.IsOpen);
        Assert.False(encoder.LetGoAfter(TimeSpan.FromMinutes(3)));   // used a moment ago
        Assert.True(encoder.IsOpen);

        Assert.True(encoder.LetGoAfter(TimeSpan.Zero));
        Assert.False(encoder.IsOpen);

        Assert.Equal(before, encoder.Embed("a b"));
        Assert.True(encoder.IsOpen);
    }

    private OnnxTextEmbedder Encoder()
    {
        var graph = Path.Combine(_root, "toy.onnx");
        File.WriteAllBytes(graph, Toy);
        var pieces = Path.Combine(_root, "sentencepiece.bpe.model");
        File.WriteAllBytes(pieces, [.. Piece("<unk>", 2), .. Piece("\u2581a", 1), .. Piece("\u2581b", 1)]);
        return new OnnxTextEmbedder(graph, pieces);
    }

    // One entry of a SentencePiece model: field 1 a piece, its text (1), its score (2) and its type (3).
    private static byte[] Piece(string text, byte type)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        byte[] body = [0x0A, (byte)bytes.Length, .. bytes, 0x15, .. BitConverter.GetBytes(0f), 0x18, type];
        return [0x0A, (byte)body.Length, .. body];
    }
}
