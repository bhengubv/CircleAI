// ServiceRelease.cs
//
// THE OTHER HALF OF CIRCLE AI, FOUND WHERE WE PUBLISH IT.
//
// Opened on a phone without Circle AI Service, the app said what was missing and that somebody else's phone could send
// it, and stopped there. On AngelDust on 2026-12-17 that read as a crash, and the owner's word on it was: "it should have
// found the repo and asked to install the service".
//
// ONE SMALL REQUEST, NO ACCOUNT, NO API. The release page is public, and every release carries SHA256SUMS: a line for each
// file in it, its checksum and its name. Asked for through "latest", that one list says which installer this phone needs,
// which version it is and what its bytes must add up to.
//
// A DROPPED CONNECTION COSTS WHAT WAS NOT YET DOWN. 77 MB on a phone's data is minutes, and a try that started again from
// nothing would never end on a poor line: what has come down is kept, and the next try goes on from there.
//
// WHAT COMES DOWN IS CHECKED BEFORE ANYTHING OPENS IT: here, that it is the file the release lists, whole; and on the
// phone, that it is signed with this app's own key (ServicePairing.IsOurs), which is what says who made it.

using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using CircleAI.Core;
using CircleAI.Core.Sources;

namespace CircleAI.Linking;

/// <summary>Circle AI Service's installer for one kind of phone, as our latest release has it.</summary>
/// <param name="Version">The release's version, read from the file's name: "3.9.3".</param>
/// <param name="FileName">The installer's name in the release.</param>
/// <param name="Url">Where it downloads from.</param>
/// <param name="Sha256">What its bytes add up to, as the release lists it.</param>
/// <param name="Bytes">How big it is; 0 when the page would not say.</param>
public sealed record ServiceInstaller(string Version, string FileName, Uri Url, string Sha256, long Bytes);

/// <summary>Finds Circle AI Service's installer in our latest release, and fetches it.</summary>
public sealed class ServiceRelease
{
    /// <summary>Where we publish Circle AI: public, read with no account.</summary>
    public const string Page = "https://github.com/bhengubv/CircleAI/releases";

    // Long enough for a slow line to answer two small questions, short enough that a screen is not left looking.
    private static readonly TimeSpan LookingTakes = TimeSpan.FromSeconds(20);

    // How many tries in a row may bring nothing before the line is given up on for now.
    private const int EmptyTries = 5;

    // The names scripts/cut-release-artefacts.ps1 gives the service's installers: CircleAIService-3.9.3-vc63.apk, and
    // the same with -32bit for phones that run nothing else.
    private static readonly Regex Installer = new(
        @"^CircleAIService-(?<version>[0-9]+(\.[0-9]+)+)-vc[0-9]+(?<small>-32bit)?\.apk$", RegexOptions.CultureInvariant);

    private readonly HttpClient _http;
    private readonly Func<TimeSpan, CancellationToken, Task> _wait;

    /// <summary>Looks with a client of its own.</summary>
    public ServiceRelease() : this(new HttpClient { Timeout = Timeout.InfiniteTimeSpan }) { }

    /// <summary>Looks through <paramref name="http"/>, waiting between tries with <paramref name="wait"/> (a test's clock).</summary>
    internal ServiceRelease(HttpClient http, Func<TimeSpan, CancellationToken, Task>? wait = null)
    {
        ArgumentNullException.ThrowIfNull(http);
        _http = http;
        _wait = wait ?? Task.Delay;
    }

    /// <summary>
    /// The installer for this kind of phone in the latest release; null when the page cannot be reached now or carries none.
    /// </summary>
    /// <param name="sixtyFourBit">Whether the phone runs 64-bit apps; one that does not takes the 32-bit installer.</param>
    /// <param name="ct">Stops looking.</param>
    public async Task<ServiceInstaller?> FindAsync(bool sixtyFourBit, CancellationToken ct = default)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(LookingTakes);
        try
        {
            var list = await _http.GetStringAsync(Page + "/latest/download/SHA256SUMS", limit.Token).ConfigureAwait(false);
            if (Read(list, sixtyFourBit) is not { } found) return null;

            // HOW BIG IT IS, ASKED BEFORE ANYBODY IS: a person is told the size before they say yes to it. A page that will
            // not say leaves the offer without one.
            try
            {
                using var ask = new HttpRequestMessage(HttpMethod.Head, found.Url);
                using var answer = await _http.SendAsync(ask, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
                return answer.IsSuccessStatusCode ? found with { Bytes = answer.Content.Headers.ContentLength ?? 0 } : found;
            }
            catch (HttpRequestException) { return found; }
        }
        catch (HttpRequestException) { return null; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }   // took too long, not called off
    }

