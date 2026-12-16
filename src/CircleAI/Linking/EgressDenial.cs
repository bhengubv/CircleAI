// EgressDenial.cs
//
// Why the person-gate held an answer back, as a TYPED reason the caller can act on
// without reading the human sentence.
//
// THE SENTENCE WAS THE ONLY SIGNAL, AND A SENTENCE IS NOT A CONTRACT. A gated reply
// crossed the link as ok=false with "Open Circle AI and confirm it's you to continue."
// in its error, and the only way an app could tell "the person must pass the lock"
// from any other failure was to match that English on text — which breaks the moment
// the sentence is reworded or translated. The reason travels beside the sentence now,
// by name, so the app head knows to raise the lock in place (the gate holds the
// answer; only a foreground Activity can show the sheet).
//
// APPENDED, SO BOTH SIDES STAY COMPATIBLE. It rides an extra Bundle key an older peer
// never writes and never reads; absent decodes to None, which is the old behaviour.

using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace CircleAI.Linking;

/// <summary>Why the <see cref="PersonGate"/> withheld an answer — a typed reason that
/// travels beside the human sentence, so a caller acts on the kind, not the words.</summary>
public enum EgressDenial
{
    /// <summary>Not a denial: the answer may leave the phone.</summary>
    None = 0,

    /// <summary>
    /// The phone has a lock, but the person has not passed it this session. The fix is to
    /// raise the device lock in a foreground screen; passing it opens the gate for the session.
    /// </summary>
    NeedsUnlock,

    /// <summary>
    /// The phone has no screen lock at all — nothing to pass, and nothing protecting what is
    /// on it. The fix is to set a lock first; there is no sheet to raise.
    /// </summary>
    NoDeviceLock,
}

/// <summary>The wire form of an <see cref="EgressDenial"/>: its enum name, and back.</summary>
/// <remarks>
/// BY NAME, LIKE THE VERBS. A reason travels as <c>ToString()</c> and is read back with a
/// tolerant parse: a code this version does not know — a newer service than the app — reads
/// as <see cref="EgressDenial.None"/>, never a throw across the link.
/// </remarks>
public static class EgressDenialCode
{
    /// <summary>The wire code for a denial, or null for <see cref="EgressDenial.None"/>.</summary>
    public static string? Of(EgressDenial denial) =>
        denial == EgressDenial.None ? null : denial.ToString();

    /// <summary>The denial a wire code names; <see cref="EgressDenial.None"/> for null or unknown.</summary>
    public static EgressDenial Parse(string? code) =>
        !string.IsNullOrEmpty(code) && Enum.TryParse<EgressDenial>(code, ignoreCase: false, out var d)
            ? d : EgressDenial.None;
}

/// <summary>
/// What an app does when the service holds a reply until the person passes the device lock: say so,
/// once, and make the same request again until they have.
/// </summary>
/// <remarks>
/// ONE WAY WITH THE LOCK FOR EVERYTHING IT HOLDS (2026-12-15). A question, the ears and the voice each
/// asked for the lock in place, each with its own copy of this loop; a picture and a draft had none, and
/// printed "Open Circle AI and confirm it's you to continue." inside Circle AI, with nothing to press.
/// Sound (<see cref="LinkAudioLock"/>) and every ask (LinkedBrain) come here now.
/// </remarks>
internal static class LinkLock
{
    /// <summary>
    /// Makes the request; when it is held at the device lock, says so once and makes it again until it
    /// is let through, the reason changes, or the wait is up.
    /// </summary>
    /// <param name="attempt">The request - made once, and again only while it is held at the lock.</param>
    /// <param name="read">Whether a reply was let through and, when it was not, the reason it carries.</param>
    /// <param name="withheld">Told the reason, once, when the reply is a <see cref="EgressDenial"/>.</param>
    /// <param name="ct">Stops the waiting; thrown when it does.</param>
    /// <param name="wait">How long to wait for the person; <see cref="LinkAudioLock.Wait"/> when null.</param>
    /// <param name="every">How often to ask again; <see cref="LinkAudioLock.Every"/> when null.</param>
    /// <returns>The last reply: let through, refused for another reason, or still held when the wait ran out.</returns>
    internal static async Task<T> OnceUnlockedAsync<T>(
        Func<CancellationToken, Task<T>> attempt,
        Func<T, (bool Ok, string? Reason)> read,
        Action<EgressDenial>? withheld,
        CancellationToken ct = default,
        TimeSpan? wait = null,
        TimeSpan? every = null)
    {
        ArgumentNullException.ThrowIfNull(attempt);

        var reply = await attempt(ct).ConfigureAwait(false);
        var (ok, reason) = read(reply);
        if (ok) return reply;

        var denial = EgressDenialCode.Parse(reason);
        if (denial != EgressDenial.None) withheld?.Invoke(denial);
        if (denial != EgressDenial.NeedsUnlock) return reply;

        var waited = Stopwatch.StartNew();
        var limit = wait ?? LinkAudioLock.Wait;
        var step = every ?? LinkAudioLock.Every;
        while (waited.Elapsed < limit)
        {
            await Task.Delay(step, ct).ConfigureAwait(false);
            reply = await attempt(ct).ConfigureAwait(false);
            (ok, reason) = read(reply);
            if (ok || EgressDenialCode.Parse(reason) != EgressDenial.NeedsUnlock) break;
        }
        return reply;
    }
}
