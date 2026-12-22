// WebSearch.cs
//
// The one thing a purely on-device assistant cannot do: know what happened today.
//
// A 454 MB model knows what it was trained on and nothing since. Asked the
// weather, the news, a price, or a date, an honest local model says "I do not
// have internet access" — which is correct, and useless. This closes that gap.
//
// IT BREAKS A PROMISE, DELIBERATELY, AND THE PROMISE HAS TO CHANGE WITH IT. The
// home screen said "nothing sent anywhere". The moment a search runs, the query
// leaves the phone. That claim is now qualified on the screen rather than quietly
// falsified here, because a privacy claim that is subtly untrue is worse than one
// that is honestly narrower.
//
// WHAT LEAVES: the search words, and nothing else. Not the conversation, not the
// memory, not identity, not the rest of the answer. The model decides when to
// search, the query is what it decided to look up, and everything else about the
// turn stays local.
//
// KEYLESS ON PURPOSE. No API key, no account, no per-user registration — the same
// reason the rest of the product works with nothing signed in. That rules out the
// big search APIs and leaves DuckDuckGo's public endpoints, which need nothing.
// The parsing is therefore HTML scraping and will break when they change their
// markup; the failure is reported plainly rather than silently returning nothing,
// so a broken scrape looks like a broken scrape and not like a quiet model.
//
// A BOT CHECK IS NOT "NO RESULTS" (2026-12-14). Now and then DuckDuckGo answers the
// HTML endpoint with its bot check instead of results: status 202, an anomaly-modal
// and a challenge-form. Any 2xx was read as a results page, so the check parsed to
// nothing and went out as 'No results found for "lions purr".' - on StarDust both
// searches that day, and 2 of 8 from a PC, at random. The person was told the web
// knew nothing. Now a check is tried once more after a moment, and a second check
// is said for what it is.
//
// WHAT CAME BACK IS LOGGED, AND WHAT WAS ASKED IS NOT (2026-12-17). On StarDust a
// search came back empty, the answer began "I was unable to retrieve the search
// results", and the only line said "tool ran: web_search (ok)" whatever the reply
// had been. Every search now says in one line what kind of reply it got - how many
// results, an empty page and its size, the bot check, an error status, no answer in
// time, no connection - with the status of each page and the time it took. Never the
// query and never what was found: the line stays in the device's log, and the query
// is the person's.

using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using CircleAI.Core.Logging;
using static System.FormattableString;

namespace CircleAI.Assistant;

/// <summary>Looks things up on the web, keylessly, and reports honestly when it cannot.</summary>
public static class WebSearch
{
    /// <summary>
    /// How long to wait before giving up on the network.
    /// </summary>
    /// <remarks>
    /// Short on purpose. This sits inside a spoken turn that is already slow, and
    /// an answer that never arrives is worse than "I could not reach the internet"
    /// — the person is standing there waiting to be spoken to.
    /// </remarks>
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    /// <summary>Results worth reading aloud. More than this is a monologue.</summary>
    const int MaxResults = 3;

    /// <summary>The longest a result's title or snippet is read, in characters.</summary>
    const int LongestSnippet = 220;

    /// <summary>How long to wait before asking again after a bot check.</summary>
    /// <remarks>
    /// The check comes and goes from one request to the next, so a moment is enough;
    /// longer is time the person spends waiting on a watch that is already slow.
    /// </remarks>
    static readonly TimeSpan BotCheckPause = TimeSpan.FromSeconds(1);

    /// <summary>What the tool says when the search service shows its bot check twice.</summary>
    internal const string BotCheckTwice = "The search service took this search for a robot and showed a check instead of results. Try again in a moment.";

    static readonly HttpClient Http = CreateClient();

