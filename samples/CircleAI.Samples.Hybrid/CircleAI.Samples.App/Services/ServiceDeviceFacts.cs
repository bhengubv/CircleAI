// ServiceDeviceFacts.cs
//
// What this phone can do is the service's answer, not this app's.
//
// DeviceFacts read the model catalogue and the device probe in THIS process to work
// out which abilities were on. A thin app has neither: it holds no models and makes
// no fit decisions. So it asks the one process that does, and where the link cannot
// carry the question it says so rather than composing a plausible list.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CircleAI.Assistant;
using CircleAI.Client;

namespace CircleAI.Samples.App.Services;

/// <inheritdoc />
public sealed class ServiceDeviceFacts(LinkedBrain brain) : IDeviceFacts
{
    /// <summary>The service's own view of this device, over the link.</summary>
    private readonly LinkedDeviceFacts _link = new(brain);

    /// <summary>The service's setup, for the "Turn on" buttons on the abilities screen.</summary>
    /// <remarks>
    /// The SAME object the setup screen drives, so a download started from either
    /// place is one run rather than two racing for the same file.
    /// </remarks>
    private readonly LinkedSetup _setup = new(brain);

    /// <inheritdoc />
    /// <remarks>
    /// ASKED, NOT INFERRED. This used to derive all four rows from one fact - whether
    /// the link was up - because there was no verb to ask for more, so a device with
    /// the ears but not the eyes read as if everything worked. The service knows
    /// per-ability and now says so.
    /// <para>
    /// The fallback is still the old shape, for the case that is genuinely about this
    /// app rather than the device: no link, nothing to ask.
    /// </para>
    /// </remarks>
    public async Task<IReadOnlyList<AbilityRow>> AbilitiesAsync(CancellationToken ct = default)
    {
        var rows = await _link.AbilitiesAsync(ct).ConfigureAwait(false);
        if (rows.Count > 0) return await WithSwitchesAsync(rows, ct).ConfigureAwait(false);

        var state = await brain.StateAsync(ct).ConfigureAwait(false);
        return new[]
        {
            new AbilityRow("Answering", state.Detail, AbilityState.NotCatalogued),
            new AbilityRow("Talking",   state.Detail, AbilityState.NotCatalogued),
            new AbilityRow("Listening", state.Detail, AbilityState.NotCatalogued),
            new AbilityRow("Seeing",    state.Detail, AbilityState.NotCatalogued),
        };
    }

    /// <inheritdoc />
    /// <remarks>
    /// THE FOOTPRINT IS THE SERVICE'S. "What Circle AI uses" is the models, the voices
    /// and the skill database - none of which are in this process, which is why this
    /// screen showed nothing here at all.
    /// </remarks>
    public Task<StorageReport> StorageAsync(CancellationToken ct = default)
        => _link.StorageAsync(ct);

    /// <inheritdoc />
    /// <remarks>
    /// THE SERVICE'S GRANTS, NOT THIS APP'S. They are different packages with
    /// different permissions - this one asks for three, CircleAI for seven - and the
    /// ones worth looking at are the engine's: it is the package holding the
    /// microphone and the foreground service.
    /// </remarks>
    public Task<IReadOnlyList<PermissionRow>> PermissionsAsync(CancellationToken ct = default)
        => _link.PermissionsAsync(ct);

    /// <inheritdoc />
    /// <remarks>
    /// STRAIGHT THROUGH. The decision belongs to the process that owns the
    /// models, and this app's job is to say it out loud - not to form one.
    /// </remarks>
    public Task<(int Seq, string? Said)> VerdictAsync(CancellationToken ct = default)
        => _link.VerdictAsync(ct);

