// TheServiceIsFoundAndFetchedTests.cs
//
// A PHONE WITH THE APP AND NOT THE SERVICE. AngelDust on 2026-12-17: the app said its brain was missing and that another
// phone could send it. Our release page had the installer all along.
//
// Held here, against a page made of a dictionary: the list of checksums names the right installer for the phone, and
// nothing else; what comes down is the file it lists or is not kept; a line that drops costs only what was not yet down; and
// one errand is one errand however many screens ask for it.

using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using CircleAI.Assistant;
using CircleAI.Linking;
using Xunit;

namespace CircleAI.Tests;

public sealed class TheServiceIsFoundAndFetchedTests : IDisposable
{
    private const string Wide = "CircleAIService-3.9.4-vc64.apk";
    private const string Small = "CircleAIService-3.9.4-vc64-32bit.apk";

    private readonly string _folder = Directory.CreateTempSubdirectory("circleai-arrival-").FullName;
    private readonly Page _page = new();

    public TheServiceIsFoundAndFetchedTests()
    {
        var bytes = new byte[300_000];
        new Random(4).NextBytes(bytes);
        _page.Files[Wide] = bytes;
        _page.Files[Small] = [.. Enumerable.Reverse(bytes)];
        _page.Files["CircleAI-3.9.4-vc64.apk"] = [1, 2, 3];
        _page.Files["CircleAIService-Windows-3.9.4-win-x64.exe"] = [4, 5, 6];
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private ServiceRelease Release() => new(new HttpClient(_page), (_, ct) => Task.CompletedTask.WaitAsync(ct));

    private string[] Kept() => [.. Directory.EnumerateFiles(_folder).Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal)];

    // ---- finding it ----

    [Theory]
    [InlineData(true, Wide)]
    [InlineData(false, Small)]
    public async Task The_release_lists_the_installer_for_each_kind_of_phone_and_the_page_says_its_size(bool sixtyFourBit, string name)
    {
        var found = await Release().FindAsync(sixtyFourBit);
        Assert.NotNull(found);
        Assert.Equal(("3.9.4", name, 300_000L), (found!.Version, found.FileName, found.Bytes));
        Assert.Equal(Convert.ToHexString(SHA256.HashData(_page.Files[name])), found.Sha256, ignoreCase: true);
        Assert.Equal("https://github.com/bhengubv/CircleAI/releases/latest/download/" + name, found.Url.AbsoluteUri);
        Assert.Equal(["SHA256SUMS", "HEAD " + name], _page.Asked);   // one list and one question: no account, no API
    }

    [Fact]
    public void The_real_list_of_3_9_3_gives_each_phone_its_own()
    {
        // As https://github.com/bhengubv/CircleAI/releases/download/v3.9.3/SHA256SUMS has it, to the letter.
        const string list = """
            e18fb1a3ceb1741b696815a2724715a6f34d578ba69708f6e6364e04707b4b4f  CircleAI-3.9.3-vc63-32bit.apk
            76faece1962e34555c1cf80686ecaf5db8245081e4f343b88bb1eb9492029f34  CircleAI-3.9.3-vc63.apk
            b0b620de66a86a80607f93b2f8c950568911d041ea0c9296b86082d52d6ef310  CircleAIService-3.9.3-vc63-32bit.apk
            2813b96adae3ad303443dce9843f4e009b2d8720eb7e363bd3252359b3aadcd6  CircleAIService-3.9.3-vc63.apk
            34b09085e0585a71415a2967c1f74401447d92a6867413afbea0f75693519d17  CircleAIService-Windows-3.9.3-win-x64.exe
            f03e02619d0bbe1a57c085774aba324d2889585766259782ff7916deaa6f19f0  CircleAIService-Windows-3.9.3-win-x86.exe
            c61660f4dd537bf71eabad31d778c60ea6cfb86c0a81cc34b15c4ade00379fde  CircleAI.3.9.3.nupkg
            a97a9ede52c569a0d0c79db92bc8e2b6d0a2584fe0eec8773b49c9c771b74891  CircleAI.3.9.3.snupkg
            """;
        Assert.Equal(("3.9.3", "CircleAIService-3.9.3-vc63.apk", "2813b96adae3ad303443dce9843f4e009b2d8720eb7e363bd3252359b3aadcd6"),
            ServiceRelease.Read(list, sixtyFourBit: true) is { } wide ? (wide.Version, wide.FileName, wide.Sha256) : default);
        Assert.Equal("CircleAIService-3.9.3-vc63-32bit.apk", ServiceRelease.Read(list.Replace("\n", "\r\n"), sixtyFourBit: false)?.FileName);
    }

