// AssistantPairingCopy.cs
//
// The words for "half of this is missing", where both halves of the build can see them.
//
// ONE OWNER, AND IT HAD TO MOVE TO BE ONE. These sentences started in
// ServicePairing, which is Android-only - so the screen that shows them could not
// reference it, and the obvious fix was to retype them in the component. Two copies
// of a sentence drift the first time somebody improves one of them, and then a
// person is told about two different things that are the same thing.
//
// HERE RATHER THAN IN THE CLIENT, because CircleAI.Assistant has no project
// references at all and every head can see it. Strings need nothing else.

namespace CircleAI.Assistant;

/// <summary>What to call the missing half of Circle AI, and what to say about it.</summary>
public static class AssistantPairingCopy
{
    /// <summary>What the person is being asked to add, in their words.</summary>
    /// <remarks>
    /// NOT "THE SERVICE", WHICH MEANS NOTHING TO ANYBODY. It is the part that does
    /// the thinking, it is large because the models are in it, and it has no icon -
    /// all three are things somebody would reasonably want to know before agreeing
    /// to a download, and all three are true.
    /// </remarks>
    public const string Name = "Circle AI's brain";

    /// <summary>Why it is a separate thing at all, in one sentence.</summary>
    public const string Why =
        "Circle AI comes in two parts. This one is the screens; the other is the brain " +
        "that answers you, and it is large because the models live in it. " +
        "It runs on the phone with no signal and no account, and it has no icon of its own.";

    /// <summary>What Android calls it, said beside the offer so its own question names something already heard of.</summary>
    public const string InstalledAs = "Circle AI Service";

    /// <summary>The button that fetches it.</summary>
    public const string Install = "Install it";

    /// <summary>Under Home's big circle while it is missing.</summary>
    public const string CircleSays = "It needs its brain first";

    /// <summary>And what pressing the circle does about it.</summary>
    public const string CircleDoes = "Tap to add it";

    /// <summary>Under the circle while it is coming: nothing is left to tap for.</summary>
    public const string CircleWaits = "Its brain is on its way";

    /// <summary>Said while the release page is being asked.</summary>
    public const string Looking = "Looking for it on our download page…";

    /// <summary>What is offered, and how big it is - before anybody says yes to it.</summary>
    /// <param name="bytes">The installer's size; 0 when the page would not say.</param>
    public static string Offer(long bytes) => bytes > 0
        ? $"It is ready to download: {InstalledAs}, {Megabytes(bytes)}. Android will ask you before it is added."
        : $"It is ready to download: {InstalledAs}. Android will ask you before it is added.";

    /// <summary>How far it has got.</summary>
    /// <param name="down">How much is down, from 0 to 1.</param>
    public static string Fetching(double down) => $"Downloading: {Math.Floor(Math.Clamp(down, 0, 1) * 100):0}%";

    /// <summary>It is down, and the phone has the question now.</summary>
    public const string AskingThePhone = "It is here. Say yes to Android's own question and it is done.";

    /// <summary>The release page did not answer, or the line dropped for good.</summary>
    public const string Unreachable = "This phone can't reach our download page right now.";

    /// <summary>What came down is not what we published.</summary>
    public const string NotOurs = "What came down is not the file we published, so it was not opened and it is gone. Please try again.";

    /// <summary>Too little room for it.</summary>
    /// <param name="bytes">The installer's size; 0 when the page would not say.</param>
    public static string NoRoom(long bytes) => bytes > 0
        ? $"There is too little room on this phone. It needs about {Megabytes(2 * bytes)} free."
        : "There is too little room on this phone for it.";

    // Megabytes as a phone's own settings count them, and as an invariant number: the sentence around it is English.
    private static string Megabytes(long bytes) =>
        Math.Max(1, Math.Round(bytes / 1e6)).ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " MB";

    /// <summary>How to get it, on a phone with nothing else on it.</summary>
    /// <remarks>
    /// THE ONLY ROUTE THAT NEEDS NOTHING. Said plainly because the person reading it
    /// may have no data left, and every other answer quietly assumes they do. A
    /// store needs a store and a signal; a download needs a signal; the mesh needs
    /// AetherNetService, which is another install on a phone that has nothing - the
    /// same problem one step along. Somebody handing over the file needs none of it.
    /// <para>
    /// THE SECOND WAY SINCE 2026-12-17, NOT THE ONLY ONE. It stood alone under the notice, and on a phone with a signal
    /// that is a long way round to a file our own page would hand over.
    /// </para>
    /// </remarks>
    public const string HowToGet =
        "No data? Anyone who already has Circle AI can send it to you from their phone, over " +
        "Bluetooth if that is all you have. No shop, no account.";
}
