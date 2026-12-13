// DeviceFootprint.cs
//
// What Circle AI is actually taking up on this phone, and what of it costs the
// person nothing to give back.
//
// THE POINT OF THE BREAKDOWN IS THE RECLAIMABLE / PRECIOUS LINE. Freeing space
// is only safe when it costs the person nothing: the models were DOWNLOADED and
// cost data to fetch again - on a data-poor user, maybe impossible - so they are
// precious and never reclaimed without a say-so. The skill library and the
// espeak data were UNPACKED from the APK and the cache is regenerable audio;
// all three come back for free, so they are what the budget may reclaim.
//
// AND THE CACHE IS NOT ALL SCRATCH ANY MORE. The C# engine keeps the brain's
// working files in it - its stores, its index and its primed starts - and a
// loaded brain reads them on every turn. They are counted on a line of their own
// (BrainBytes), never as freeable cache: CacheFiles walks around them, and every
// tidy walks through CacheFiles (CacheEviction.Walk says which tidies).

using System.IO;
using CircleAI.Assistant;

namespace CircleAI.Assistant.Device;

/// <summary>Circle AI's on-disk footprint, by category, in bytes.</summary>
/// <param name="ModelsBytes">Downloaded models - precious, costs data to replace.</param>
/// <param name="MemoryBytes">The person's memory store - precious, irreplaceable.</param>
/// <param name="SkillsBytes">The skill library - unpacked from the APK, free to rebuild.</param>
/// <param name="VoiceDataBytes">espeak dictionaries - unpacked from the APK, free to rebuild.</param>
/// <param name="CacheBytes">
/// Generated audio and scratch - regenerable at no cost, and the only part of the cache a tidy
/// may free. The brain's working files are not in it: they are <paramref name="BrainBytes"/>.
/// </param>
/// <param name="BrainBytes">
/// The brain's working files in the cache folder - the engine's stores, its index and its primed
/// starts. Made again from the models when one loads, so they cost no data; never freed by a tidy,
/// because deleting them under a loaded brain stops it answering. Zero where nothing measured them.
/// </param>
public readonly record struct Footprint(
    long ModelsBytes,
    long MemoryBytes,
    long SkillsBytes,
    long VoiceDataBytes,
    long CacheBytes,
    long BrainBytes = 0)
{
    /// <summary>Everything Circle AI holds on disk.</summary>
    public long TotalBytes => ModelsBytes + MemoryBytes + SkillsBytes + VoiceDataBytes + CacheBytes + BrainBytes;

    /// <summary>What can be freed at NO cost to the person - regenerable, no network.</summary>
    public long ReclaimableBytes => SkillsBytes + VoiceDataBytes + CacheBytes;

    /// <summary>What must not be touched without a say-so - downloaded or irreplaceable.</summary>
    public long PreciousBytes => ModelsBytes + MemoryBytes;
}

/// <summary>Measures where Circle AI's storage goes.</summary>
public static class DeviceFootprint
{
    /// <summary>Add up each category from the actual directories on disk.</summary>
    public static Footprint Measure()
    {
        var models = DirSize(ModelStore.Path);
        var memory = DirSize(Path.Combine(AppPaths.Data, "CircleAI", "memory"));
        var skills = DirSize(Path.Combine(AppPaths.Data, "skills"));
        var voice  = DirSize(Path.Combine(AppPaths.Data, "espeak"));
        var cache  = CacheBytes();

        long brain = 0;
        foreach (var folder in BrainFolders() ?? []) brain += DirSize(folder);

        return new Footprint(models, memory, skills, voice, cache, brain);
    }

    /// <summary>
    /// The brain's working folders - where the engine keeps its stores, its index and its primed
    /// starts - or null when they cannot be named.
    /// </summary>
    /// <remarks>
    /// THE ENGINE'S OWN DEFAULT, READ FROM THE ENGINE: BrainFactory leaves the store folder unset,
    /// so every brain this service builds keeps its stores in
    /// <c>ManagedChatGenerator.DefaultStoreDirectory</c> - the platform's temp path, which on
    /// Android is this app's cache folder. Null if reading it fails, and then
    /// <see cref="CacheFiles"/> offers nothing rather than everything.
    /// </remarks>
    public static IReadOnlyList<string>? BrainFolders()
    {
        try { return CacheEviction.BrainFolders(CircleAI.Inference.Managed.ManagedChatGenerator.DefaultStoreDirectory); }
        catch { return null; }
    }

    /// <summary>
    /// The cache as individual files, for the evictor to age out or cap, and for the one-tap free.
    /// </summary>
    /// <remarks>
    /// ONLY THE CACHE ROOT, <see cref="AppPaths.Cache"/> - never the models or the
    /// memory store, which live under different roots and are precious. That is the
    /// invariant the pure <see cref="CacheEviction"/> leans on: it can only drop
    /// what it is handed, and it is only ever handed this. Privacy-first means
    /// there is no copy of memory anywhere, so memory is not a cache and is never
    /// enumerated here.
    /// <para>
    /// AND NOT THE BRAIN'S FOLDERS INSIDE IT (2026-12-12). This walked the whole cache, so the
    /// engine's stores were "cache" to every tidy - and the oldest files in it, first in line for
    /// the cap. <see cref="CacheEviction.Walk"/> never goes into <see cref="BrainFolders"/>.
    /// </para>
    /// <para>
    /// LastUsedUtc is the later of last-access and last-write. Android usually does
    /// not track access time (noatime/relatime), so in practice this is last-write
    /// - the right clock for write-once generated audio; see <see cref="CacheFile"/>.
    /// </para>
    /// </remarks>
    public static IReadOnlyList<CacheFile> CacheFiles()
    {
        try { return CacheEviction.Walk(AppPaths.Cache, BrainFolders()); }
        catch { return []; }   // no cache folder to read - empty, never throws
    }

    /// <summary>What a tidy may free from the cache right now: <see cref="CacheFiles"/>, added up.</summary>
    public static long CacheBytes()
    {
        long total = 0;
        foreach (var file in CacheFiles()) total += file.Bytes;
        return total;
    }

    /// <summary>Sum of a directory tree, or 0 - never throws on one bad file.</summary>
    private static long DirSize(string path)
    {
        try
        {
            if (string.IsNullOrEmpty(path) || !Directory.Exists(path)) return 0;

            long total = 0;
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                try { total += new FileInfo(file).Length; }
                catch { /* a file that vanished or cannot be stat'd is not worth failing over */ }
            }
            return total;
        }
        catch
        {
            return 0;
        }
    }
}
