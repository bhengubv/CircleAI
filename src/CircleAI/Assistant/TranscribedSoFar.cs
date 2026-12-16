// TranscribedSoFar.cs
//
// WHAT WAS TAKEN DOWN STAYS ON THE SCREEN IT WAS READ FROM.
//
// The transcript lived in the Transcribe page, so leaving it for Home emptied it. On the P30 on 2026-12-16 somebody said a
// sentence, stopped, went Home and came back to "Take down what is said". The words had been filed on the phone - they are,
// since 2026-12-15 - but the only way to them by hand was a link on the page that had just emptied itself.
//
// So the app holds them and the page draws them, as it does the typed conversation (ChatThread). They go when somebody
// presses Clear, which is what that button says.

using System;
using System.Collections.Generic;

namespace CircleAI.Assistant;

/// <summary>What the Transcribe screen has taken down, held by the app for as long as it runs.</summary>
/// <remarks>
/// ONE PER PERSON. A phone has one of them and registers it once; a server that draws pages for many people must
/// register one per visitor, or they read each other's meetings.
/// <para>
/// NOT THE COPY THAT LASTS. That one is filed on the phone (<see cref="IKeepsTranscripts"/>) and outlives the app.
/// </para>
/// </remarks>
public sealed class TranscribedSoFar
{
    /// <summary>The words, a line for each stretch of them, oldest first.</summary>
    public List<string> Lines { get; } = [];

    /// <summary>The last recording opened from a file, with its timings; null when the words were taken down live.</summary>
    public Transcript? Timed { get; set; }

    /// <summary>The subtitles made from <see cref="Timed"/>, once somebody asked for them.</summary>
    public string? Subtitles { get; set; }

    /// <summary>Where the last of it was filed on this phone; null when it was not.</summary>
    public string? SavedId { get; set; }

    /// <summary>What is being done with a recording that has stopped ("Reading it back..."); null when nothing is.</summary>
    public string? Status { get; set; }

    /// <summary>Raised after anything here changed.</summary>
    /// <remarks>MAY ARRIVE ON ANY THREAD, and from a page nobody is looking at any more; a page marshals.</remarks>
    public event Action? Changed;

    /// <summary>Says that something here changed, so whichever page is open draws it.</summary>
    public void Touch() => Changed?.Invoke();

    /// <summary>Empties the screen for the next recording. What was filed on the phone stays filed.</summary>
    public void Clear()
    {
        Lines.Clear();
        Timed = null;
        Subtitles = null;
        SavedId = null;
    }
}
