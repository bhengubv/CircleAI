// WebSearchTests.cs
//
// A BOT CHECK IS NOT "NO RESULTS" (StarDust, 2026-12-14). Now and then DuckDuckGo answers its HTML endpoint with its bot check -
// status 202, an anomaly-modal, a challenge-form - and every 2xx was read as a results page: the check parsed to nothing, the tool
// said 'No results found for "lions purr".' and the person heard that the web knew nothing. Both of StarDust's searches that day,
// and 2 of 8 from a PC, at random. The pages here are made up and carry only what tells them apart.

using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using CircleAI.Assistant;
using Xunit;

namespace CircleAI.Tests;

public sealed class WebSearchTests
{
    private const string BotCheck =
        "<html><body><div id=\"anomaly-modal\" class=\"anomaly-modal__modal\"><div class=\"anomaly-modal__title\">A check</div>" +
        "<form id=\"challenge-form\" action=\"//duckduckgo.com/anomaly.js?sv=html\" method=\"POST\"></form></div></body></html>";

    private const string Results =
        "<html><body>" +
        "<a rel=\"nofollow\" class=\"result__a\" href=\"https://example.org/one\">Do lions purr?</a>" +
        "<a class=\"result__snippet\" href=\"https://example.org/one\">Lions do not purr the way cats do.</a>" +
        "</body></html>";

    private const string NoResults = "<html><body><div class=\"no-results\">Nothing here.</div></body></html>";

    // The pages, handed out in order, and how many were asked for.
    private sealed class Pages((HttpStatusCode Status, string Html)[] pages)
    {
        public int Fetched { get; private set; }

        public Task<(HttpStatusCode Status, string Html)> Fetch(string url, CancellationToken ct)
            => Task.FromResult(pages[Math.Min(Fetched++, pages.Length - 1)]);
    }

    private static Task<string> Search(Pages pages)
        => WebSearch.SearchAsync("lions purr", pages.Fetch, TimeSpan.Zero, CancellationToken.None);

    [Fact]
    public async Task A_bot_check_is_asked_again_and_the_results_after_it_are_given()
    {
        var pages = new Pages([(HttpStatusCode.Accepted, BotCheck), (HttpStatusCode.OK, Results)]);
        var text = await Search(pages);
        Assert.StartsWith("Web results for \"lions purr\":", text);
        Assert.Contains("Do lions purr? — Lions do not purr the way cats do.", text);
        Assert.Equal(2, pages.Fetched);
    }

    [Fact]
    public async Task Two_bot_checks_are_said_for_what_they_are_and_never_as_no_results()
    {
        // STARDUST'S TWO SEARCHES: 'No results found for "lions purr".', 34 characters, both times.
        var pages = new Pages([(HttpStatusCode.Accepted, BotCheck), (HttpStatusCode.Accepted, BotCheck)]);
        var text = await Search(pages);
        Assert.Equal(WebSearch.BotCheckTwice, text);
        Assert.DoesNotContain("No results found", text);
        Assert.Equal(2, pages.Fetched);
    }

    [Fact]
    public async Task A_bot_check_sent_as_200_is_still_a_bot_check()
    {
        var pages = new Pages([(HttpStatusCode.OK, BotCheck), (HttpStatusCode.OK, Results)]);
        var text = await Search(pages);
        Assert.StartsWith("Web results for \"lions purr\":", text);
        Assert.Equal(2, pages.Fetched);
    }

    [Fact]
    public async Task A_202_with_nothing_recognisable_on_it_is_still_a_bot_check()
    {
        var pages = new Pages([(HttpStatusCode.Accepted, string.Empty), (HttpStatusCode.OK, Results)]);
        var text = await Search(pages);
        Assert.StartsWith("Web results for \"lions purr\":", text);
        Assert.Equal(2, pages.Fetched);
    }

    [Fact]
    public async Task An_empty_results_page_is_no_results_and_is_asked_once()
    {
        var pages = new Pages([(HttpStatusCode.OK, NoResults)]);
        var text = await Search(pages);
        Assert.Equal("No results found for \"lions purr\".", text);
        Assert.Equal(1, pages.Fetched);
    }

    [Fact]
    public async Task Results_on_the_first_page_are_given_at_once()
    {
        var pages = new Pages([(HttpStatusCode.OK, Results)]);
        var text = await Search(pages);
        Assert.StartsWith("Web results for \"lions purr\":", text);
        Assert.Equal(1, pages.Fetched);
    }

