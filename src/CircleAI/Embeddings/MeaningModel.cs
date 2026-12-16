// MeaningModel.cs
//
// The embedding model setup fetched, opened once where it lies (OPEN-GAPS A7).
//
// WHAT IS ON DISK IS WHAT IS USED, and nothing is downloaded from here. Setup fetches the
// model as "search by meaning" when the phone has room for it; until then this answers null
// and every search goes on by its words. So it does on a phone that has not the memory to open
// it (RoomToOpen): the model can be there and still be too much.

using System;
using System.IO;
using System.Linq;
using CircleAI.Core;
using CircleAI.Core.Logging;
using CircleAI.Core.Models;
using CircleAI.Inference;
using CircleAI.Inference.Managed.Runtime;

namespace CircleAI.Embeddings;

/// <summary>Finds and opens the installed text-embedding model.</summary>
public static class MeaningModel
{
    private static readonly object Gate = new();
    private static OnnxTextEmbedder? _open;
    private static string? _openPath;

    /// <summary>The memory a device must have available before the model is opened, in sizes of its graph.</summary>
    /// <remarks>
    /// THE FIRST SEARCH BY MEANING ON A PHONE ENDED THE SERVICE (2026-12-16). Find was pressed on the P30, nothing here asked
    /// what memory there was, and within ten seconds Android had ended some twenty processes for it: the messenger, the
    /// keyboard, Google's services, and at 19:16:36 this service. It was back at 19:19:43, when a broadcast started it;
    /// Android had put its own restart off for 397 seconds. It had never happened because there had never been a recording
    /// to search.
    /// <para>
    /// THREE, FROM WHAT OPENING IT TAKES. Measured on a PC, the 408 MB graph takes 1.4 times its size to open and holds its
    /// size, or a little more, for as long as the service runs. The first time, an optimised copy of it is written as well
    /// (OnnxSessionFactory): its size again, in pages the phone cannot drop until they are on flash. What is left of the
    /// three is for the brain beside it, which answers from flash, word by word, once it cannot hold its layers.
    /// </para>
    /// </remarks>
    public const int RoomToOpen = 3;

    /// <summary>
    /// Whether a device with <paramref name="available"/> bytes of memory can open a graph of <paramref name="graphBytes"/>;
    /// true where the device does not say what it has.
    /// </summary>
    internal static bool HasRoom(long graphBytes, long? available) =>
        available is not { } room || room >= graphBytes * RoomToOpen;

    /// <summary>
    /// The encoder for the installed embedding model in <paramref name="storageDir"/>, or null
    /// when none is there, when the one there is not an ONNX graph with its SentencePiece model,
    /// or when there is not the memory to open it now (<see cref="RoomToOpen"/>).
    /// </summary>
    public static OnnxTextEmbedder? Installed(string? storageDir)
    {
        lock (Gate)
        {
            // ONE THAT IS OPEN TAKES NOTHING MORE. One that is not yet is asked for its room each time.
            if (_open is { IsOpen: true } && File.Exists(_openPath)) return _open;

            using var registry = new ModelRegistryService();
            using var loader = new BundleModelLoader(storageDir, registry);
            var entry = registry.AllModels
                .Where(m => m.Modality == ModelModality.Embedding && !m.Retired)
                .FirstOrDefault(m => loader.ModelPresent(m.Name));
            if (entry is null) return null;

            var graph = loader.GetModelPath(entry.Name);
            if (!graph.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase)) return null;   // an MNN bundle

            var pieces = Directory
                .EnumerateFiles(Path.GetDirectoryName(graph)!, "*.model", SearchOption.AllDirectories)
                .FirstOrDefault();
            if (pieces is null) return null;
            return Over(graph, pieces);
        }
    }

    /// <summary>The encoder over <paramref name="graph"/>, kept for the next call; null without the room to open it.</summary>
    internal static OnnxTextEmbedder? Over(string graph, string pieces)
    {
        lock (Gate)
        {
            var size = new FileInfo(graph).Length;
            var available = MemoryNow.AvailableBytes();
            if (!HasRoom(size, available))
            {
                CircleLog.Info("Search", FormattableString.Invariant(
                    $"by words only: opening the {size / 1048576.0:F0} MB embedding model wants {size * RoomToOpen / 1048576.0:F0} MB available, and there is {available / 1048576.0:F0} MB"));
                return null;
            }
            if (_open is not null && string.Equals(_openPath, graph, StringComparison.Ordinal)) return _open;

            _open?.Dispose();
            _open = new OnnxTextEmbedder(graph, pieces);
            _openPath = graph;
            return _open;
        }
    }
}
