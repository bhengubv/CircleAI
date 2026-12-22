// SyntheticQwen35.cs
//
// A tiny qwen35 model written as GGUF bytes, field by field, in either ternary packing - the same
// trits and scales in both - so the model's wiring can be tested without the real Bonsai files:
// two layers (one Gated DeltaNet, one full attention), widths of whole Q8_K blocks except the
// feed-forward's 384, which is three PQ2_0 blocks and so takes the fork's Q8_0 fallback.

using System.Runtime.InteropServices;
using CircleAI.Inference.Managed.Gguf;
using CircleAI.Inference.Managed.Kernels;

namespace CircleAI.Tests;

internal static class SyntheticQwen35
{
    public const int Embedding = 256;
    public const int FeedForward = 384;
    public const int Heads = 2;
    public const int KvHeads = 1;
    public const int HeadDim = 128;
    public const int SsmInner = 256;
    public const int SsmState = 128;
    public const int SsmGroups = 1;
    public const int SsmHeads = 2;
    public const int ConvKernel = 4;
    public const int Vocabulary = 32;
    public const int Layers = 2;
    public const int ConvChannels = SsmInner + 2 * SsmGroups * SsmState;

    /// <summary>The model's GGUF bytes with its ternary weights in <paramref name="packing"/>.</summary>
    /// <param name="packing">PTQ1_0 or PQ2_0.</param>
    /// <param name="seed">The weights: the same seed gives the same trits and scales in either packing.</param>
    /// <param name="mixedPacking">Writes one weight in the other packing, which the model must refuse.</param>
    /// <param name="mtp">Adds a multi-token-prediction head after the trunk (blk.2, Q8_0), as the fleet's PQ2_0-MTP files carry.</param>
    /// <param name="head">Whether the head is the embedding table read forward (tied, the 2B) or a table of its own (the 27B):
    /// its own rows, or the embedding's rows copied into a table of its own. Written last, so the trunk is the tied model's.</param>
    /// <param name="bf16Gates">Writes the DeltaNet gates (ssm_beta, ssm_alpha) in BF16, as the 27B keeps them: the same values,
    /// rounded to BF16.</param>
    /// <param name="layers">Layers in the trunk, DeltaNet and full attention by turns: more than two give a stream of layers
    /// a ring to go round.</param>
    /// <param name="quietLayer">A layer that adds nothing to any word: its ffn_down and its mixing's output (ssm_out or
    /// attn_output) scaled to zero, every other weight as it would be. -1 for none.</param>
    /// <param name="folded">The kinds of trunk weight ("ffn_down", "ffn_gate" ...) that fold a Hadamard rotation into their
    /// input, as Bonsai 2's files do (prism.hadamard, version 1, blocks of 128, no signs): the same trits, read through a
    /// turned input. Null for none.</param>
    /// <param name="speaks">Gives the model a tokenizer and a chat template, so the engine's generator can open it and take
    /// a turn: a token a byte and sixteen markers (<see cref="SpeakingVocabulary"/> tokens), no merges, ChatML turns, and a
    /// context of 4,096. Its weights are as random as ever: what it says means nothing, and it says the same every time.</param>
    public static byte[] Build(GgmlType packing, int seed = 7, bool mixedPacking = false, bool mtp = false,
        Head head = Head.Tied, bool bf16Gates = false, int layers = Layers, int quietLayer = -1,
        IReadOnlyList<string>? folded = null, bool speaks = false)
    {
        var rng = new Random(seed);
        var foldedNames = new List<string>();
        var b = new GgufBuilder()
            .String("general.architecture", "qwen35")
            .Key("qwen35.block_count", GgufType.UInt32, w => w.Write((uint)(layers + (mtp ? 1 : 0))))
            .Key("qwen35.embedding_length", GgufType.UInt32, w => w.Write((uint)Embedding))
            .Key("qwen35.feed_forward_length", GgufType.UInt32, w => w.Write((uint)FeedForward))
            .Key("qwen35.attention.head_count", GgufType.UInt32, w => w.Write((uint)Heads))
            .Key("qwen35.attention.head_count_kv", GgufType.UInt32, w => w.Write((uint)KvHeads))
            .Key("qwen35.attention.key_length", GgufType.UInt32, w => w.Write((uint)HeadDim))
            .Key("qwen35.attention.value_length", GgufType.UInt32, w => w.Write((uint)HeadDim))
            .Key("qwen35.rope.dimension_count", GgufType.UInt32, w => w.Write(64u))
            .Key("qwen35.rope.freq_base", GgufType.Float32, w => w.Write(10000f))
            .Key("qwen35.attention.layer_norm_rms_epsilon", GgufType.Float32, w => w.Write(1e-6f))
            .Key("qwen35.full_attention_interval", GgufType.UInt32, w => w.Write(2u))
            .Key("qwen35.context_length", GgufType.UInt32, w => w.Write(speaks ? 4096u : 64u))
            .Key("qwen35.ssm.conv_kernel", GgufType.UInt32, w => w.Write((uint)ConvKernel))
            .Key("qwen35.ssm.inner_size", GgufType.UInt32, w => w.Write((uint)SsmInner))
            .Key("qwen35.ssm.state_size", GgufType.UInt32, w => w.Write((uint)SsmState))
            .Key("qwen35.ssm.group_count", GgufType.UInt32, w => w.Write((uint)SsmGroups))
            .Key("qwen35.ssm.time_step_rank", GgufType.UInt32, w => w.Write((uint)SsmHeads))
            .Strings("tokenizer.ggml.tokens", speaks ? SpokenTokens() : Enumerable.Range(0, Vocabulary).Select(i => $"t{i}").ToArray());
        var vocabulary = speaks ? SpeakingVocabulary : Vocabulary;
        if (speaks)
        {
            // The fleet's tokenizer, at its smallest: byte-level BPE with no merges, the bytes plain tokens (1) and the
            // markers control tokens (3), and ChatML for the turns.
            b.String("tokenizer.ggml.model", "gpt2")
                .String("tokenizer.ggml.pre", "qwen35")
                .Int32s("tokenizer.ggml.token_type", [.. Enumerable.Repeat(1, 256), .. Enumerable.Repeat(3, Markers.Length)])
                .Strings("tokenizer.ggml.merges", [])
                .String("tokenizer.chat_template", ChatMl);
        }

        var mixedDone = false;
        byte[] Ternary(string name, int columns, int rows, float scale)
        {
            var type = packing;
            if (mixedPacking && !mixedDone && name.StartsWith("blk.1.", StringComparison.Ordinal))
            {
                type = packing == GgmlType.PQ2_0 ? GgmlType.PTQ1_0 : GgmlType.PQ2_0;
                mixedDone = true;
            }
            var bytes = Pack(rng, columns, rows, scale, type);
            b.Tensor(name, [columns, rows], (uint)type, bytes);
            if (folded is not null && folded.Any(kind => name.EndsWith("." + kind + ".weight", StringComparison.Ordinal))) foldedNames.Add(name);
            return bytes;
        }

        void Floats(string name, long[] shape, Func<int, float> value)
        {
            var count = (int)shape.Aggregate(1L, (a, d) => a * d);
            var data = new float[count];
            for (var i = 0; i < count; i++) data[i] = value(i);
            b.Tensor(name, shape, (uint)GgmlType.F32, MemoryMarshal.AsBytes(data.AsSpan()).ToArray());
        }

        // A gate: F32, or BF16 from the same values (Bf16.Round, as the fork's converter rounds).
        void Gate(string name, long[] shape, Func<int, float> value)
        {
            if (!bf16Gates)
            {
                Floats(name, shape, value);
                return;
            }
            var count = (int)shape.Aggregate(1L, (a, d) => a * d);
            var data = new ushort[count];
            for (var i = 0; i < count; i++) data[i] = Bf16.Round(value(i));
            b.Tensor(name, shape, (uint)GgmlType.BF16, MemoryMarshal.AsBytes(data.AsSpan()).ToArray());
        }

        float Near(float centre, float spread) => centre + (float)(rng.NextDouble() * 2 - 1) * spread;

        var embedding = Ternary("token_embd.weight", Embedding, vocabulary, 0.25f);
        Floats("output_norm.weight", [Embedding], _ => Near(1f, 0.1f));
        for (var il = 0; il < layers; il++)
        {
            var p = $"blk.{il}.";
            var output = il == quietLayer ? 0f : 0.05f;
            Floats(p + "attn_norm.weight", [Embedding], _ => Near(1f, 0.1f));
            Floats(p + "post_attention_norm.weight", [Embedding], _ => Near(1f, 0.1f));
            Ternary(p + "ffn_gate.weight", Embedding, FeedForward, 0.05f);
            Ternary(p + "ffn_up.weight", Embedding, FeedForward, 0.05f);
            Ternary(p + "ffn_down.weight", FeedForward, Embedding, output);
            if (il % 2 == 0)
            {
                Ternary(p + "attn_qkv.weight", Embedding, ConvChannels, 0.05f);
                Ternary(p + "attn_gate.weight", Embedding, SsmInner, 0.05f);
                Ternary(p + "ssm_out.weight", SsmInner, Embedding, output);
                Gate(p + "ssm_beta.weight", [Embedding, SsmHeads], _ => Near(0f, 0.05f));
                Gate(p + "ssm_alpha.weight", [Embedding, SsmHeads], _ => Near(0f, 0.05f));
                Floats(p + "ssm_conv1d.weight", [ConvKernel, ConvChannels], _ => Near(0f, 0.5f));
                Floats(p + "ssm_a", [SsmHeads], _ => Near(-1f, 0.2f));
                Floats(p + "ssm_dt.bias", [SsmHeads], _ => Near(0.5f, 0.1f));
                Floats(p + "ssm_norm.weight", [SsmState], _ => Near(1f, 0.1f));
            }
            else
            {
                Ternary(p + "attn_q.weight", Embedding, 2 * Heads * HeadDim, 0.05f);
                Ternary(p + "attn_k.weight", Embedding, KvHeads * HeadDim, 0.05f);
                Ternary(p + "attn_v.weight", Embedding, KvHeads * HeadDim, 0.05f);
                Ternary(p + "attn_output.weight", Heads * HeadDim, Embedding, output);
                Floats(p + "attn_q_norm.weight", [HeadDim], _ => Near(1f, 0.1f));
                Floats(p + "attn_k_norm.weight", [HeadDim], _ => Near(1f, 0.1f));
            }
        }
        if (mtp)
        {
            b.Key("qwen35.nextn_predict_layers", GgufType.UInt32, w => w.Write(1u));
            var p = $"blk.{layers}.";
            void Q8(string name, int columns, int rows) => b.Tensor(name, [columns, rows], (uint)GgmlType.Q8_0, PackQ8(rng, columns, rows));
            Q8(p + "nextn.eh_proj.weight", 2 * Embedding, Embedding);
            Floats(p + "nextn.enorm.weight", [Embedding], _ => Near(1f, 0.1f));
            Floats(p + "nextn.hnorm.weight", [Embedding], _ => Near(1f, 0.1f));
            Floats(p + "nextn.shared_head_norm.weight", [Embedding], _ => Near(1f, 0.1f));
            Floats(p + "attn_norm.weight", [Embedding], _ => Near(1f, 0.1f));
            Q8(p + "attn_q.weight", Embedding, 2 * Heads * HeadDim);
            Q8(p + "attn_k.weight", Embedding, KvHeads * HeadDim);
            Q8(p + "attn_v.weight", Embedding, KvHeads * HeadDim);
            Q8(p + "attn_output.weight", Heads * HeadDim, Embedding);
            Floats(p + "attn_q_norm.weight", [HeadDim], _ => Near(1f, 0.1f));
            Floats(p + "attn_k_norm.weight", [HeadDim], _ => Near(1f, 0.1f));
            Floats(p + "post_attention_norm.weight", [Embedding], _ => Near(1f, 0.1f));
            Q8(p + "ffn_gate.weight", Embedding, FeedForward);
            Q8(p + "ffn_up.weight", Embedding, FeedForward);
            Q8(p + "ffn_down.weight", FeedForward, Embedding);
        }
        switch (head)
        {
            case Head.Own:
                Ternary("output.weight", Embedding, vocabulary, 0.25f);
                break;
            case Head.EmbeddingsCopy:
                b.Tensor("output.weight", [Embedding, vocabulary], (uint)packing, embedding);
                break;
        }
        if (foldedNames.Count > 0)
        {
            b.Key("prism.hadamard.version", GgufType.UInt32, w => w.Write(1u))
                .Key("prism.hadamard.block_size", GgufType.UInt32, w => w.Write(128u))
                .String("prism.hadamard.transform", "normalized-sylvester-walsh-hadamard")
                .String("prism.hadamard.axis", "input-last-dimension")
                .String("prism.hadamard.sign_mode", "identity")
                .Strings("prism.hadamard.weight_names", foldedNames);
        }
        return b.Build();
    }

