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
