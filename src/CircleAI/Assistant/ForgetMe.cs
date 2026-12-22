// ForgetMe.cs
//
// "DELETE EVERYTHING IT KNOWS ABOUT YOU", AND MEANING IT.
//
// The You screen asked that, deleted one file - the profile - and said "Everything it knew about you is gone from this
// phone". Found on 2026-12-16 by reading what the button does; 3.9.1 to 3.9.3 shipped it. What the person had told the
// assistant, the words of their recordings, the pictures they had asked about and the conversation itself were still there.
//
// So every place that holds something about a person is a holder here. Each deletes its own AND THEN LOOKS AGAIN, and the
// screen says "gone" only when every one of them came back empty; otherwise it says what is left. A place added later and
// left out of the list would be the same untruth again, so a holder is registered where the thing it empties is made.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CircleAI.Core.Logging;
using Microsoft.Extensions.DependencyInjection;

namespace CircleAI.Assistant;

/// <summary>A place that holds something about the person, and can give all of it up.</summary>
public interface IForgets
{
    /// <summary>What it holds, as a person would say it: "the words of your recordings".</summary>
    string Holds { get; }

    /// <summary>Deletes all of it, then looks again. What is still there, as a person would say it; empty when nothing is.</summary>
    Task<IReadOnlyList<string>> ForgetEverythingAsync(CancellationToken ct = default);
}

/// <summary>An <see cref="IForgets"/> made of a name and a way to do it.</summary>
/// <param name="holds">What it holds, as a person would say it.</param>
/// <param name="forget">Deletes it and looks again; true when nothing is left.</param>
public sealed class Forgets(string holds, Func<CancellationToken, Task<bool>> forget) : IForgets
{
    /// <summary>One that needs no waiting.</summary>
    public Forgets(string holds, Func<bool> forget) : this(holds, _ => Task.FromResult(forget())) { }

    /// <inheritdoc />
    public string Holds => holds;

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> ForgetEverythingAsync(CancellationToken ct = default) =>
        await forget(ct).ConfigureAwait(false) ? [] : [holds];
}

/// <summary>"Forget me": every place emptied, and the names of those that could not be.</summary>
public sealed class ForgetMe(IEnumerable<IForgets> holders)
{
    private readonly IReadOnlyList<IForgets> _holders = [.. holders];

    /// <summary>Every place that is emptied, in order, as a person would say what it holds.</summary>
    public IReadOnlyList<string> Places => [.. _holders.Select(h => h.Holds)];

    /// <summary>Empties every place. What is still held somewhere, or nothing.</summary>
    /// <remarks>
    /// ONE THAT FAILS STOPS NO OTHER. Somebody who asks to be forgotten is better served by seven places emptied and one
    /// named than by a fault in the first that leaves all eight.
    /// </remarks>
    public async Task<IReadOnlyList<string>> EverythingAsync(CancellationToken ct = default)
    {
        var left = new List<string>();
        foreach (var holder in _holders)
        {
            try { left.AddRange(await holder.ForgetEverythingAsync(ct).ConfigureAwait(false)); }
            catch (Exception ex)
            {
                CircleLog.Info("Forget", $"{holder.Holds}: could not be deleted ({ex.GetType().Name})");
                left.Add(holder.Holds);
            }
        }
        return [.. left.Distinct(StringComparer.Ordinal)];
    }

    /// <summary>What the person is told once it is done.</summary>
    public static string Say(IReadOnlyList<string> left)
    {
        ArgumentNullException.ThrowIfNull(left);
        return left.Count == 0
            ? "Everything it knew about you is gone from this phone. Your settings are as they were."
            : $"I couldn't delete {And(left)}. Everything else is gone. Please try again.";
    }

    private static string And(IReadOnlyList<string> names) => names.Count == 1
        ? names[0]
        : string.Join(", ", names.Take(names.Count - 1)) + " and " + names[^1];
}

/// <summary>Deleting files that hold a person's words, and looking again.</summary>
public static class Erase
{
    /// <summary>
    /// Deletes the files in <paramref name="folder"/> and in the folders under it - those whose name <paramref name="which"/>
    /// picks, or all of them. True when none of them is left.
    /// </summary>
    public static bool Files(string folder, Func<string, bool>? which = null)
    {
        List<string> Held() => !Directory.Exists(folder)
            ? []
            : [.. Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Where(f => which is null || which(Path.GetFileName(f)))];

        foreach (var file in Held()) Delete(file);
        return Held().Count == 0;
    }

    /// <summary>Deletes a file, with the journals SQLite keeps beside a database. True when none of them is left.</summary>
    public static bool File(string path)
    {
        string[] beside = [path, path + "-wal", path + "-shm", path + "-journal"];
        foreach (var file in beside) Delete(file);
        return !beside.Any(System.IO.File.Exists);
    }

    private static void Delete(string file)
    {
        // Looked for again by the caller, so a file that will not go is reported there and not thrown here.
        try { System.IO.File.Delete(file); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

/// <summary>Putting "Forget me" together from whatever the head has.</summary>
public static class ForgetMeServices
{
    /// <summary>
    /// Adds <see cref="ForgetMe"/>: the profile, which every head has, and every <see cref="IForgets"/> the head registered.
    /// </summary>
    public static IServiceCollection AddForgetMe(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        return services.AddSingleton(sp => new ForgetMe(
            sp.GetServices<IForgets>().Append(ProfileOf(sp.GetRequiredService<IProfile>()))));
    }

    // The profile says nothing when it is deleted, so it is read again: no fact with a value, and no list with an entry.
    private static Forgets ProfileOf(IProfile profile) => new("your profile and your CV", async ct =>
    {
        await profile.ForgetAsync(ct).ConfigureAwait(false);
        var now = await profile.LoadAsync(ct).ConfigureAwait(false);
        return now.Facts.All(f => string.IsNullOrWhiteSpace(f.Value)) && now.Sections.All(s => s.Entries.Count == 0);
    });
}