    /// <summary>Tokens of a model that speaks: a token a byte, then sixteen markers - a whole number of the vector kernel's tiles.</summary>
    public const int SpeakingVocabulary = 256 + 16;

    private static readonly string[] Markers =
        ["<|endoftext|>", "<|im_start|>", "<|im_end|>", "<think>", "</think>", .. Enumerable.Range(0, 10).Select(i => $"<|unused_{i}|>"), "<|image_pad|>"];

    private static string[] SpokenTokens() =>
        [.. Enumerable.Range(0, 256).Select(b => CircleAI.Inference.Managed.Text.ByteLevel.Symbol((byte)b).ToString()), .. Markers];

    // ChatML, as the fleet's templates write a plain turn - and one with a picture, whose content is a list: the picture, then the words.
    private const string ChatMl =
        "{%- for message in messages %}{{- '<|im_start|>' + message.role + '\\n' }}" +
        "{%- if message.content is string %}{{- message.content }}" +
        "{%- else %}{%- for part in message.content %}{%- if part.type == 'image' %}{{- '<|image_pad|>' }}{%- else %}{{- part.text }}{%- endif %}{%- endfor %}{%- endif %}" +
        "{{- '<|im_end|>' + '\\n' }}{%- endfor %}" +
        "{%- if add_generation_prompt %}{{- '<|im_start|>assistant\\n' }}{%- endif %}";