    [Fact]
    public void Our_release_script_names_the_installers_as_the_app_looks_for_them_and_writes_the_list_it_reads()
    {
        // SOURCE-LEVEL. A name changed there would leave every phone without the service with nothing to find, and no build
        // would say so.
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "CircleAI.sln"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        var script = File.ReadAllText(Path.Combine(dir!, "scripts", "cut-release-artefacts.ps1"));
        Assert.Contains("'com.bhengubv.circleai.service' 'CircleAIService' -Password", script);
        Assert.Contains("'com.bhengubv.circleai.service' 'CircleAIService' -Bits32", script);
        Assert.Contains("\"$AssetStem-$version-vc$svcCode$suffix.apk\"", script);
        Assert.Contains("$suffix = '-32bit'", script);
        Assert.Contains("Join-Path $OutDir 'SHA256SUMS'", script);
    }

    [Theory]
    [InlineData("")]
    [InlineData("<html>Not found</html>")]
    [InlineData("2813b96adae3  CircleAIService-3.9.3-vc63.apk")]                                                             // not a checksum
    [InlineData("2813b96adae3ad303443dce9843f4e009b2d8720eb7e363bd3252359b3aadcd6  ../CircleAIService-3.9.3-vc63.apk")]       // not a name of ours
    [InlineData("2813b96adae3ad303443dce9843f4e009b2d8720eb7e363bd3252359b3aadcd6  CircleAIService-3.9.3-vc63.apk.exe")]
    public void A_list_without_one_finds_nothing(string list) => Assert.Null(ServiceRelease.Read(list, sixtyFourBit: true));

    [Fact]
    public async Task A_page_that_cannot_be_reached_finds_nothing_and_one_that_will_not_say_the_size_still_finds_it()
    {
        _page.Down = true;
        Assert.Null(await Release().FindAsync(true));
        _page.Down = false;
        _page.NoHeads = true;
        Assert.Equal((Wide, 0L), await Release().FindAsync(true) is { } found ? (found.FileName, found.Bytes) : default);
    }

    // ---- bringing it down ----

    [Fact]
    public async Task It_comes_down_whole_says_how_far_it_has_got_and_is_not_fetched_twice()
    {
        var release = Release();
        var installer = (await release.FindAsync(true))!;
        var told = new List<double>();
        var file = await release.FetchAsync(installer, _folder, new Told(told));
        Assert.Equal(_page.Files[Wide], File.ReadAllBytes(file));
        Assert.Equal([Wide], Kept());
        Assert.Equal(1, told[^1]);

        _page.Asked.Clear();
        Assert.Equal(file, await release.FetchAsync(installer, _folder));
        Assert.Empty(_page.Asked);
    }

    [Fact]
    public async Task A_line_that_drops_again_and_again_costs_only_what_was_not_yet_down()
    {
        // Every answer ends after 40,000 bytes: eight tries for 300,000, each from where the last one stopped.
        _page.DropAfter = 40_000;
        var release = Release();
        var file = await release.FetchAsync((await release.FindAsync(true))!, _folder);
        Assert.Equal(_page.Files[Wide], File.ReadAllBytes(file));
        Assert.Equal([0, 40_000, 80_000, 120_000, 160_000, 200_000, 240_000, 280_000], _page.From);
    }

    [Fact]
    public async Task A_line_that_stays_down_is_given_up_on_and_what_came_down_is_kept_for_the_next_try()
    {
        var release = Release();
        var installer = (await release.FindAsync(true))!;
        _page.DropAfter = 100_000;
        _page.DownAfter = 1;
        await Assert.ThrowsAsync<HttpRequestException>(() => release.FetchAsync(installer, _folder));
        Assert.Equal([Wide + ".part"], Kept());

        _page.DropAfter = null;
        _page.DownAfter = null;
        _page.From.Clear();
        await release.FetchAsync(installer, _folder);
        Assert.Equal([100_000], _page.From);
    }