    /// <inheritdoc />
    /// <remarks>
    /// ANDROID'S OWN SCREEN FOR THAT PACKAGE, because this app cannot grant another
    /// app's permissions and should not look as though it can. The intent names the
    /// service by package, any app may launch it, and it needs no permission of its
    /// own - the same shape as the battery-optimisation list.
    /// <para>
    /// WITHOUT THIS THE SERVICE WAS UNREACHABLE. It ships no launcher icon by design,
    /// so short of knowing to open Settings, scroll an app list and find a name they
    /// have never seen, a person had no way to inspect or withdraw anything.
    /// </para>
    /// </remarks>
    public Task<bool> OpenPermissionsAsync(CancellationToken ct = default)
    {
        if (!brain.ServiceInstalled) return Task.FromResult(false);

        try
        {
            var intent = new Android.Content.Intent(
                Android.Provider.Settings.ActionApplicationDetailsSettings,
                Android.Net.Uri.Parse("package:" + CircleAI.Linking.LinkIpc.HostPackage));

            var activity = Microsoft.Maui.ApplicationModel.Platform.CurrentActivity;
            if (activity is not null)
            {
                activity.StartActivity(intent);
            }
            else
            {
                intent.SetFlags(Android.Content.ActivityFlags.NewTask);
                Android.App.Application.Context.StartActivity(intent);
            }

            return Task.FromResult(true);
        }
        catch (Exception ex)
        {
            Android.Util.Log.Warn("CircleAI.Facts", "could not open CircleAI's settings: " + ex.Message);
            return Task.FromResult(false);
        }
    }

    /// <inheritdoc />
    public async Task<PhoneFacts> PhoneAsync(CancellationToken ct = default)
    {
        var state = await brain.StateAsync(ct).ConfigureAwait(false);
        return new PhoneFacts(
            new[]
            {
                new PhoneFact("Where it runs",
                    "In CircleAI, on this phone. This app holds no models of its own."),
                new PhoneFact("Right now", state.Detail),
            },
            Array.Empty<string>());
    }

    /// <summary>
    /// The rows, with what the person switched off shown as off.
    /// </summary>
    /// <remarks>
    /// THE ABILITIES VERB READS THE DISK; IT DOES NOT KNOW ABOUT THE SWITCH. A voice the person
    /// switched off is still on the phone, so the row came back "On" with a tick - and the
    /// "Turn off" beside it would have looked as if it did nothing. What the service says is
    /// switched off (CanDoNow) is drawn the way the contract already has for "everything is here
    /// and it is not switched on": Ready, with a "Turn on" button and no size.
    /// <para>
    /// A service too old to say, or one that will not, changes nothing: the rows stand as read.
    /// </para>
    /// </remarks>
    private async Task<IReadOnlyList<AbilityRow>> WithSwitchesAsync(IReadOnlyList<AbilityRow> rows, CancellationToken ct)
    {
        var (now, _) = await _link.CanDoNowAsync(ct).ConfigureAwait(false);
        if (now.Count == 0) return rows;

        var off = new HashSet<string>(
            now.Where(r => r.State == NowState.Off).Select(r => r.Title), StringComparer.Ordinal);
        if (off.Count == 0) return rows;

        return [.. rows.Select(r => off.Contains(r.Title) && r.State == AbilityState.On
            ? r with { State = AbilityState.Ready, CanTurnOff = false }
            : r)];
    }