    /// <summary>The output head of a synthetic model.</summary>
    public enum Head
    {
        /// <summary>The embedding table read forward, as the 2B's.</summary>
        Tied,

        /// <summary>A table of its own with its own rows, as the 27B's.</summary>
        Own,

        /// <summary>A table of its own holding the embedding's rows: an untied head that must score as the tied one.</summary>
        EmbeddingsCopy,
    }

    // Q8_0 rows: per 32 weights an fp16 scale and 32 int8 values, weights of about 0.05.
    private static byte[] PackQ8(Random rng, int columns, int rows)
    {
        var blocks = columns / 32 * rows;
        var data = new byte[blocks * 34];
        for (var i = 0; i < blocks; i++)
        {
            BitConverter.TryWriteBytes(data.AsSpan(i * 34, 2), (Half)(0.05f / 64f));
            for (var j = 0; j < 32; j++) data[i * 34 + 2 + j] = (byte)(sbyte)rng.Next(-127, 128);
        }
        return data;
    }

    // Random trits and an fp16 scale per 128-weight block, packed by the fork's rule for the packing.
    private static byte[] Pack(Random rng, int columns, int rows, float scale, GgmlType packing)
    {
        var blocks = columns / 128 * rows;
        var blockBytes = packing == GgmlType.PQ2_0 ? Pq2.BlockBytes : Ptq1.BlockBytes;
        var data = new byte[blocks * blockBytes];
        var trits = new sbyte[128];
        for (var i = 0; i < blocks; i++)
        {
            for (var j = 0; j < 128; j++) trits[j] = (sbyte)(rng.Next(3) - 1);
            var d = (float)(Half)(scale * (0.5f + (float)rng.NextDouble()));
            var block = packing == GgmlType.PQ2_0 ? PackPq2(trits, d) : Ptq1KernelTests.PackReference(trits, d);
            block.CopyTo(data, i * blockBytes);
        }
        return data;
    }

    // PQ2_0 straight from trits: code = trit + 1, lowest pair first, the scale first.
    private static byte[] PackPq2(ReadOnlySpan<sbyte> trits, float scale)
    {
        var block = new byte[Pq2.BlockBytes];
        BitConverter.TryWriteBytes(block.AsSpan(0, 2), (Half)scale);
        for (var j = 0; j < 128; j++) block[Pq2.CodesOffset + j / 4] |= (byte)((trits[j] + 1) << (j % 4 * 2));
        return block;
    }
}
