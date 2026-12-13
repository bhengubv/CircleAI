// LinkVoice.cs
//
// THE VOICES, SEEN AND FETCHED FROM AN APP (2026-12-12).
//
// The service owns every voice - the catalogue, the fit to this phone, the downloads - and has no
// screens. An app asked it for words and got audio back, and that was all: the languages screen
// listed nothing, because a client "installs nothing", and "Hear it" refused, because there was no
// way to say "get this language's voice ready". So a person choosing isiZulu was shown an empty
// list, on the phone whose whole point is speaking isiZulu.
//
// TWO REQUESTS. Voices lists what the service could speak in, what each voice costs and whether it
// is here. VoiceFetch gets one language's voice onto the phone and open, started and then followed
// - a voice can be a quarter of a gigabyte - with the service's own progress lines, which the
// screen already turns into plain words.
//
// THE PORTABLE HALF IS HERE, tested off a phone: the rows, and one fetch at a time. The voices
// themselves are the Android head's.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using CircleAI.Assistant;

namespace CircleAI.Linking;

/// <summary>Where getting a voice ready has got to. Appended, never renumbered.</summary>
public enum VoiceFetchState
{
    /// <summary>Being fetched or opened.</summary>
    Fetching = 0,

    /// <summary>On the phone and opens.</summary>
    Ready = 1,

    /// <summary>It could not be made ready; the detail says why.</summary>
    Failed = 2,
}

/// <summary>A voice being made ready, as an app sees it.</summary>
/// <param name="Tag">The language whose voice it is.</param>
/// <param name="State">Where it has got to.</param>
/// <param name="Detail">The last thing the service said about it, or why it stopped.</param>
public sealed record VoiceFetchView(string Tag, VoiceFetchState State, string Detail)
{
    /// <summary>True once it will not change again.</summary>
    public bool IsFinal => State != VoiceFetchState.Fetching;
}

/// <summary>The voice verbs' rows, both directions.</summary>
public static class LinkVoiceRows
{
    /// <summary>[tag, bytes, installed] - bytes and installed empty when the service cannot say.</summary>
    public static IReadOnlyList<string> Voice(VoiceRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        return new[]
        {
            Clean(row.Tag),
            row.Bytes?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            row.Installed is { } here ? (here ? "1" : "0") : string.Empty,
        };
    }

    /// <summary>A voice read back, or null when the row has no language.</summary>
    /// <remarks>
    /// EMPTY STAYS UNKNOWN. A size or an "is it here" the service did not give is null, not zero
    /// and not false: VoiceRow says why, and a row reading "0 MB, not here" for a voice the service
    /// could not measure would be two claims nobody made.
    /// </remarks>
    public static VoiceRow? ReadVoice(IReadOnlyList<string> row)
    {
        var tag = LinkSetupRows.Text(row, 0);
        if (tag.Length == 0) return null;

        var bytes = LinkSetupRows.Text(row, 1);
        var here = LinkSetupRows.Text(row, 2);
        return new VoiceRow(
            tag,
            bytes.Length == 0 ? null : LinkSetupRows.Number(row, 1),
            here.Length == 0 ? null : here == "1");
    }

    /// <summary>[tag, state, detail].</summary>
    public static IReadOnlyList<string> Fetch(VoiceFetchView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        return new[] { Clean(view.Tag), view.State.ToString(), Clean(view.Detail) };
    }

    /// <summary>A fetch read back, or null when the row has no language. A state this build does not know reads as Failed.</summary>
    public static VoiceFetchView? ReadFetch(IReadOnlyList<string> row)
    {
        var tag = LinkSetupRows.Text(row, 0);
        if (tag.Length == 0) return null;
        return new VoiceFetchView(
            tag,
            Enum.TryParse<VoiceFetchState>(LinkSetupRows.Text(row, 1), out var state) ? state : VoiceFetchState.Failed,
            LinkSetupRows.Text(row, 2));
    }

    /// <summary>The unit separator joins fields on the wire, so it can never be inside one.</summary>
    private static string Clean(string? text) => string.IsNullOrEmpty(text) ? string.Empty : text.Replace('\u001F', ' ');
}