    /// <inheritdoc />
    /// <remarks>
    /// ONE ABILITY, NOT THE WHOLE PLAN (2026-12-12). This used to start the service's whole setup
    /// run whatever was tapped, because there was no way to ask for one ability; there has been
    /// since AbilitySet. It switches the ability on - withdrawing the person's earlier "off" -
    /// starts what it needs downloading in the service, and this follows it on the service's own
    /// live answer (CanDoNow) until it can do it, reporting how far it has got.
    /// <para>
    /// LEAVING THE SCREEN STOPS THE FOLLOWING, NOT THE DOWNLOAD: that belongs to the service and
    /// carries on. A service too old to switch one ability gets the whole plan, as before.
    /// </para>
    /// </remarks>
    public async Task<string> TurnOnAsync(string title, IProgress<string>? progress = null,
                                          CancellationToken ct = default)
    {
        if (!brain.ServiceInstalled) return "Install CircleAI to use this.";

        var state = await brain.StateAsync(ct).ConfigureAwait(false);
        if (!state.Ready)
            return "Approve CircleAI in Settings first, then this can be turned on.";

        try
        {
            var (_, why) = await _link.SetAbilityAsync(title, on: true, ct).ConfigureAwait(false);
            if (why == "unknown verb") return await WholePlanAsync(progress, ct).ConfigureAwait(false);
            if (why is not null) return why;

            return await FollowAsync(title, progress, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return Trouble.Say(ex);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// OFF MEANS NOT FETCHED AGAIN, NOT DELETED - the service's rule (DeviceFacts.TurnOffAsync):
    /// what the ability needs is never brought back behind the person's back, and what is already
    /// on the phone stays until they clear it. "Off" is the contract's word for success; anything
    /// else is the reason, for the row to show.
    /// </remarks>
    public async Task<string> TurnOffAsync(string title, CancellationToken ct = default)
    {
        if (!brain.ServiceInstalled) return "Install CircleAI to use this.";

        var (_, why) = await _link.SetAbilityAsync(title, on: false, ct).ConfigureAwait(false);
        return why switch
        {
            null => "Off",
            "unknown verb" => "This Circle AI cannot switch abilities off yet - update it.",
            _ => why,
        };
    }

    /// <inheritdoc />
    public Task<string> ReclaimStorageAsync(CancellationToken ct = default) => _link.ReclaimStorageAsync(ct);

    /// <summary>How long nothing at all may be on its way before the follow says so.</summary>
    /// <remarks>
    /// A FETCH TAKES A MOMENT TO APPEAR. Switching an ability on starts its download in the service's
    /// background, and the first poll or two can land before the setup board has it - "not on this
    /// phone yet" is then true and not final. Past this, it is final: nothing is coming.
    /// </remarks>
    private static readonly TimeSpan NothingComing = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Follows an ability the service has just switched on, until it can do it - or says why not.
    /// </summary>
    private async Task<string> FollowAsync(string title, IProgress<string>? progress, CancellationToken ct)
    {
        var since = DateTimeOffset.UtcNow;
        while (true)
        {
            var (rows, _) = await _link.CanDoNowAsync(ct).ConfigureAwait(false);
            var row = rows.FirstOrDefault(r => r.Title == title);

            if (row is null || row.State == NowState.Missing)
            {
                if (DateTimeOffset.UtcNow - since > NothingComing)
                    return "It could not start downloading - check the connection and try again.";
                progress?.Report("Starting…");
            }
            else if (row.State is NowState.Now or NowState.NotOn)
            {
                // "On" IS THE CONTRACT'S WORD FOR SUCCESS, NOT A SENTENCE ABOUT IT. The screen
                // compares this to "On" and treats anything else as the reason it failed. NotOn is
                // "everything is here and nothing is listening yet" - the wake word, whose listener
                // the screen starts itself once this says On.
                return "On";
            }
            else if (row.State == NowState.Soon)
            {
                // THE NUMBER WHEN THERE IS ONE, which is what fits on the row's button; the
                // sentence otherwise - "waiting for Wi-Fi" is worth more than a frozen 0%.
                progress?.Report(row.Progress is { } p ? $"{Math.Round(p * 100):0}%" : row.Detail);
                since = DateTimeOffset.UtcNow;
            }
            else
            {
                // Off, Resting, Cannot: the service's own sentence says why.
                return row.Detail;
            }

            await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
        }
    }

    /// <summary>The whole setup run - what an older service, which cannot switch one ability, still gets.</summary>
    private async Task<string> WholePlanAsync(IProgress<string>? progress, CancellationToken ct)
    {
        var relay = progress is null
            ? null
            : new Progress<SetupProgressReport>(p => progress.Report($"{p.Title} — {p.Fraction:P0}"));

        await _setup.RunAsync(relay, ct).ConfigureAwait(false);
        return "On";
    }
}
