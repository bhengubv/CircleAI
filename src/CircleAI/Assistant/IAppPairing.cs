// IAppPairing.cs
//
// What the "you are missing half of this" screen needs, and only a head can answer.
//
// Circle AI is two packages and the thin app holds no model: every question travels
// app -> link -> the service. Installed on its own the app is a set of screens that
// cannot answer anything, and whether the other half is present is a question about
// Android's package manager - which does not exist in a browser tab and does not
// belong in a Razor component. The screen renders rows; it does not decide what a
// row says.
//
// TWO WAYS OUT, AND THE FIRST IS THE SHORT ONE. Our own release page has the installer,
// and a phone with a signal can fetch it and open it here (the owner, 2026-12-17, of a
// phone that had only been told what was missing: "it should have found the repo and asked
// to install the service"). A phone with no signal still has the other: somebody who
// already has Circle AI handing over the installer through Android's own share sheet.
// Both are head questions: a browser has no APK to fetch or to give.

namespace CircleAI.Assistant;

/// <summary>What is missing before this phone can think, and whether it can be fixed here.</summary>
/// <param name="Complete">Is the other half of Circle AI installed?</param>
/// <param name="MayInstall">
/// Will this phone permit this app to install a package? From Android 8 that is a
/// Settings switch somebody has to visit, not a dialog that can be raised.
/// </param>
/// <param name="CanOffer">Has this phone got installers it could hand to somebody else?</param>
public readonly record struct PairingFacts(bool Complete, bool MayInstall, bool CanOffer);

/// <summary>The missing half, as our release page has it for this phone.</summary>
/// <param name="Version">Which version it is.</param>
/// <param name="Bytes">How big it is, so a person is told before they say yes; 0 when the page would not say.</param>
public readonly record struct ServiceOffer(string Version, long Bytes);

/// <summary>Where fetching the missing half got to.</summary>
public enum InstallStep
{
    /// <summary>This head has nothing to install: a browser.</summary>
    NotHere = 0,

    /// <summary>It is down, and the phone's own installer is asking about it. The rest is the person's and the phone's.</summary>
    AskingThePhone = 1,

    /// <summary>The release page could not be reached, or the line dropped and would not come back. What came down is kept.</summary>
    NotReached = 2,

    /// <summary>What came down is not what we published, or not signed as this app is. It was not opened, and it is gone.</summary>
    NotOurs = 3,

    /// <summary>The phone has too little room for it.</summary>
    NoRoom = 4,

    /// <summary>Stopped by the person. What came down is kept.</summary>
    Stopped = 5,
}

/// <summary>One installer this phone could pass on.</summary>
/// <param name="Label">What to call it to a person.</param>
/// <param name="Bytes">How big it is, so a screen can say so before sending.</param>
public readonly record struct OfferableApp(string Label, long Bytes);

/// <summary>The missing half of Circle AI, and how a person gets it.</summary>
public interface IAppPairing
{
    /// <summary>Where this phone stands. Cheap enough to ask whenever a screen appears.</summary>
    PairingFacts Facts { get; }

    /// <summary>What this phone could hand to somebody else, largest need first.</summary>
    IReadOnlyList<OfferableApp> Offerable { get; }

    /// <summary>
    /// Open Android's share sheet with the installers on it.
    /// </summary>
    /// <returns>False when there was nothing to share or the sheet could not open.</returns>
    /// <remarks>
    /// IT IS THE SHEET THAT DOES THE WORK, not us. Bluetooth, Nearby, Wi-Fi Direct
    /// and the mesh are all routes it offers when the phone has them, and Bluetooth
    /// needs no store, no account, no signal and no other app of ours - which is the
    /// whole reason this is the route rather than a download.
    /// </remarks>
    Task<bool> OfferAsync(CancellationToken ct = default);

    /// <summary>
    /// Send somebody to the Settings switch that permits installing packages.
    /// </summary>
    /// <returns>False when there is no such screen - below Android 8 there is not.</returns>
    /// <remarks>
    /// NOT NEEDED FOR <see cref="InstallServiceAsync"/>: opened with an installer, Android asks about that switch itself, in
    /// place, and goes on once it is given.
    /// </remarks>
    bool OpenInstallPermission();

    /// <summary>
    /// The missing half as our release page has it for this phone; null when the page cannot be reached, or on a head that
    /// has nothing to install. Small enough to ask whenever the screen that offers it appears.
    /// </summary>
    Task<ServiceOffer?> FindServiceAsync(CancellationToken ct = default) => Task.FromResult<ServiceOffer?>(null);

    /// <summary>Whether it is coming down now, for a screen that appears while it does.</summary>
    bool Installing => false;

    /// <summary>
    /// Fetches what <see cref="FindServiceAsync"/> found, checks that it is ours, and opens the phone's own installer with it.
    /// Called while it is already coming down, joins that.
    /// </summary>
    /// <param name="progress">Told how much is down, from 0 to 1.</param>
    /// <param name="ct">Leaves; the fetch goes on. <see cref="StopInstalling"/> ends it.</param>
    Task<InstallStep> InstallServiceAsync(IProgress<double>? progress = null, CancellationToken ct = default) =>
        Task.FromResult(InstallStep.NotHere);

    /// <summary>Ends the fetch; what came down is kept for the next one.</summary>
    void StopInstalling() { }
}
