// ForgetMeTests.cs
//
// "Delete everything it knows about you" deletes everything it knows about you.
//
// THE BUTTON DELETED THE PROFILE AND SAID EVERYTHING WAS GONE, from 3.9.1 to 3.9.3 (found on 2026-12-16 by reading it). So
// these do not ask a store whether it is empty and believe it: they put a name and a number in, forget, and then look for
// those words in every byte of every file that is left. The person and the number are made up.

using System.Text;
using CircleAI.Assistant;
using CircleAI.Assistant.Requests;
using CircleAI.Assistant.Voice;
using CircleAI.Embeddings.Local;
using CircleAI.Linking;
using CircleAI.Memory;
using CircleAI.Search;
using CircleAI.Voice;
using Xunit;

namespace CircleAI.Tests;

public sealed class ForgetMeTests : IDisposable
{
    private const string Name = "Thandi";
    private const string Number = "0820001234";

    private readonly string _root = Directory.CreateTempSubdirectory("forget-me-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    // ---- each place ----

    [Fact]
    public async Task What_the_assistant_was_told_is_gone_from_its_memory_and_from_every_file()
    {
        var folder = Path.Combine(_root, "memory");
        using var memory = new MemoryService(folder, "a-phone");
        await memory.LearnAsync($"My name is {Name}.");
        await memory.LearnAsync($"My phone number is {Number}.");
        Assert.True(await memory.CountAsync() > 0, "setup: nothing was learned");
        Assert.True(Holds(folder, Name), "setup: the name is in no file");

        Assert.True(await memory.ForgetEverythingAsync());
        Assert.Equal(0, await memory.CountAsync());
        Assert.Empty((await memory.RecallAsync(new Situation(Text: "What is my name?"))).Atoms);
        AssertNowhere(folder);

        // It is open and empty, not closed: the next thing said is remembered.
        await memory.LearnAsync("My name is Sipho.");
        Assert.True(await memory.CountAsync() > 0);
        AssertNowhere(folder);
    }

    [Fact]
    public async Task A_memory_opened_again_after_it_forgot_is_empty()
    {
        var folder = Path.Combine(_root, "memory");
        using (var memory = new MemoryService(folder, "a-phone"))
        {
            await memory.LearnAsync($"My name is {Name}.");
            Assert.True(await memory.ForgetEverythingAsync());
        }
        using var again = new MemoryService(folder, "a-phone");
        Assert.Equal(0, await again.CountAsync());
    }

    [Fact]
    public void Every_question_is_gone_from_the_queue_and_from_its_file()
    {
        var path = Path.Combine(_root, "asks", "asks.db");
        using var asks = new SqliteAskStore(path);
        for (var i = 0; i < 8; i++)
            asks.Insert(AskRecord.Accept($"a{i}", new AskSubmission("app:1", null, "", AskLane.Foreground, $"I am {Name}, {Number}, question {i}"), DateTimeOffset.UtcNow));
        Assert.True(Holds(Path.GetDirectoryName(path)!, Name), "setup: the name is in no file");

        Assert.True(asks.ForgetEverything());
        Assert.Empty(asks.List(null, 100));
        AssertNowhere(Path.GetDirectoryName(path)!);

        // And it still takes questions.
        asks.Insert(AskRecord.Accept("next", new AskSubmission("app:1", null, "", AskLane.Foreground, "What time is it?"), DateTimeOffset.UtcNow));
        Assert.Single(asks.List(null, 100));
    }

    [Fact]
    public async Task The_words_of_the_recordings_and_the_index_of_them_are_gone_and_are_not_written_back()
    {
        var folder = Path.Combine(_root, "Transcripts");
        var store = new FileTranscriptStore(folder);
        await store.KeepAsync("Recording", new Transcript($"{Name} will call on {Number}.", []));
        File.WriteAllText(Path.Combine(folder, "half.json.writing"), $"{{ \"Text\": \"{Name}");
        var index = new MeaningIndex(new Letters(), Path.Combine(folder, "meaning.celq"));
        await index.IndexAsync([("one", $"{Name} will call on {Number}.")]);
        Assert.NotEmpty(await index.SearchAsync(Name, 5));

        Assert.True(await index.ForgetEverythingAsync() & store.ForgetEverything());
        Assert.Empty(await store.AllAsync());
        Assert.Empty(await index.SearchAsync(Name, 5));
        AssertNowhere(folder);

        // What the index held in memory went as well: the next line it is given is all it knows.
        await index.IndexAsync([("two", "The taxi leaves at nine.")]);
        Assert.Equal(["two"], await index.SearchAsync(Name, 5));
        AssertNowhere(folder);
    }

    [Fact]
    public void Every_picture_held_for_a_question_is_gone()
    {
        var folder = Path.Combine(_root, "pictures");
        var pictures = new LinkImageStore(folder);
        pictures.Hold(Encoding.UTF8.GetBytes($"a photo of {Name}'s ID"), "app:1", "r1");
        Assert.True(pictures.ForgetEverything());
        Assert.Null(pictures.For("app:1", "r1"));
        AssertNowhere(folder);
    }

    [Fact]
    public void The_chat_and_the_draft_beside_it_are_cleared_and_the_page_is_told()
    {
        var thread = new ChatThread { DraftText = $"Dear {Name}", DraftOf = "a letter", Busy = true, Drafting = true };
        thread.Turns.Add(new Utterance(true, $"I am {Name}"));
        var told = 0;
        thread.Changed += () => told++;

        thread.Clear();
        Assert.Empty(thread.Turns);
        Assert.Equal((string.Empty, string.Empty, false, false), (thread.DraftText, thread.DraftOf, thread.Busy, thread.Drafting));
        Assert.Equal(1, told);
    }

    // ---- all of them together ----

    [Fact]
    public async Task One_that_fails_stops_no_other_and_is_named()
    {
        var emptied = new List<string>();
        var everything = new ForgetMe(
        [
            new Forgets("what you have told the assistant", () => { emptied.Add("memory"); return true; }),
            new Forgets("the words of your recordings", () => throw new IOException("in use")),
            new Forgets("the pictures you have asked about", () => { emptied.Add("pictures"); return false; }),
            new Forgets("the chat on the screen", () => { emptied.Add("chat"); return true; }),
        ]);

        var left = await everything.EverythingAsync();
        Assert.Equal(["memory", "pictures", "chat"], emptied);
        Assert.Equal(["the words of your recordings", "the pictures you have asked about"], left);
        Assert.Equal("I couldn't delete the words of your recordings and the pictures you have asked about. Everything else is gone. Please try again.", ForgetMe.Say(left));
        Assert.Equal("Everything it knew about you is gone from this phone. Your settings are as they were.", ForgetMe.Say([]));
    }

    // ---- who may ask the service for it ----

    [Fact]
    public void Only_the_persons_own_app_past_the_device_lock_may_have_the_service_forget()
    {
        Assert.Equal(LinkScope.Memory, LinkVerbs.DeclaredScope(LinkVerb.Forget));
        Assert.True(LinkVerbs.FirstPartyOnly(LinkVerb.Forget));
        Assert.True(LinkVerbs.IsEgress(LinkVerb.Forget));
        Assert.Equal(Enum.GetValues<LinkVerb>().Max(), LinkVerb.Forget);   // appended: an older side keeps the verbs it knows

        var asked = LinkVerbCodec.TryDecodeRequest(LinkVerbCodec.Encode(new LinkVerbRequest(LinkVerb.Forget)));
        Assert.Equal(LinkVerb.Forget, asked!.Verb);
    }

    // THE LIST IS THE PROMISE. Read from the source, because the service is an Android head no test leg runs: each place this
    // process keeps a person's words is on it, and one taken off is a button that says something untrue again.
    [Fact]
    public void The_service_empties_every_place_it_keeps_a_persons_words()
    {
        var service = File.ReadAllText(Path.Combine(Repo(), "src", "CircleAIService", "ServiceApplication.cs"));
        foreach (var place in new[]
        {
            "memory.ForgetEverythingAsync(ct)", "coordinator.ForgetEverything()", "deepCoordinator.ForgetEverything()",
            "Images?.ForgetEverything()", "CircleNeuronLinkService.ForgetRecordings()", "PersonalSpeech.ForgetEverything",
            "supervisor.ReleaseAsync(ct)", "deepSupervisor.ReleaseAsync(ct)",
        })
            Assert.Contains(place, service, StringComparison.Ordinal);
        Assert.Contains("CircleNeuronLinkService.Forgetting = ", service, StringComparison.Ordinal);
    }

    // ---- looking again ----

    private static bool Holds(string folder, string word)
    {
        byte[][] ways = [Encoding.UTF8.GetBytes(word), Encoding.Unicode.GetBytes(word)];
        foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            if (ways.Any(w => copy.GetBuffer().AsSpan(0, (int)copy.Length).IndexOf(w) >= 0)) return true;
        }
        return false;
    }

    private static void AssertNowhere(string folder)
    {
        if (!Directory.Exists(folder)) return;
        foreach (var word in new[] { Name, Number })
            Assert.False(Holds(folder, word), $"\"{word}\" is still in a file under {Path.GetFileName(folder)}");
    }

    private static string Repo()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "CircleAI.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("the repository was not found above the tests");
    }

    // A vector that says which letters a text has: enough to find a line by.
    private sealed class Letters : IEmbeddingEncoder
    {
        public int Dimension => 64;

        public ValueTask<float[]> EncodeAsync(string text, CancellationToken ct = default)
        {
            var v = new float[64];
            Array.Fill(v, 0.01f);          // every coordinate a little, as a real model's are
            foreach (var c in text.ToLowerInvariant().Where(char.IsAsciiLetterLower)) v[c - 'a']++;
            var norm = MathF.Sqrt(v.Sum(x => x * x));
            return new(v.Select(x => x / norm).ToArray());
        }
    }
}