    [Fact]
    public async Task What_is_not_the_file_the_release_lists_is_not_kept()
    {
        var release = Release();
        var installer = (await release.FindAsync(true))!;
        _page.Files[Wide] = [.. _page.Files[Wide].Select(b => (byte)(b ^ 1))];
        await Assert.ThrowsAsync<InvalidDataException>(() => release.FetchAsync(installer, _folder));
        Assert.Empty(Kept());
    }

    [Fact]
    public async Task Half_of_an_older_version_goes_and_so_does_a_part_longer_than_the_file()
    {
        File.WriteAllBytes(Path.Combine(_folder, "CircleAIService-3.9.3-vc63.apk.part"), new byte[50]);
        File.WriteAllBytes(Path.Combine(_folder, Wide + ".part"), new byte[300_001]);
        var release = Release();
        await release.FetchAsync((await release.FindAsync(true))!, _folder);
        Assert.Equal([Wide], Kept());
    }

    // ---- one errand ----

    private ServiceArrival Arrival(Func<string, InstallStep>? open = null, long? room = null) =>
        new(Release(), _folder, open ?? (_ => InstallStep.AskingThePhone), _ => room);

    [Fact]
    public async Task It_is_offered_with_its_size_fetched_and_handed_to_the_phone()
    {
        string? handed = null;
        var arrival = Arrival(file => { handed = file; return InstallStep.AskingThePhone; });
        Assert.Equal(InstallStep.NotReached, await arrival.RunAsync());   // nothing found yet, nothing to fetch

        Assert.Equal(new ServiceOffer("3.9.4", 300_000), await arrival.FindAsync(sixtyFourBit: true));
        Assert.Equal(InstallStep.AskingThePhone, await arrival.RunAsync());
        Assert.Equal(Path.Combine(_folder, Wide), handed);
        Assert.False(arrival.Running);

        // Android's question was put aside. Asked again, the same file is handed over, and nothing is fetched.
        _page.Asked.Clear();
        Assert.Equal(InstallStep.AskingThePhone, await arrival.RunAsync());
        Assert.Empty(_page.Asked);
    }

