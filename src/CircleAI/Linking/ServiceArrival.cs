// ServiceArrival.cs
//
// ONE FETCH OF THE SERVICE AT A TIME, WHOEVER ASKS FOR IT.
//
// 77 MB takes minutes, and somebody waiting for it looks around: they leave Home, come back, press the big circle instead
// of the button. Each of those is the same errand, so there is one run and a screen joins it - the rule ISetup.RunAsync
// keeps for the models. Leaving a screen does not end it; pressing Stop does, and what came down is kept.

using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using CircleAI.Assistant;

namespace CircleAI.Linking;

/// <summary>Circle AI Service on its way to this phone: found, fetched, and handed to the phone's own installer.</summary>
public sealed class ServiceArrival
{
    private readonly ServiceRelease _release;
    private readonly string _folder;
    private readonly Func<string, InstallStep> _open;
    private readonly Func<string, long?> _room;
    private readonly object _gate = new();

    private ServiceInstaller? _found;
    private Task<InstallStep>? _run;
    private CancellationTokenSource? _stop;
    private double _down;
    private Action<double>? _told;

    /// <summary>An arrival kept in <paramref name="folder"/>.</summary>
    /// <param name="release">Where it is found and fetched from.</param>
    /// <param name="folder">A folder of the app's own, kept between tries.</param>
    /// <param name="open">
    /// Handed the installer once it is whole: checks that it is ours and opens the phone's own installer with it
    /// (<see cref="InstallStep.AskingThePhone"/>), or says <see cref="InstallStep.NotOurs"/>.
    /// </param>
    public ServiceArrival(ServiceRelease release, string folder, Func<string, InstallStep> open) : this(release, folder, open, RoomIn) { }

    internal ServiceArrival(ServiceRelease release, string folder, Func<string, InstallStep> open, Func<string, long?> room)
    {
        ArgumentNullException.ThrowIfNull(release);
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        ArgumentNullException.ThrowIfNull(open);
        _release = release;
        _folder = folder;
        _open = open;
        _room = room;
    }

    /// <summary>Whether it is coming down now.</summary>
    public bool Running
    {
        get { lock (_gate) return _run is { IsCompleted: false }; }
    }

    /// <summary>What there is to fetch for this kind of phone; null when the release page cannot be reached and never was.</summary>
    public async Task<ServiceOffer?> FindAsync(bool sixtyFourBit, CancellationToken ct = default)
    {
        var found = await _release.FindAsync(sixtyFourBit, ct).ConfigureAwait(false);
        lock (_gate)
        {
            _found = found ?? _found;
            return _found is { } here ? new ServiceOffer(here.Version, here.Bytes) : null;
        }
    }

    /// <summary>
    /// Fetches what was found and opens the phone's installer with it - or joins the fetch already under way.
    /// </summary>
    /// <param name="progress">Told how much is down, from 0 to 1.</param>
    /// <param name="ct">Leaves; the fetch goes on. <see cref="Stop"/> ends it.</param>
    public async Task<InstallStep> RunAsync(IProgress<double>? progress = null, CancellationToken ct = default)
    {
        void Tell(double down) => progress?.Report(down);

        Task<InstallStep> run;
        lock (_gate)
        {
            if (_run is not { IsCompleted: false })
            {
                if (_found is not { } installer) return InstallStep.NotReached;
                var stop = _stop = new CancellationTokenSource();
                Volatile.Write(ref _down, 0);
                _run = Task.Run(() => FetchAndOpenAsync(installer, stop.Token), CancellationToken.None);
            }
            run = _run;
            _told += Tell;
        }
        try
        {
            Tell(Volatile.Read(ref _down));
            return await run.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate) _told -= Tell;
        }
    }

    /// <summary>Ends the fetch; what has come down is kept for the next one.</summary>
    public void Stop()
    {
        lock (_gate) _stop?.Cancel();
    }

    private async Task<InstallStep> FetchAndOpenAsync(ServiceInstaller installer, CancellationToken stop)
    {
        try
        {
            // ROOM FOR IT TWICE: the installer, and the app Android unpacks from it.
            Directory.CreateDirectory(_folder);
            if (_room(_folder) is { } free && free < 2 * installer.Bytes) return InstallStep.NoRoom;

            var file = await _release.FetchAsync(installer, _folder, new Down(this), stop).ConfigureAwait(false);
            var step = _open(file);
            if (step == InstallStep.NotOurs) File.Delete(file);
            return step;
        }
        catch (Exception) when (stop.IsCancellationRequested) { return InstallStep.Stopped; }   // however the line says so
        catch (InvalidDataException) { return InstallStep.NotOurs; }
        catch (Exception ex) when (ex is HttpRequestException or IOException) { return InstallStep.NotReached; }
    }

    // The free bytes where the folder is, or null when the phone will not say.
    private static long? RoomIn(string folder)
    {
        try { return new DriveInfo(folder).AvailableFreeSpace; }
        catch { return null; }
    }

    private sealed class Down(ServiceArrival arrival) : IProgress<double>
    {
        public void Report(double value)
        {
            Volatile.Write(ref arrival._down, value);
            Action<double>? told;
            lock (arrival._gate) told = arrival._told;
            told?.Invoke(value);
        }
    }
}
