// ToolJournal.cs
//
// WHAT AN ASK'S TOOLS HAVE DONE, WRITTEN DOWN BEFORE AND AFTER THEY DO IT (2026-12-12).
//
// A question safe to ask again is asked again when its process dies: Android ends the inference
// process for memory, the service puts the ask back in line, and the brain answers it from the
// start. That is right for the words and wrong for the tools - a tool the first try ran, it ran
// again, and a tool that changes the world changed it twice. So each call is written down against
// the ask before it runs and again with its result. The same ask run again finds what was done:
// a call that finished gives its result back without running; a call that started and never
// finished may have happened, and is not run again - the model is told so, and says so.
//
// ON THE APP'S OWN CACHE, which both of its processes share, beside the brain's primed starts.
// A day old, it is gone: an ask is answered or ended long before.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using CircleAI.Tools;

namespace CircleAI.Hosting;

/// <summary>The tools one ask has run, kept on disk so the ask run again never runs one twice.</summary>
internal sealed class ToolJournal
{
    private static readonly TimeSpan KeptFor = TimeSpan.FromDays(1);
    private readonly string _file;
    private readonly object _gate = new();

    private ToolJournal(string file) => _file = file;

    /// <summary>Where every journal is kept; a setting so a test can keep its own.</summary>
    internal static string Root { get; set; } = Path.Combine(Path.GetTempPath(), "CircleAI", "tools-run");

    /// <summary>The journal of <paramref name="askId"/>; null for a turn that is no ask's.</summary>
    public static ToolJournal? For(string? askId)
    {
        if (string.IsNullOrWhiteSpace(askId)) return null;
        var safe = new string(askId.Where(char.IsLetterOrDigit).Take(64).ToArray());
        if (safe.Length == 0) return null;
        try
        {
            Directory.CreateDirectory(Root);
            Tidy();
        }
        catch { /* a journal that cannot be kept costs the guard, never the turn */ }
        return new ToolJournal(Path.Combine(Root, safe + ".json"));
    }

    /// <summary>One call as the journal knows it: the tool and its arguments, in a fixed order.</summary>
    public static string KeyOf(ToolInvocation call)
    {
        ArgumentNullException.ThrowIfNull(call);
        var arguments = new SortedDictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (name, value) in call.Arguments) arguments[name] = value;
        return call.ToolName + " " + JsonSerializer.Serialize(arguments);
    }

    /// <summary>What the journal holds for a call: done with its result, or started and never finished; null when never seen.</summary>
    public Entry? Find(string key)
    {
        lock (_gate) return Read().FirstOrDefault(e => string.Equals(e.Key, key, StringComparison.Ordinal));
    }

    /// <summary>The call is about to run.</summary>
    public void Started(string key) => Write(new Entry(key, Done: false, Success: false, ResultJson: null, Error: null));

    /// <summary>The call ran, and this is what came back.</summary>
    public void Finished(string key, ToolResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        string? json = null;
        try { json = result.Result is null ? null : JsonSerializer.Serialize(result.Result); }
        catch { json = JsonSerializer.Serialize(result.Result?.ToString()); }
        Write(new Entry(key, Done: true, result.Success, json, result.Error));
    }

    /// <summary>The result a finished call gave, to hand back without running it again.</summary>
    public static ToolResult Replay(string toolName, Entry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (!entry.Done)
            return ToolResult.Failure(toolName,
                "This was already started once for this same question, before the assistant was interrupted, and may already "
                + "have been done. It was not run again. Tell the person it may already be done, and to check before asking again.");
        object? result = null;
        if (entry.ResultJson is { Length: > 0 } json)
        {
            try { result = JsonDocument.Parse(json).RootElement.Clone(); }
            catch { result = json; }
        }
        return entry.Success ? ToolResult.Ok(toolName, result) : ToolResult.Failure(toolName, entry.Error ?? "the tool failed");
    }

    /// <summary>One call in the journal.</summary>
    /// <param name="Key">The call (<see cref="KeyOf"/>).</param>
    /// <param name="Done">It finished; false when it started and was never seen to finish.</param>
    /// <param name="Success">What it reported.</param>
    /// <param name="ResultJson">Its result, as JSON.</param>
    /// <param name="Error">Its error, when it failed.</param>
    internal sealed record Entry(string Key, bool Done, bool Success, string? ResultJson, string? Error);

    private List<Entry> Read()
    {
        try
        {
            return File.Exists(_file)
                ? JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(_file)) ?? new List<Entry>()
                : new List<Entry>();
        }
        catch
        {
            return new List<Entry>();
        }
    }

    // WRITTEN WHOLE, THEN MOVED INTO PLACE: a process killed in the middle leaves the last whole journal, never half of one.
    private void Write(Entry entry)
    {
        lock (_gate)
        {
            try
            {
                var entries = Read();
                entries.RemoveAll(e => string.Equals(e.Key, entry.Key, StringComparison.Ordinal));
                entries.Add(entry);
                var writing = _file + ".writing";
                File.WriteAllText(writing, JsonSerializer.Serialize(entries));
                File.Move(writing, _file, overwrite: true);
            }
            catch { /* a journal that cannot be kept costs the guard, never the turn */ }
        }
    }

    // A day's journals and no more.
    private static void Tidy()
    {
        foreach (var file in Directory.EnumerateFiles(Root))
        {
            try { if (DateTime.UtcNow - File.GetLastWriteTimeUtc(file) > KeptFor) File.Delete(file); }
            catch { /* another process has it; next time */ }
        }
    }
}
