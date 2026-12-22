// ChatThread.cs
//
// THE CONVERSATION OUTLIVES THE SCREEN IT IS SHOWN ON.
//
// The turns lived in the chat page, so leaving it for Home or Settings threw them away - and with
// them any answer still on its way. On the P30 on 2026-12-16 a question took a minute, the person
// went to Home while it was being answered, and on coming back both the question and its answer were
// gone. The service had kept them, as it keeps every ask; but the answer had reached this app, and
// been marked as delivered, by a page nobody was looking at.
//
// So the app holds the conversation and the page draws it. A question asked on a page that has since
// been left goes on writing its answer into the same turns, and the page that is open draws them.

using System;
using System.Collections.Generic;

namespace CircleAI.Assistant;

/// <summary>The typed conversation, held by the app for as long as it runs.</summary>
/// <remarks>
/// ONE PER PERSON. A phone has one of them and registers it once; a server that draws pages for
/// many people must register one per visitor, or they read each other's questions.
/// <para>
/// NOTHING HERE IS SAVED. It is gone when the app is closed, as it always was; what the service
/// still owes an answer to is collected from the service (<see cref="IBrain.CollectUnseenAsync"/>).
/// </para>
/// </remarks>
public sealed class ChatThread
{
    /// <summary>What was said, oldest first.</summary>
    public List<Utterance> Turns { get; } = [];

    /// <summary>Whether a turn is being answered, whichever page asked it.</summary>
    public bool Busy { get; set; }

    /// <summary>Whether a document is being drafted beside the conversation.</summary>
    public bool Drafting { get; set; }

    /// <summary>The draft as far as it is written; empty when there is none.</summary>
    public string DraftText { get; set; } = string.Empty;

    /// <summary>What the draft is of, shown above it.</summary>
    public string DraftOf { get; set; } = string.Empty;

    /// <summary>Raised after anything here changed.</summary>
    /// <remarks>MAY ARRIVE ON ANY THREAD: an answer is written from wherever the link reads it, so a page marshals.</remarks>
    public event Action? Changed;

    /// <summary>Says that something here changed, so whichever page is open draws it.</summary>
    public void Touch() => Changed?.Invoke();

    /// <summary>Forgets the conversation and the draft beside it.</summary>
    public void Clear()
    {
        Turns.Clear();
        Busy = Drafting = false;
        DraftText = DraftOf = string.Empty;
        Touch();
    }
}
