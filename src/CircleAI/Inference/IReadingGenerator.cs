// IReadingGenerator.cs
//
// WHAT A PROMPT WILL COST A BRAIN TO READ, BEFORE IT STARTS.
//
// The queue gives an answer two minutes and sends the session's history with every question, up to
// 1,200 characters on a 4 GB phone - sized at ~29 ms a token, which is MNN on the P30. The C# engine
// takes about 450 ms a token there, so a full history is about 170 s of reading: on the P30 on
// 2026-11-05 questions as small as "Say hello in one word." stopped at the deadline with no answer.
// A generator that measures its own reading says so here, and AIService hands it only what it can
// read in the turn's time (GenerationOptions.ReadWithin).
//
// AND WHAT NO TURN HAS THE TIME TO READ IS READ BEFORE ONE ASKS (PrimeAsync). The template's tools
// block is about 540 tokens, four minutes on the P30, and the same every time: a turn that had to
// read it never reached its question. Read once in the gaps and kept on disk, it costs a turn nothing,
// and neither does changing it: AIService offers such a brain what each turn asks for, and no more.

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CircleAI.Tools;

namespace CircleAI.Inference;

/// <summary>A generator that knows how long reading a prompt will take it.</summary>
public interface IReadingGenerator
{
    /// <summary>
    /// How long one prompt token takes to read, as last measured and at the speed the processor is allowed now
    /// (<see cref="SpeedAllowed"/>); null until one was measured.
    /// </summary>
    TimeSpan? ReadCost { get; }

    /// <summary>
    /// How long one token of an answer takes to write, as last measured and at the speed the processor is allowed now; null
    /// until one was measured, or for a brain that does not say. Measured where the brain runs (2026-12-12): the inference
    /// process keeps no memory of the device's speeds, and an answer sized to them there was never sized at all.
    /// </summary>
    TimeSpan? WriteCost => null;

    /// <summary>
    /// How fast the processor may run this brain now, as a share of its top speed: 1 when nothing holds it back, less when heat
    /// does; null where nothing says. The two costs above are told at it already; a speed remembered from before is not.
    /// </summary>
    /// <remarks>
    /// AN ANSWER IS PLANNED ON WHAT THE DEVICE CAN DO NOW (2026-12-16). On StarDust, hot, the answer after a web search was
    /// planned at the speed the pass before it had measured, on a cooler watch; read slower than that, it met its end before a
    /// word was written, on two days running.
    /// </remarks>
    double? SpeedAllowed => null;

    /// <summary>The tokens of this conversation it would have to read, leaving out what it already holds.</summary>
    int Unread(IReadOnlyList<ChatMessage> messages, IReadOnlyList<ToolDefinition>? tools);

    /// <summary>
    /// The same, for a turn going on <paramref name="conversation"/> (<see cref="GenerationOptions.Conversation"/>):
    /// a brain keeping it has only the new turn to read, whatever the messages hold.
    /// </summary>
    int Unread(IReadOnlyList<ChatMessage> messages, IReadOnlyList<ToolDefinition>? tools, string? conversation) => Unread(messages, tools);

    /// <summary>
    /// Reads the system turn of <paramref name="messages"/>, <paramref name="tools"/> in it, and keeps it
    /// on disk, so a turn that opens the same way starts after it. It reads in the gaps: a turn takes the
    /// engine whenever it asks, and this goes on when the turn is done.
    /// </summary>
    /// <returns>True once that start is on disk; false when this brain keeps none.</returns>
    Task<bool> PrimeAsync(IReadOnlyList<ChatMessage> messages, IReadOnlyList<ToolDefinition>? tools, CancellationToken ct = default);
}