    [Fact]
    public async Task A_second_screen_joins_the_fetch_that_is_under_way_and_one_that_leaves_does_not_end_it()
    {
        _page.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handed = 0;
        var arrival = Arrival(_ => { Interlocked.Increment(ref handed); return InstallStep.AskingThePhone; });
        await arrival.FindAsync(true);

        using var left = new CancellationTokenSource();
        var first = arrival.RunAsync(ct: left.Token);
        Assert.True(arrival.Running);
        var second = arrival.RunAsync();
        left.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.True(arrival.Running);

        _page.Hold.SetResult();
        Assert.Equal(InstallStep.AskingThePhone, await second.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal(1, handed);
        Assert.Single(_page.Asked, a => a == Wide);
    }

    [Fact]
    public async Task Stopped_it_is_stopped_and_the_next_press_starts_it_again()
    {
        _page.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrival = Arrival();
        await arrival.FindAsync(true);
        var run = arrival.RunAsync();
        arrival.Stop();
        Assert.Equal(InstallStep.Stopped, await run.WaitAsync(TimeSpan.FromSeconds(30)));

        _page.Hold = null;
        Assert.Equal(InstallStep.AskingThePhone, await arrival.RunAsync());
    }

    [Fact]
    public async Task An_installer_that_is_not_ours_is_deleted_and_a_full_phone_is_told_before_anything_comes_down()
    {
        var stranger = Arrival(_ => InstallStep.NotOurs);
        await stranger.FindAsync(true);
        Assert.Equal(InstallStep.NotOurs, await stranger.RunAsync());
        Assert.Empty(Kept());

        var full = Arrival(room: 599_999);   // the installer and the app unpacked from it are 600,000
        await full.FindAsync(true);
        _page.Asked.Clear();
        Assert.Equal(InstallStep.NoRoom, await full.RunAsync());
        Assert.Empty(_page.Asked);
    }

    [Fact]
    public async Task What_was_found_is_still_offered_when_the_signal_goes()
    {
        var arrival = Arrival();
        await arrival.FindAsync(true);
        _page.Down = true;
        Assert.Equal(new ServiceOffer("3.9.4", 300_000), await arrival.FindAsync(true));
        Assert.Equal(InstallStep.NotReached, await arrival.RunAsync());
    }

    [Fact]
    public void Androids_installer_opens_over_the_screen_it_was_asked_from_and_the_app_comes_back_when_it_is_done()
    {
        // SOURCE-LEVEL: both are Android's. "After Service installs it doesnt navigate back to Circle AI app" (the owner,
        // 2026-12-17): started in a task of its own, the installer left the person on a settings page.
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "CircleAI.sln"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        var pairing = File.ReadAllText(Path.Combine(dir!, "src", "CircleAI", "Client", "ServicePairing.cs"));
        Assert.Contains("if (context is not Activity) intent.AddFlags(ActivityFlags.NewTask);", pairing);
        Assert.Contains("ActivityFlags.ClearTop | ActivityFlags.SingleTop", pairing);
        var head = File.ReadAllText(Path.Combine(dir!, "samples", "CircleAI.Samples.Hybrid", "CircleAI.Samples.App", "Services", "ServiceAppPairing.cs"));
        Assert.Contains("var screen = Platform.CurrentActivity;", head);
        Assert.Contains("ServicePairing.ComeBackAsync(screen,", head);
    }

    // ---- the words ----

    [Fact]
    public void The_offer_says_what_it_is_called_and_how_big_it_is_before_anybody_says_yes()
    {
        Assert.Equal("It is ready to download: Circle AI Service, 77 MB. Android will ask you before it is added.", AssistantPairingCopy.Offer(76_926_696));
        Assert.DoesNotContain("MB", AssistantPairingCopy.Offer(0));
        Assert.Equal("Downloading: 99%", AssistantPairingCopy.Fetching(0.999));
        Assert.Contains("154 MB", AssistantPairingCopy.NoRoom(76_926_696));
    }

    private sealed class Told(List<double> told) : IProgress<double>
    {
        public void Report(double value) { lock (told) told.Add(value); }
    }

    // The release page: its files by name, the list of their checksums, answers that stop part-way and a line that goes down.
    private sealed class Page : HttpMessageHandler
    {
        public Dictionary<string, byte[]> Files { get; } = [];
        public List<string> Asked { get; } = [];
        public List<long> From { get; } = [];
        public bool Down { get; set; }
        public bool NoHeads { get; set; }
        public int? DropAfter { get; set; }
        public int? DownAfter { get; set; }
        public TaskCompletionSource? Hold { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Down) throw new HttpRequestException("no such host");
            var name = request.RequestUri!.Segments[^1];
            if (name == "SHA256SUMS")
            {
                Asked.Add(name);
                return new(HttpStatusCode.OK) { Content = new StringContent(string.Join('\n', Files.Select(f => $"{Convert.ToHexString(SHA256.HashData(f.Value)).ToLowerInvariant()}  {f.Key}"))) };
            }
            if (!Files.TryGetValue(name, out var bytes)) return new(HttpStatusCode.NotFound);
            if (request.Method == HttpMethod.Head)
            {
                Asked.Add("HEAD " + name);
                if (NoHeads) return new(HttpStatusCode.MethodNotAllowed);
                var head = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) };
                head.Content.Headers.ContentLength = bytes.Length;
                return head;
            }

            Asked.Add(name);
            if (DownAfter is { } answers && From.Count >= answers) throw new HttpRequestException("the line is down");
            if (Hold is { } hold) await hold.Task.WaitAsync(ct);
            var from = request.Headers.Range?.Ranges.Single().From ?? 0;
            From.Add(from);
            if (from >= bytes.Length) return new(HttpStatusCode.RequestedRangeNotSatisfiable);
            var rest = bytes[(int)from..];
            var answer = new HttpResponseMessage(from > 0 ? HttpStatusCode.PartialContent : HttpStatusCode.OK)
            {
                Content = new StreamContent(DropAfter is { } most && most < rest.Length ? new Dropping(rest, most) : new MemoryStream(rest)),
            };
            answer.Content.Headers.ContentLength = rest.Length;
            answer.Content.Headers.ContentType = new MediaTypeHeaderValue("application/vnd.android.package-archive");
            return answer;
        }
    }

    // A body that stops coming after so many bytes, as a phone's line does.
    private sealed class Dropping(byte[] bytes, int most) : Stream
    {
        private int _at;
        public override int Read(Span<byte> buffer)
        {
            if (_at >= most) throw new IOException("the line dropped");
            var n = Math.Min(buffer.Length, most - _at);
            bytes.AsSpan(_at, n).CopyTo(buffer);
            _at += n;
            return n;
        }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => new(Read(buffer.Span));
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _at; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
