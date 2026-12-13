// IHearingStream.cs
//
// Ears that take audio while it is still being said, and answer with the words so far.
//
// WHAT A SESSION NEEDS FROM LIVE EARS, AND NOTHING ELSE (2026-12-13). The words of a piece still being
// spoken used to reach nobody: the session wrote a piece down only when it had ended. Live ears - the
// service's, over the link (CircleAI.Client.LinkedHearing) - give the words as they come; a session feeds
// them the piece as it grows and shows what they answer. The piece is still written down by the session's
// own ears when it ends: these words are what you watch, not what you keep.

using System;
using System.Threading;
using System.Threading.Tasks;

namespace CircleAI.Voice;

/// <summary>Live ears for one piece of speech: feed it the audio as it comes, read the words so far.</summary>
/// <remarks>Disposing finishes the hearing and lets the ears go.</remarks>
public interface IHearingStream : IAsyncDisposable
{
    /// <summary>Takes more of the audio - PCM 16-bit 16 kHz mono - and returns the words so far.</summary>
    /// <param name="pcm16">The audio since the last call.</param>
    /// <param name="ct">Stops waiting.</param>
    Task<string> HearAsync(byte[] pcm16, CancellationToken ct = default);
}
