// LinkedHearing.cs
//
// The service's live ears for one piece of speech, over the link.
//
// A NOTE-TAKER WRITES AS THEY HEAR (2026-12-13). The session in this app holds the microphone; the ears are
// the service's. For finished pieces that is one call each (LinkedTranscriber). For the words of a piece
// still being said it is a hearing the service holds open between calls (LinkAudioVerb.Hear): this opens
// it, feeds it the audio as it comes and closes it when the piece is over.
//
// NULL WHEN THERE ARE NO LIVE EARS. Which language has them is the service's call - it answers the open
// with a refusal when it has none, or when it is older than the verb - and the session then reads its
// growing piece with the ordinary ears instead.

using System;
using System.Threading;
using System.Threading.Tasks;
using CircleAI.Linking;
using CircleAI.Voice;

namespace CircleAI.Client;

/// <summary>An <see cref="IHearingStream"/> that is the CircleAI service's live ears.</summary>
public sealed class LinkedHearing : IHearingStream
{
    private readonly CircleAiLinkClient _client;
    private readonly string _hearing;
    private readonly string? _language;
    private int _closed;

    private LinkedHearing(CircleAiLinkClient client, string hearing, string? language)
    {
        _client = client;
        _hearing = hearing;
        _language = language;
    }

    /// <summary>Opens the service's live ears for <paramref name="language"/>; null when it has none.</summary>
    /// <param name="client">The link.</param>
    /// <param name="language">BCP-47 of what is said, or null to let the service choose.</param>
    /// <param name="trace">Where the refusal is written, so a run on the phone shows why it re-read instead.</param>
    /// <param name="ct">Cancellation.</param>
    public static async Task<LinkedHearing?> OpenAsync(CircleAiLinkClient client, string? language,
                                                      Action<string>? trace, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(client);

        var reply = await client.HearAsync(null, Array.Empty<byte>(), language, end: false, ct).ConfigureAwait(false);
        if (reply.Ok && !string.IsNullOrEmpty(reply.Hearing))
            return new LinkedHearing(client, reply.Hearing, language);

        trace?.Invoke($"hear: the service's live ears are not available for {language ?? "this language"} - "
                      + (reply.Error ?? "it named no hearing"));
        return null;
    }

    /// <inheritdoc />
    public async Task<string> HearAsync(byte[] pcm16, CancellationToken ct = default)
    {
        var reply = await _client.HearAsync(_hearing, pcm16 ?? Array.Empty<byte>(), _language, end: false, ct)
                                 .ConfigureAwait(false);

        // A REFUSAL IS THROWN, NEVER SHOWN AS WORDS: "That hearing has ended." is not what anybody said.
        if (!reply.Ok) throw new InvalidOperationException(reply.Error ?? "The live ears stopped.");
        return reply.Text;
    }

    /// <inheritdoc />
    /// <remarks>
    /// FINISHES ON THE SERVICE, so the ears are let go when the piece is over rather than when the service
    /// notices nobody is feeding them. Best effort: a failure here leaves that to the service.
    /// </remarks>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        try
        {
            await _client.HearAsync(_hearing, Array.Empty<byte>(), _language, end: true, CancellationToken.None)
                         .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The service closes a hearing nobody feeds (LinkHearings.IdleLimit).
        }
    }
}
