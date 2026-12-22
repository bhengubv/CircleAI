// SyntheticTower.cs
//
// A vision tower of random weights with every tensor the engine binds, in the types the fleet's Q8_0 towers hold them in:
// the patch kernels F16, the position table, norms and biases F32, every other weight Q8_0. What it makes of a picture means
// nothing, and it makes the same of it every time, so two ways of running it can be held to each other without the real file.

using System.Runtime.InteropServices;
using CircleAI.Inference.Managed.Gguf;

namespace CircleAI.Tests;

internal static class SyntheticTower
{
    public const int Embedding = 128;
    public const int Heads = 2;             // of 64, as the fleet's
    public const int FeedForward = 256;
    public const int PatchSize = 16;
    public const int TokenSide = 32;        // two patches a side

    /// <summary>The tower's GGUF bytes: its tokens <paramref name="projection"/> wide, for a language model as wide.</summary>
    public static byte[] Build(int projection = SyntheticQwen35.Embedding, int layers = 3, int seed = 11)
    {
        static void U32(BinaryWriter w, int v) => w.Write((uint)v);
        static void Half3(BinaryWriter w)
        {
            w.Write((uint)GgufType.Float32);
            w.Write(3UL);
            for (var i = 0; i < 3; i++) w.Write(0.5f);
        }

        var rng = new Random(seed);
        var b = new GgufBuilder()
            .String("general.architecture", "clip")
            .String("general.name", "Toy")
            .Key("clip.has_vision_encoder", GgufType.Bool, w => w.Write((byte)1))
            .String("clip.projector_type", "qwen3vl_merger")
            .Key("clip.use_gelu", GgufType.Bool, w => w.Write((byte)1))
            .Key("clip.vision.embedding_length", GgufType.UInt32, w => U32(w, Embedding))
            .Key("clip.vision.feed_forward_length", GgufType.UInt32, w => U32(w, FeedForward))
            .Key("clip.vision.block_count", GgufType.UInt32, w => U32(w, layers))
            .Key("clip.vision.attention.head_count", GgufType.UInt32, w => U32(w, Heads))
            .Key("clip.vision.patch_size", GgufType.UInt32, w => U32(w, PatchSize))
            .Key("clip.vision.spatial_merge_size", GgufType.UInt32, w => U32(w, 2))
            .Key("clip.vision.projection_dim", GgufType.UInt32, w => U32(w, projection))
            .Key("clip.vision.attention.layer_norm_epsilon", GgufType.Float32, w => w.Write(1e-6f))
            .Key("clip.vision.image_mean", GgufType.Array, Half3)
            .Key("clip.vision.image_std", GgufType.Array, Half3);

        float Near(float centre, float spread) => centre + (float)(rng.NextDouble() * 2 - 1) * spread;

        void Floats(string name, long[] shape, float centre, float spread)
        {
            var data = new float[shape.Aggregate(1L, (a, d) => a * d)];
            for (var i = 0; i < data.Length; i++) data[i] = Near(centre, spread);
            b.Tensor(name, shape, (uint)GgmlType.F32, MemoryMarshal.AsBytes(data.AsSpan()).ToArray());
        }

        void Halves(string name, long[] shape, float spread)
        {
            var data = new Half[shape.Aggregate(1L, (a, d) => a * d)];
            for (var i = 0; i < data.Length; i++) data[i] = (Half)Near(0f, spread);
            b.Tensor(name, shape, (uint)GgmlType.F16, MemoryMarshal.AsBytes(data.AsSpan()).ToArray());
        }

        // Each weight with its bias, as every product of the tower has one.
        void Q8(string name, int columns, int rows)
        {
            var blocks = columns / 32 * rows;
            var data = new byte[blocks * 34];
            for (var i = 0; i < blocks; i++)
            {
                BitConverter.TryWriteBytes(data.AsSpan(i * 34, 2), (Half)(1f / 127f / MathF.Sqrt(columns) * Near(1f, 0.3f)));
                for (var j = 0; j < 32; j++) data[i * 34 + 2 + j] = (byte)(sbyte)rng.Next(-127, 128);
            }
            b.Tensor(name + ".weight", [columns, rows], (uint)GgmlType.Q8_0, data);
            Floats(name + ".bias", [rows], 0f, 0.1f);
        }

        Halves("v.patch_embd.weight", [PatchSize, PatchSize, 3, Embedding], 0.05f);
        Halves("v.patch_embd.weight.1", [PatchSize, PatchSize, 3, Embedding], 0.05f);
        Floats("v.patch_embd.bias", [Embedding], 0f, 0.1f);
        Floats("v.position_embd.weight", [Embedding, 16], 0f, 0.2f);   // a 4x4 table, resized to each picture's grid
        for (var il = 0; il < layers; il++)
        {
            var p = $"v.blk.{il}.";
            Floats(p + "ln1.weight", [Embedding], 1f, 0.1f);
            Floats(p + "ln1.bias", [Embedding], 0f, 0.1f);
            Q8(p + "attn_qkv", Embedding, 3 * Embedding);
            Q8(p + "attn_out", Embedding, Embedding);
            Floats(p + "ln2.weight", [Embedding], 1f, 0.1f);
            Floats(p + "ln2.bias", [Embedding], 0f, 0.1f);
            Q8(p + "ffn_up", Embedding, FeedForward);
            Q8(p + "ffn_down", FeedForward, Embedding);
        }
        Floats("v.post_ln.weight", [Embedding], 1f, 0.1f);
        Floats("v.post_ln.bias", [Embedding], 0f, 0.1f);
        Q8("mm.0", 4 * Embedding, 4 * Embedding);
        Q8("mm.2", 4 * Embedding, projection);
        return b.Build();
    }
}