/// <summary>
/// Getting one voice ready at a time, followed by asking again with its language.
/// </summary>
/// <remarks>
/// ONE AT A TIME, because two voices downloading at once each take twice as long over one phone's
/// connection, and the person is waiting on the one they pressed. A second language while one is
/// being fetched is told to wait, rather than quietly queued behind a download nobody can see.
/// <para>
/// THE ANSWER STAYS A LITTLE WHILE AFTER IT LANDS, so the app that is following - asking once a
/// second - sees Ready or Failed rather than a fresh fetch starting under it. After that a new ask
/// runs again: opening a voice that is already here is a second's work, and a voice that has gone
/// since is fetched again rather than reported ready.
/// </para>
/// </remarks>
public sealed class LinkVoiceFetches
{
    /// <summary>What another language is told while one voice is being fetched.</summary>
    public const string Busy = "Circle AI is getting another voice ready. Try again in a moment.";

    private readonly object _gate = new();
    private readonly TimeProvider _time;
    private Fetch? _current;

    /// <summary>Fetches kept on <paramref name="time"/>'s clock; the system clock when null.</summary>
    public LinkVoiceFetches(TimeProvider? time = null) => _time = time ?? TimeProvider.System;

    /// <summary>How long a finished answer is given to whoever is following it.</summary>
    public TimeSpan KeepFinished { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Where the voice for <paramref name="tag"/> has got to, starting to get it ready if nothing is.
    /// </summary>
    /// <param name="tag">The language.</param>
    /// <param name="prepare">
    /// Gets the voice ready: given where to say what it is doing and a token, and returning null
    /// when the voice is here and opens, or why not.
    /// </param>
    public (VoiceFetchView? View, string? Refusal) Ask(
        string tag, Func<IProgress<string>, CancellationToken, Task<string?>> prepare)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tag);
        ArgumentNullException.ThrowIfNull(prepare);

        Fetch fetch;
        lock (_gate)
        {
            if (_current is { } now)
            {
                var same = string.Equals(now.Tag, tag, StringComparison.OrdinalIgnoreCase);
                if (now.State == VoiceFetchState.Fetching)
                    return same ? (now.View(), null) : (null, Busy);

                // FINISHED: the answer is still the one to give for a short while.
                if (same && now.Finished is { } at && _time.GetUtcNow() - at <= KeepFinished)
                    return (now.View(), null);
            }

            fetch = new Fetch(tag);
            _current = fetch;
        }

        _ = Task.Run(() => RunAsync(fetch, prepare));
        lock (_gate) return (fetch.View(), null);
    }

    private async Task RunAsync(Fetch fetch, Func<IProgress<string>, CancellationToken, Task<string?>> prepare)
    {
        string? why;
        try
        {
            why = await prepare(new Lines(this, fetch), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            why = string.IsNullOrWhiteSpace(ex.Message) ? "The voice could not be made ready." : ex.Message;
        }

        lock (_gate)
        {
            fetch.State = why is null ? VoiceFetchState.Ready : VoiceFetchState.Failed;
            fetch.Detail = why ?? "Ready.";
            fetch.Finished = _time.GetUtcNow();
        }
    }

    private sealed class Fetch(string tag)
    {
        public string Tag { get; } = tag;
        public VoiceFetchState State { get; set; } = VoiceFetchState.Fetching;
        public string Detail { get; set; } = "Getting the voice ready…";
        public DateTimeOffset? Finished { get; set; }

        public VoiceFetchView View() => new(Tag, State, Detail);
    }

    // SYNCHRONOUS ON PURPOSE, for the reason LinkRecordingJobs gives: a line posted late would
    // overwrite the sentence a finished fetch ended on.
    private sealed class Lines(LinkVoiceFetches owner, Fetch fetch) : IProgress<string>
    {
        public void Report(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            lock (owner._gate)
            {
                if (fetch.State == VoiceFetchState.Fetching) fetch.Detail = value.Trim();
            }
        }
    }
}