    [Fact]
    public async Task A_page_with_results_on_it_is_results_whatever_its_status()
    {
        var pages = new Pages([(HttpStatusCode.Accepted, Results)]);
        var text = await Search(pages);
        Assert.StartsWith("Web results for \"lions purr\":", text);
        Assert.Equal(1, pages.Fetched);
    }

    [Fact]
    public async Task An_error_status_is_reported_as_it_came_and_is_asked_once()
    {
        var pages = new Pages([(HttpStatusCode.ServiceUnavailable, string.Empty)]);
        var text = await Search(pages);
        Assert.Equal("The search service answered 503. Try again shortly.", text);
        Assert.Equal(1, pages.Fetched);
    }

    // ── what came back, in the device's log ────────────────────────────────
    //
    // STARDUST, 2026-12-15: a search came back empty and the answer began "I was unable to retrieve the search results"; the
    // only line was "tool ran: web_search (ok)", whatever the reply had been. Each search now says what kind of reply it got,
    // and never what was asked or found: the log stays on the device, and the query is the person's.

    // The web search's lines, as the log has them; other tests may write theirs meanwhile, so only these are kept.
    private sealed class SearchLines : CircleAI.Core.Logging.ICircleLogSink
    {
        public readonly System.Collections.Generic.List<string> Said = [];

        public void Write(in CircleAI.Core.Logging.CircleLogLine line)
        {
            if (line.Area == "Tools" && line.Message.StartsWith("web search: ", StringComparison.Ordinal)) lock (Said) Said.Add(line.Message);
        }
    }

    // A query no other test asks, so a line that carries it can only be this one's.
    private static readonly string Asked = "zebra crossings " + Guid.NewGuid().ToString("N")[..8];

    private static async Task<string> Logged(Func<string, CancellationToken, Task<(HttpStatusCode Status, string Html)>> fetch, string kind)
    {
        var lines = new SearchLines();
        using (CircleAI.Core.Logging.CircleLog.AddSink(lines))
            await WebSearch.SearchAsync(Asked, fetch, TimeSpan.Zero, CancellationToken.None);
        lock (lines.Said)
        {
            Assert.DoesNotContain(lines.Said, s => s.Contains("zebra", StringComparison.OrdinalIgnoreCase) || s.Contains("Lions do not purr", StringComparison.Ordinal));
            return Assert.Single(lines.Said, s => s.Contains(kind, StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData("results", "1 result, ", "(status 200)")]
    [InlineData("check-results", "1 result, ", "after a bot check and a second ask (status 202, then 200)")]
    [InlineData("check-check", "showed its bot check twice", "(status 202, then 202)")]
    [InlineData("none", "no result blocks on a page of 69 characters", "(status 200)")]
    [InlineData("error", "answered with an error", "(status 503)")]
    public async Task Each_search_says_what_kind_of_reply_came_back_and_never_what_was_asked_or_found(string replies, string kind, string statuses)
    {
        var pages = new Pages(replies switch
        {
            "results" => [(HttpStatusCode.OK, Results)],
            "check-results" => [(HttpStatusCode.Accepted, BotCheck), (HttpStatusCode.OK, Results)],
            "check-check" => [(HttpStatusCode.Accepted, BotCheck), (HttpStatusCode.Accepted, BotCheck)],
            "none" => [(HttpStatusCode.OK, NoResults)],
            _ => [(HttpStatusCode.ServiceUnavailable, string.Empty)],
        });
        var line = await Logged(pages.Fetch, kind);
        Assert.Contains(statuses, line, StringComparison.Ordinal);
        Assert.Matches(@", in \d+ ms$", line);
    }

    [Fact]
    public async Task A_search_that_reaches_nothing_says_why_in_the_log()
    {
        // No connection: what kind of failure, not its message, which can carry the address and so the query.
        var line = await Logged((_, _) => throw new System.Net.Http.HttpRequestException(System.Net.Http.HttpRequestError.NameResolutionError, "No such host is known."),
            "could not reach the search service");
        Assert.Contains("NameResolutionError", line, StringComparison.Ordinal);

        // No answer in time: our own limit, not the turn being stopped.
        await Logged((_, _) => throw new OperationCanceledException(), "no answer within 10 s");

        // Anything else, by its kind.
        Assert.Contains("InvalidOperationException", await Logged((_, _) => throw new InvalidOperationException("odd"), "failed"), StringComparison.Ordinal);
    }
}
