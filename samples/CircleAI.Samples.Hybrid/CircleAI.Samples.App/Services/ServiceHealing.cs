// ServiceHealing.cs
//
// The Wolverine dashboard, read from the service that runs the self-heal loop.
//
// THE LOOP NEEDS A BRAIN AND THE MODEL CACHES, and this app has neither, so it runs in
// CircleAI. This screen used to say so and show nothing else: three zeroes, buttons that did
// nothing, and a row telling the person to "Open CircleAI" - an app with no icon to open. The
// Healing and HealingSet requests have been on the wire since S6 and LinkedHealing is this
// app's end of them; nothing here used it. Now everything on the dashboard is the service's.
//
// WHAT IS LEFT HERE IS THE ONE THING THE LINK CANNOT SAY: that there is no service at all.
// LinkedHealing answers "nothing seen" when it cannot reach CircleAI, and on a phone without it
// "healed: 0, needs you: 0" reads as "nothing has gone wrong" when the truth is "nothing is
// watching". So the not-installed row stays, and only for that case.
//
// AND THE SCREEN IS TOLD TO LOOK AGAIN AFTER ANYTHING IT CHANGES. A binder cannot push, so
// LinkedHealing never raises Changed, and the dashboard re-reads only on that event - the
// in-process loop raised it after every fix. Raised here after each change the person makes, so
// a mark, a dial or a self-check shows its result without leaving the screen.

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CircleAI.Assistant;
using CircleAI.Client;

namespace CircleAI.Samples.App.Services;

/// <inheritdoc />
public sealed class ServiceHealing(LinkedBrain brain) : IHealingView
{
    /// <summary>The service's healing, over the link.</summary>
    private readonly LinkedHealing _link = new(brain);

    /// <summary>The id of the one row this app writes itself.</summary>
    private const string NoServiceId = "self-heal-no-service";

    /// <inheritdoc />
    /// <remarks>Raised after each change made from this screen; the service cannot push one.</remarks>
    public event Action? Changed;

    /// <inheritdoc />
    public Task<HealthSummary> HealthAsync(CancellationToken ct = default)
        => brain.ServiceInstalled
            ? _link.HealthAsync(ct)
            : Task.FromResult(new HealthSummary(0, 0, 0, null, AutonomyLevel.Off));

    /// <inheritdoc />
    public Task<IReadOnlyList<HealingItem>> HealedAsync(CancellationToken ct = default)
        => brain.ServiceInstalled
            ? _link.HealedAsync(ct)
            : Task.FromResult<IReadOnlyList<HealingItem>>([]);

    /// <inheritdoc />
    public Task<IReadOnlyList<HealingItem>> NeedsYouAsync(CancellationToken ct = default)
        => brain.ServiceInstalled
            ? _link.NeedsYouAsync(ct)
            : Task.FromResult<IReadOnlyList<HealingItem>>([NoService]);

    /// <inheritdoc />
    public Task<AutonomyLevel> AutonomyAsync(CancellationToken ct = default)
        => brain.ServiceInstalled ? _link.AutonomyAsync(ct) : Task.FromResult(AutonomyLevel.Off);

    /// <inheritdoc />
    /// <remarks>
    /// THE SERVICE'S DIAL, not a copy of it here. A dial the service refused throws with the
    /// service's reason - a person who turned the fixing off must not be told it worked when
    /// it did not.
    /// </remarks>
    public async Task SetAutonomyAsync(AutonomyLevel level, CancellationToken ct = default)
    {
        await _link.SetAutonomyAsync(level, ct).ConfigureAwait(false);
        Look();
    }

    /// <inheritdoc />
    public async Task MarkHandledAsync(string id, CancellationToken ct = default)
    {
        // The not-installed row is this app's own sentence; there is nothing to tell the service.
        if (id == NoServiceId) return;

        await _link.MarkHandledAsync(id, ct).ConfigureAwait(false);
        Look();
    }

    /// <inheritdoc />
    /// <remarks>
    /// LOOKED AT AGAIN A FEW SECONDS LATER AS WELL. The check is one sample failure put through
    /// the real loop in the service, and where it lands may be written after this request has
    /// returned; one more look then costs a single read.
    /// </remarks>
    public async Task RunSelfCheckAsync(CancellationToken ct = default)
    {
        await _link.RunSelfCheckAsync(ct).ConfigureAwait(false);
        Look();

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(3), CancellationToken.None).ConfigureAwait(false);
                Look();
            }
            catch { /* a second look is a courtesy */ }
        });
    }

    /// <summary>Tells the dashboard to read again. Never throws.</summary>
    private void Look()
    {
        try { Changed?.Invoke(); }
        catch { /* a listener's failure is not the change's */ }
    }

    /// <summary>The one row this app writes: there is no CircleAI to watch anything.</summary>
    private static HealingItem NoService => new(
        NoServiceId,
        DateTimeOffset.Now,
        "CircleAI is not installed",
        "This app asks CircleAI to think, to listen and to watch itself. "
      + "Install it to use any of them.",
        "Install CircleAI",
        "Escalated",
        NeedsHuman: true);
}
