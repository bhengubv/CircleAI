// LinkedTranscriber.cs
//
// The service's ears, for a session this app holds the microphone for.
//
// A MEETING WAS ANSWERED, NOT WRITTEN DOWN. The sample's live transcription ran one spoken TURN
// instead of a session: it heard the first sentence of the meeting, put it to the brain as a
// question, said the answer out loud into the room, and wrote nothing down. The session that does
// the job - SpokenSession, which cuts at the silences, appends each piece and reads the whole
// recording again at the end - only needed ears it could hand pieces to, and the ears are the
// service's.
//
// SO THIS IS THOSE EARS, OVER THE LINK. A piece goes the way a spoken question goes, in one audio
// call - a piece is at most twenty-five seconds, which is what one call carries. The closing pass
// over the whole recording is minutes, so it goes the way a recording goes: written to a file of
// this app's and sent by descriptor (LinkIpc.TransactRecording).
//
// A FAILURE IS THROWN, NEVER WRITTEN DOWN. The audio call answers a refusal with a sentence, and a
// transcriber that returned the sentence as text would put "Open Circle AI and confirm it's you"
// into somebody's meeting minutes. SpokenSession loses that one piece and says so in the log; the
// closing pass, if it can be done, still reads the whole thing.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CircleAI.Linking;
using CircleAI.Voice;

namespace CircleAI.Client;

/// <summary>An <see cref="IVoiceTranscriber"/> that asks the CircleAI service to listen.</summary>
/// <param name="brain">The linked brain, whose connection this rides.</param>
public sealed class LinkedTranscriber(LinkedBrain brain) : IVoiceTranscriber
{
    private readonly LinkedBrain _brain = brain ?? throw new ArgumentNullException(nameof(brain));

    /// <inheritdoc />
    public async Task<TranscriptionResult> TranscribeAsync(
        ReadOnlyMemory<byte> pcmAudio, CancellationToken ct = default, string? language = null)
    {
        var client = await _brain.LinkAsync(ct).ConfigureAwait(false)
                     ?? throw new InvalidOperationException("CircleAI is not linked to this app yet.");

        var lang = string.IsNullOrWhiteSpace(language) || language == "auto" ? null : language;

        if (pcmAudio.Length <= LinkAudio.MaxAudioBytes)
        {
            var heard = await client.TranscribeAsync(pcmAudio.ToArray(), lang, ct).ConfigureAwait(false);
            if (!heard.Ok) throw new InvalidOperationException(heard.Error ?? "Circle AI could not hear that.");
            return new TranscriptionResult(heard.Text, 0f, lang ?? "und");
        }

        // LONGER THAN ONE CALL CARRIES - the closing pass over a whole meeting - so it goes the way a
        // recording goes. The file is this app's cache and lives only as long as the call.
        var cache = Android.App.Application.Context.CacheDir?.AbsolutePath ?? Path.GetTempPath();
        var wav = Path.Combine(cache, $"session-{Guid.NewGuid():N}.wav");
        try
        {
            WriteWav(wav, pcmAudio.Span);
            var written = await client.TranscribeRecordingAsync(wav, lang, progress: null, ct).ConfigureAwait(false);
            if (!written.Ok) throw new InvalidOperationException(written.Error ?? "Circle AI could not write that down.");

            var t = written.Transcript;
            return new TranscriptionResult(
                t.Text, t.Confidence, t.Language,
                t.Lines.Select(l => new TranscriptSegment(l.Text, l.Start, l.End) { Speaker = l.Speaker }).ToList());
        }
        finally
        {
            try { File.Delete(wav); } catch { /* the cache; the OS will get it */ }
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// NOT OFFERED. The link is request and response, and nothing that rides it streams; a session
    /// cuts the audio into pieces instead, which is what <see cref="SpokenSession"/> does.
    /// </remarks>
    public IAsyncEnumerable<PartialTranscription> StreamTranscribeAsync(
        IAsyncEnumerable<ReadOnlyMemory<byte>> audioChunks, CancellationToken ct = default)
        => throw new NotSupportedException("The service's ears take whole pieces over the link; use a SpokenSession.");

    /// <inheritdoc />
    /// <remarks>Nothing is held here: the ears are the service's.</remarks>
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <summary>The PCM as a WAV file, in the link's format, so the service's decoder needs nothing else.</summary>
    private static void WriteWav(string path, ReadOnlySpan<byte> pcm16)
    {
        const short channels = LinkAudioFormat.Channels;
        const short bits = LinkAudioFormat.BitsPerSample;

        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        using var w = new BinaryWriter(file);
        w.Write("RIFF"u8);
        w.Write(36 + pcm16.Length);
        w.Write("WAVE"u8);
        w.Write("fmt "u8);
        w.Write(16);                                  // the PCM format block's size
        w.Write((short)1);                            // PCM
        w.Write(channels);
        w.Write(LinkAudioFormat.SampleRate);
        w.Write(LinkAudioFormat.BytesPerSecond);
        w.Write((short)(channels * bits / 8));        // bytes per frame
        w.Write(bits);
        w.Write("data"u8);
        w.Write(pcm16.Length);
        w.Write(pcm16);
    }
}