    static HttpClient CreateClient()
    {
        var http = new HttpClient(new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        })
        {
            Timeout = Timeout,
        };
        // Identify as an ordinary browser: the HTML endpoint serves a stripped or
        // empty page to clients that do not, and an empty page is indistinguishable
        // from "no results" unless you know to look for this.
        http.DefaultRequestHeaders.TryAddWithoutValidation(
            "User-Agent",
            "Mozilla/5.0 (Linux; Android 10) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120 Mobile Safari/537.36");
        return http;
    }

    /// <summary>
    /// Searches the web and returns a short digest, or a plain reason it could not.
    /// </summary>
    /// <remarks>
    /// Returns TEXT rather than throwing, because the caller is a tool bridge whose
    /// result goes straight to a language model. "Could not reach the internet" is
    /// something the model can relay to the person; an exception is not.
    /// </remarks>
    public static Task<string> SearchAsync(string query, CancellationToken ct = default)
        => SearchAsync(query, FetchAsync, BotCheckPause, ct);

    /// <summary>
    /// <see cref="SearchAsync(string, CancellationToken)"/> with the page fetched by
    /// <paramref name="fetch"/>: the status and the page for a URL. Tests hand it pages.
    /// </summary>
    internal static async Task<string> SearchAsync(string query,
        Func<string, CancellationToken, Task<(HttpStatusCode Status, string Html)>> fetch,
        TimeSpan pauseAfterBotCheck, CancellationToken ct)
    {
        query = (query ?? string.Empty).Trim();
        var clock = Stopwatch.StartNew();
        var statuses = new List<int>();   // each page's status, in the order asked

        // The reply, after its one line in the log (see the top of this file).
        string Said(string reply, string what)
        {
            var pages = statuses.Count == 0 ? string.Empty : $" (status {string.Join(", then ", statuses)})";
            CircleLog.Info(LogArea, Invariant($"web search: {what}{pages}, in {clock.ElapsedMilliseconds} ms"));
            return reply;
        }

        if (query.Length == 0) return Said("No search query was given.", "no query was given, so nothing was asked");

        try
        {
            var url = "https://html.duckduckgo.com/html/?q=" + Uri.EscapeDataString(query);
            for (var attempt = 1; ; attempt++)
            {
                var (status, html) = await fetch(url, ct).ConfigureAwait(false);
                statuses.Add((int)status);

                if ((int)status is < 200 or > 299)
                    return Said($"The search service answered {(int)status}. Try again shortly.", "the search service answered with an error");

                var hits = Parse(html);
                if (hits.Count > 0)
                {
                    var sb = new StringBuilder();
                    sb.Append("Web results for \"").Append(query).Append("\":\n");
                    var given = Math.Min(hits.Count, MaxResults);
                    for (var i = 0; i < given; i++)
                        sb.Append(i + 1).Append(". ").Append(hits[i]).Append('\n');
                    var reply = sb.ToString().TrimEnd();
                    return Said(reply, Invariant($"{given} result{(given == 1 ? "" : "s")}, {reply.Length:N0} characters handed on")
                                       + (attempt > 1 ? ", after a bot check and a second ask" : string.Empty));
                }

                // AN EMPTY PAGE'S SIZE TELLS TWO THINGS APART: the site finding nothing, and the site's markup changing so that
                // what it found is no longer recognised here (Parse) - which looks exactly the same to the person.
                if (!IsBotCheck(status, html))
                    return Said($"No results found for \"{query}\".",
                                Invariant($"no result blocks on a page of {html.Length:N0} characters: none found, or the site's markup has changed"));

                if (attempt >= 2) return Said(BotCheckTwice, "the search service showed its bot check twice, so there was nothing to read");
                await Task.Delay(pauseAfterBotCheck, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Our own timeout, not the caller cancelling the turn.
            return Said("The search took too long to answer. The connection may be slow.", Invariant($"no answer within {Timeout.TotalSeconds:0} s"));
        }
        catch (HttpRequestException ex)
        {
            // The common case on a phone: no signal, aeroplane mode, captive portal. Logged by its kind: its message can
            // carry the address asked, and so the query.
            return Said("Could not reach the internet — " + Innermost(ex), $"could not reach the search service: {ex.HttpRequestError}");
        }
        catch (Exception ex)
        {
            return Said("The search failed — " + Innermost(ex), $"failed: {ex.GetType().Name}");
        }
    }

    /// <summary>The log area a search's line goes to: beside the tool bridge's own "tool ran" line.</summary>
    internal const string LogArea = "Tools";

    static async Task<(HttpStatusCode Status, string Html)> FetchAsync(string url, CancellationToken ct)
    {
        using var res = await Http.GetAsync(url, ct).ConfigureAwait(false);
        var html = res.IsSuccessStatusCode ? await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false) : string.Empty;
        return (res.StatusCode, html);
    }

    /// <summary>
    /// Whether a page with no results on it is the search service's bot check rather
    /// than an empty results page.
    /// </summary>
    /// <remarks>
    /// The status says it (202), and so does the page (its anomaly-modal and its
    /// challenge-form), each in case the other changes. A page with results on it is
    /// never asked: results are results, whatever came with them.
    /// </remarks>
    internal static bool IsBotCheck(HttpStatusCode status, string html)
        => status == HttpStatusCode.Accepted
           || html.Contains("anomaly-modal", StringComparison.OrdinalIgnoreCase)
           || html.Contains("challenge-form", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Pulls titles and snippets out of the results page.
    /// </summary>
    /// <remarks>
    /// SCRAPING, AND HONEST ABOUT IT. There is no keyless JSON endpoint that
    /// answers general queries, so this reads the HTML the site serves to a
    /// browser. It will break when the markup changes. When it does, Parse returns
    /// nothing and the caller says so, which is a visible failure rather than an
    /// assistant that has quietly stopped knowing anything.
    /// </remarks>
    static List<string> Parse(string html)
    {
        var hits = new List<string>();

        // Result blocks: the snippet carries the substance, the title gives it a
        // subject. Taken together they read as a sentence when spoken aloud.
        var titles   = Rx(html, "result__a[^>]*>(.+?)</a>");
        var snippets = Rx(html, "result__snippet[^>]*>(.+?)</a>");

        for (var i = 0; i < titles.Count && hits.Count < MaxResults; i++)
        {
            var title = Clean(titles[i]);
            var snip  = i < snippets.Count ? Clean(snippets[i]) : string.Empty;
            if (title.Length == 0) continue;

            hits.Add(snip.Length > 0 ? $"{title} — {snip}" : title);
        }

        return hits;
    }

    static List<string> Rx(string html, string pattern)
    {
        var found = new List<string>();
        foreach (Match m in Regex.Matches(html, pattern,
                     RegexOptions.Singleline | RegexOptions.IgnoreCase))
            if (m.Groups.Count > 1) found.Add(m.Groups[1].Value);
        return found;
    }

    /// <summary>Strips markup and entities, and trims to something speakable.</summary>
    static string Clean(string raw)
    {
        var text = Regex.Replace(raw, "<.*?>", string.Empty, RegexOptions.Singleline);
        text = WebUtility.HtmlDecode(text) ?? string.Empty;
        text = Regex.Replace(text, @"\s+", " ").Trim();
        // Long enough to be useful, short enough that three of them are not a
        // speech. This is read out loud, not skimmed.
        if (text.Length <= LongestSnippet) return text;

        // ENDED BETWEEN TWO WORDS (2026-12-16). Cut at the character, a snippet on the P30 ended
        // "questions about wildlife tha…" - which is what somebody listening would have heard.
        var space = text.LastIndexOf(' ', LongestSnippet);
        return text[..(space > LongestSnippet / 2 ? space : LongestSnippet)].TrimEnd(' ', ',', ';', ':', '(', '-', '—') + "…";
    }

    static string Innermost(Exception ex)
    {
        var e = ex;
        while (e.InnerException is { } inner) e = inner;
        var m = e.Message.Trim();
        return m.Length <= 120 ? m : m[..120] + "…";
    }
}