    /// <summary>The installer a release's list of checksums names for this kind of phone, or null.</summary>
    internal static ServiceInstaller? Read(string list, bool sixtyFourBit)
    {
        foreach (var line in list.Split('\n'))
        {
            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 2 || parts[0].Length != 64) continue;
            var name = parts[1].TrimStart('*');   // how sha256sum marks a file read as bytes
            var match = Installer.Match(name);
            if (!match.Success || match.Groups["small"].Success == sixtyFourBit) continue;
            return new ServiceInstaller(match.Groups["version"].Value, name, new Uri($"{Page}/latest/download/{name}"), parts[0], 0);
        }
        return null;
    }

    /// <summary>
    /// Brings <paramref name="installer"/> down into <paramref name="folder"/> - the rest of it, where some came down before -
    /// and returns the file once it is whole.
    /// </summary>
    /// <param name="installer">What <see cref="FindAsync"/> found.</param>
    /// <param name="folder">A folder of this app's own, kept between tries.</param>
    /// <param name="progress">Told how much of it is down, from 0 to 1.</param>
    /// <param name="ct">Stops; what has come down stays for the next try.</param>
    /// <exception cref="InvalidDataException">What came down is not the file the release lists; it is deleted.</exception>
    /// <exception cref="HttpRequestException">The page could not be reached, after several tries.</exception>
    public async Task<string> FetchAsync(ServiceInstaller installer, string folder, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(installer);
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        Directory.CreateDirectory(folder);
        var whole = Path.Combine(folder, installer.FileName);
        var part = whole + ".part";

        // AN OLDER VERSION'S INSTALLER, OR HALF OF ONE, WILL NEVER BE FINISHED NOW, and it is tens of megabytes on a phone
        // chosen for being cheap.
        foreach (var other in Directory.EnumerateFiles(folder, "CircleAIService-*"))
            if (other != whole && other != part) File.Delete(other);

        if (File.Exists(whole))
        {
            if (await AddsUpAsync(whole, installer.Sha256, ct).ConfigureAwait(false)) return whole;
            File.Delete(whole);
        }

        for (var empty = 0; !(installer.Bytes > 0 && LengthOf(part) == installer.Bytes);)
        {
            if (installer.Bytes > 0 && LengthOf(part) > installer.Bytes) File.Delete(part);   // more than there is of it: another file's
            var before = LengthOf(part);
            try
            {
                await SourceDownloadHelper.DownloadWithProgressAsync(_http, installer.Url.AbsoluteUri, part, new Fraction(installer.Bytes, progress), ct)
                    .ConfigureAwait(false);
                break;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException && !ct.IsCancellationRequested)
            {
                if (ex is HttpRequestException { StatusCode: HttpStatusCode.RequestedRangeNotSatisfiable }) File.Delete(part);
                empty = LengthOf(part) > before ? 0 : empty + 1;
                if (empty == EmptyTries) throw ex as HttpRequestException ?? new HttpRequestException("The line dropped, and would not come back.", ex);
                await _wait(TimeSpan.FromSeconds(1 << empty), ct).ConfigureAwait(false);
            }
        }

        if (!await AddsUpAsync(part, installer.Sha256, ct).ConfigureAwait(false))
        {
            File.Delete(part);
            throw new InvalidDataException($"{installer.FileName} did not come down as the release lists it.");
        }
        File.Move(part, whole, overwrite: true);
        progress?.Report(1);
        return whole;
    }

    private static long LengthOf(string file) => File.Exists(file) ? new FileInfo(file).Length : 0;

    private static async Task<bool> AddsUpAsync(string file, string sha256, CancellationToken ct)
    {
        await using var stream = File.OpenRead(file);
        var sum = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
        return Convert.ToHexString(sum).Equals(sha256, StringComparison.OrdinalIgnoreCase);
    }

    // The download's bytes as a share of the whole, for a bar.
    private sealed class Fraction(long bytes, IProgress<double>? progress) : IProgress<DownloadProgress>
    {
        public void Report(DownloadProgress value)
        {
            var all = value.TotalBytes > 0 ? value.TotalBytes : bytes;
            if (all > 0) progress?.Report(Math.Clamp((double)value.BytesReceived / all, 0, 1));
        }
    }
}
