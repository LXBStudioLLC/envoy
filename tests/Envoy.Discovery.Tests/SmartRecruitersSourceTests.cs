using Envoy.Discovery.Sources;
using Envoy.GhostDetection.Models;
using System.Net;
using Xunit;

namespace Envoy.Discovery.Tests;

/// <summary>
/// SmartRecruiters source tests (audit fix). The source shipped dead: it called
/// the retired /jobs endpoint (live 404) and read the wrong schema (the live
/// payload keys the title "name" and the release date "releasedDate"). These
/// tests pin the live, verified /postings contract — offline, like every
/// other source test.
/// </summary>
public class SmartRecruitersSourceTests
{
    private static readonly string LivePayload = """
    {
      "limit": 100,
      "offset": 0,
      "totalFound": 2,
      "content": [ {
        "id": "106566412",
        "name": "Spanish Bilingual Service Consultant",
        "company": { "identifier": "wayfair", "name": "Wayfair" },
        "releasedDate": "2026-01-25T00:29:21.000Z",
        "location": {
          "city": "Bryan",
          "region": "TX",
          "country": "us",
          "remote": false,
          "fullLocation": "Bryan, TX, United States"
        }
      }, {
        "id": "106566413",
        "name": "Remote Support Engineer",
        "company": { "identifier": "wayfair", "name": "Wayfair" },
        "releasedDate": "2026-02-02T08:00:00.000Z",
        "location": { "remote": true }
      } ]
    }
    """;

    [Fact]
    public async Task FetchBoard_UsesTheLivePostingsEndpoint()
    {
        var handler = new StubHttpMessageHandler(LivePayload);
        var source = new SmartRecruitersSource(new HttpClient(handler));

        await source.FetchBoardAsync("wayfair", "Wayfair");

        var url = handler.LastRequest!.RequestUri!.ToString();
        Assert.Contains("/postings?", url);   // the live public endpoint
        Assert.DoesNotContain("/jobs", url);  // the retired endpoint 404s
        Assert.Contains("offset=0", url);
        Assert.Contains("limit=100", url);
    }

    [Fact]
    public async Task FetchBoard_ParsesTheLiveSchema()
    {
        var source = new SmartRecruitersSource(StubHttpMessageHandler.Client(LivePayload));

        var jobs = await source.FetchBoardAsync("wayfair", "Wayfair");

        Assert.Equal(2, jobs.Count);
        Assert.All(jobs, j => Assert.Equal(JobSource.SmartRecruiters, j.Source));
        Assert.All(jobs, j => Assert.Equal("Wayfair", j.CompanyName));

        var first = jobs[0];
        Assert.Equal("Spanish Bilingual Service Consultant", first.JobTitle); // from "name"
        Assert.Equal("https://jobs.smartrecruiters.com/wayfair/106566412", first.Url);
        Assert.Equal("Bryan, TX, United States", first.Location);            // fullLocation
        Assert.Equal(2026, first.PostedAtUtc!.Value.Year);                   // from releasedDate
        Assert.Equal("106566412", first.RawSourceId);

        var remote = jobs[1];
        Assert.Contains("Remote", remote.Location, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("true", remote.Extra["remote"]); // native remote flag carried for the filter
        Assert.Equal("https://jobs.smartrecruiters.com/wayfair/106566413", remote.Url);
    }

    [Fact]
    public async Task BoardExists_TrueOnlyWhenAtLeastOnePostingIsLive()
    {
        var source = new SmartRecruitersSource(StubHttpMessageHandler.Client(LivePayload));
        Assert.True(await source.BoardExistsAsync("wayfair"));

        var empty = new SmartRecruitersSource(StubHttpMessageHandler.Client(
            """{ "totalFound": 0, "content": [] }"""));
        Assert.False(await empty.BoardExistsAsync("wayfair")); // empty board is not "exists"
    }

    [Fact]
    public async Task FetchBoard_FirstPageFails_ReturnsEmptyWithoutThrowing()
    {
        var source = new SmartRecruitersSource(
            StubHttpMessageHandler.Client("""{ }""", HttpStatusCode.NotFound));

        var jobs = await source.FetchBoardAsync("nope", null);
        Assert.Empty(jobs);
    }

    [Fact]
    public async Task FetchBoard_MalformedEntryOnAFullPage_DoesNotTruncateLaterPages()
    {
        // The old termination test ("parsed postings < page size") stopped
        // pagination the moment ONE malformed entry appeared on a page. The
        // loop must terminate on the page LENGTH, so page 2 is still fetched
        // even when an entry on page 1 fails to parse.
        var entries1 = string.Join(",", Enumerable.Range(1, 100).Select(i =>
            $"{{ \"id\": \"p1-{i}\", \"name\": \"Job {i}\", \"releasedDate\": \"2026-03-01T00:00:00Z\", \"location\": {{ \"city\": \"X\", \"country\": \"us\" }} }}"));
        var page1 = $"{{ \"totalFound\": 102, \"content\": [ {entries1} ] }}";
        const string page2 = """
        { "content": [ { "id": "p2-1", "name": "Page Two Good", "releasedDate": "2026-03-02T00:00:00Z", "location": { "city": "Y", "country": "us" } }, { "broken-entry": true } ] }
        """;

        var source = new SmartRecruitersSource(new HttpClient(
            new StubHttpMessageHandler(req =>
                req.RequestUri!.ToString().Contains("offset=0")
                    ? (HttpStatusCode.OK, page1)
                    : (HttpStatusCode.OK, page2))));

        var jobs = await source.FetchBoardAsync("acme", "Acme");

        Assert.Contains(jobs, j => j.JobTitle == "Job 100");        // page 1 intact
        Assert.Contains(jobs, j => j.JobTitle == "Page Two Good");  // page 2 still fetched despite the broken entry
    }
}
