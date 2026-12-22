// ServicePairing.cs
//
// Circle AI is two apps, and only one of them has an icon.
//
// THE THIN APP CANNOT THINK. After the split the app holds no model at all - every
// question travels app -> link -> CircleAIService, which is where the brain, the
// models, the voices and the skill library live. Installed on its own, the app is a
// set of screens that cannot answer anything, and nothing on it says why. The link
// simply reports that Circle AI is not installed, which is confusing wording for
// somebody looking straight at the Circle AI they just installed.
//
// SO THE PAIR HAS TO EXPLAIN ITSELF. This is the product half of that: whether the
// other half is here, whether this phone will even allow it to be installed, and
// the hand-off to Android's own installer. The app renders it; none of the
// reasoning lives in a screen.
//
// AND IT COMES FROM ANOTHER PHONE, NOT FROM A STORE OR THE MESH.
//
// The mesh cannot be the first hop: fetching the brain over Aether needs
// AetherNetService, which is itself another install on a phone that has nothing.
// Chicken and egg. A store needs a store and a signal; a download needs a signal.
// What needs nothing at all is Android's own share sheet - a phone that already has
// Circle AI hands over the installer itself, by Bluetooth if that is all there is.
// Nearby, Wi-Fi Direct and the Aether mesh appear on that same sheet when the phone
// has them, so the mesh is a route it may take rather than a thing it requires.
//
// AppShare is the giving half. This is the receiving half.
//
// A PHONE WITH A SIGNAL NEEDS NOBODY ELSE'S (2026-12-17). Our release page has the installer, and ServiceRelease finds and
// fetches it; here is the check that it is ours, and the hand-off to Android. Another phone stays the way in without one.
//
// ANDROID ASKS AGAIN, WHATEVER WE DO. Installing a package needs
// REQUEST_INSTALL_PACKAGES, and even holding it the system shows its own
// confirmation with the app's name and permissions on it. That is the right
// behaviour and this does not try to get around it: the prompt here is about
// CONSENT TO FETCH, and the system's is about consent to install.

using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using CircleAI.Linking;

namespace CircleAI.Client;

/// <summary>What is missing, if anything, before this phone can think.</summary>
/// <param name="ServiceInstalled">Is the other half of Circle AI here?</param>
/// <param name="MayInstall">
/// Will this phone let this app install a package? Always true below Android 8,
/// where the permission did not exist.
/// </param>
public readonly record struct PairingState(bool ServiceInstalled, bool MayInstall)
{
    /// <summary>Nothing to do - the pair is complete.</summary>
    public bool IsPaired => ServiceInstalled;
}

/// <summary>The missing half of Circle AI, and how to go and get it.</summary>
public static class ServicePairing
{
    /// <summary>What the person is being asked to add, in their words.</summary>
    /// <remarks>
    /// ONE OWNER, IN CircleAI.Assistant, because the screen that shows these cannot
    /// reference this assembly - it is Android-only and the shared UI is not. These
    /// forward rather than restate; two copies of a sentence drift the first time
    /// somebody improves one of them.
    /// </remarks>
    public const string Name = CircleAI.Assistant.AssistantPairingCopy.Name;

    /// <summary>Why it is a separate thing at all, in one sentence.</summary>
    public const string Why = CircleAI.Assistant.AssistantPairingCopy.Why;

    /// <summary>How to get it, on a phone with nothing else on it.</summary>
    public const string HowToGet = CircleAI.Assistant.AssistantPairingCopy.HowToGet;

    /// <summary>Is the other half here, and will this phone let us fetch it?</summary>
    public static PairingState Check(Context context)
    {
        ArgumentNullException.ThrowIfNull(context);

        return new PairingState(
            ServiceInstalled: CircleAiLinkClient.IsInstalled(context),
            MayInstall:       MayInstallPackages(context));
    }

    /// <summary>
    /// Whether this app holds the permission Android needs to install a package.
    /// </summary>
    /// <remarks>
    /// IT IS NOT A RUNTIME PERMISSION AND THERE IS NO DIALOG FOR IT. From Android 8
    /// it is a per-app setting on a Settings screen the person has to visit, which
    /// is why this is a question with its own answer rather than something that can
    /// be requested inline. Below 8 there was no such gate.
    /// </remarks>
    public static bool MayInstallPackages(Context context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!OperatingSystem.IsAndroidVersionAtLeast(26)) return true;

        try { return context.PackageManager?.CanRequestPackageInstalls() ?? false; }
        catch { return false; }
    }

    /// <summary>The Settings screen where that permission is granted.</summary>
    /// <remarks>
    /// PER-APP, NOT THE GLOBAL LIST. The targeted action drops somebody on this
    /// app's own switch; without the package URI they land on a list of every app
    /// on the phone and have to find us, which is how an instruction that is
    /// technically correct still fails.
    /// </remarks>
    public static Intent? InstallPermissionSettings(Context context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!OperatingSystem.IsAndroidVersionAtLeast(26)) return null;

        var intent = new Intent(Android.Provider.Settings.ActionManageUnknownAppSources);
        intent.SetData(Android.Net.Uri.Parse("package:" + context.PackageName));
        intent.AddFlags(ActivityFlags.NewTask);
        return intent;
    }

    /// <summary>
    /// Whether a downloaded package is Circle AI Service, signed with the key this app is signed with.
    /// </summary>
    /// <param name="context">Any context.</param>
    /// <param name="apk">The downloaded file's path.</param>
    /// <remarks>
    /// THE CHECKSUM SAYS IT CAME DOWN WHOLE; ONLY THIS SAYS WHO MADE IT. The list of checksums comes from the same page as
    /// the file, so whoever could change one could change both. Nobody but us can sign as this app is signed, and the key is
    /// read from this app rather than written down, so it cannot go stale.
    /// <para>
    /// BOTH FLAGS, because Android 9 and 10 read a FILE's signers only when the old one is asked for, and answer the new one
    /// alone with nothing.
    /// </para>
    /// </remarks>
    public static bool IsOurs(Context context, string apk)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(apk);
        try
        {
            if (context.PackageManager is not { } packages || context.PackageName is not { Length: > 0 } me) return false;
#pragma warning disable CS0618 // Signatures is deprecated, and the only one a file answers to on Android 9 and 10
            var flags = OperatingSystem.IsAndroidVersionAtLeast(28)
                ? PackageInfoFlags.SigningCertificates | PackageInfoFlags.Signatures
                : PackageInfoFlags.Signatures;
#pragma warning restore CS0618
            if (packages.GetPackageArchiveInfo(apk, flags) is not { } file || file.PackageName != ServicePackage) return false;
            var theirs = Signers(file);
            return theirs.Count > 0 && theirs.SetEquals(Signers(packages.GetPackageInfo(me, flags)));
        }
        catch { return false; }   // a file that cannot be read is not one to open
    }

    // Who signed a package, each as its certificate's bytes.
    private static HashSet<string> Signers(PackageInfo? package)
    {
        var signers = new HashSet<string>(StringComparer.Ordinal);
        if (package is null) return signers;
        IEnumerable<Signature>? certificates = null;
        if (OperatingSystem.IsAndroidVersionAtLeast(28)) certificates = package.SigningInfo?.GetApkContentsSigners();
#pragma warning disable CS0618
        certificates ??= package.Signatures;
#pragma warning restore CS0618
        foreach (var certificate in certificates ?? [])
            if (certificate.ToByteArray() is { Length: > 0 } bytes) signers.Add(Convert.ToHexString(bytes));
        return signers;
    }

    /// <summary>Hand a downloaded package to Android's installer.</summary>
    /// <param name="context">Any context; the activity flag is set either way.</param>
    /// <param name="apk">A content:// URI from this app's FileProvider.</param>
    /// <remarks>
    /// A CONTENT URI, NOT A FILE PATH. Since Android 7 a file:// URI handed to
    /// another app throws FileUriExposedException, and the installer is another
    /// app. The caller exports the download through its own FileProvider and passes
    /// what that returns.
    ///
    /// THE SYSTEM CONFIRMS, NOT US. This opens Android's installer, which shows the
    /// package's real name, signature and permissions. Whatever a screen in this app
    /// said a moment ago, that is the screen somebody actually agrees on.
    /// <para>
    /// ON TOP OF THE SCREEN IT WAS STARTED FROM, NOT BESIDE IT (2026-12-17). Started as a task of its own, the installer had
    /// nothing of ours under it: on AngelDust it finished and left the person on the settings page it had opened on the way
    /// ("After Service installs it doesnt navigate back to Circle AI app"). Give it an Activity and it opens in that screen's
    /// own task, goes when it is done without a screen of its own to be dismissed, and <see cref="ComeBackAsync"/> sees to
    /// what it leaves behind.
    /// </para>
    /// </remarks>
    public static Intent InstallIntent(Context context, Android.Net.Uri apk)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(apk);

        var intent = new Intent(Intent.ActionView);
        intent.SetDataAndType(apk, "application/vnd.android.package-archive");
        intent.AddFlags(ActivityFlags.GrantReadUriPermission);
        intent.PutExtra(Intent.ExtraReturnResult, true);
        if (context is not Activity) intent.AddFlags(ActivityFlags.NewTask);   // the only way to start one from no screen
        return intent;
    }

    /// <summary>
    /// Brings <paramref name="screen"/> back to the front once the service is on the phone, over whatever the installer left
    /// there. Gives up after <paramref name="within"/>, or when the screen goes: Back still leads to it.
    /// </summary>
    /// <remarks>
    /// LOOKED FOR, NOT TOLD OF. Android tells an app of a new package, but not one it has put to sleep behind another screen,
    /// and asking whether one package is there costs next to nothing.
    /// </remarks>
    public static async Task ComeBackAsync(Activity screen, TimeSpan within)
    {
        ArgumentNullException.ThrowIfNull(screen);
        for (var waited = TimeSpan.Zero; waited < within && !screen.IsDestroyed; waited += Glance)
        {
            await Task.Delay(Glance).ConfigureAwait(false);
            if (!CircleAiLinkClient.IsInstalled(screen)) continue;
            screen.RunOnUiThread(() =>
            {
                if (screen.IsDestroyed || screen.HasWindowFocus) return;   // gone, or already back
                try { screen.StartActivity(new Intent(screen, screen.Class).AddFlags(ActivityFlags.ClearTop | ActivityFlags.SingleTop)); }
                catch (ActivityNotFoundException) { /* Back leads here */ }
            });
            return;
        }
    }

    private static readonly TimeSpan Glance = TimeSpan.FromMilliseconds(500);

    /// <summary>The package this app is looking for.</summary>
    /// <remarks>One owner: the same constant the link binds to, never a second copy.</remarks>
    public static string ServicePackage => LinkIpc.HostPackage;
}
