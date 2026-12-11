using Envoy.Discovery.Internal;
using Envoy.GhostDetection.Models;
using System.Text.Json;

namespace Envoy.Discovery.Sources;

/// <summary>
/// SmartRecruiters public Posting API — paginated lists of active postings for
/// a company via https://api.smartrecruiters.com/v1/companies/{slug}/postings
/// (the old /jobs path no longer exists and 404s; verified against the live
/// API and developers.smartrecruiters.com/docs/endpoints). The list response
/// carries name/id/releasedDate/location but not the full ad text — the ghost
/// scorer treats the empty description as missing data, same as before.
/// </summary>
public class SmartRecruitersSource : IAtsBoardSource
{
    private const int PageSize = 100;
    private const int MaxTotal = 1000;

    private readonly HttpClient _http;
    public SmartRecruitersSource(HttpClient http) => _http = http;

    public JobSource Ats => JobSource.SmartRecruiters;

    public async Task<IReadOnlyList<JobPosting>> FetchBoardAsync(string token, string? companyName, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(token))
            return Array.Empty<JobPosting>();

        var company = string.IsNullOrWhiteSpace(companyName) ? Naming.Prettify(token) : companyName!;
        var allJobs = new List<JobPosting>();

        int totalFound = MaxTotal;
        for (int offset = 0; offset < totalFound && offset < MaxTotal; offset += PageSize)
        {
            var url = $"https://api.smartrecruiters.com/v1/companies/{Uri.EscapeDataString(token)}/postings?offset={offset}&limit={PageSize}";
            string jsonText;

            try
            {
                jsonText = await _http.GetStringAsync(url, ct);
            }
            catch
            {
                // If the first page fails, return what we have (empty). If a later page
                // fails, return the jobs we collected from earlier pages.
                break;
            }

            using var doc = JsonDocument.Parse(jsonText);
            var root = doc.RootElement;

            if (!root.TryGetProperty("content", out var arr) || arr.ValueKind != JsonValueKind.Array)
                break;

            if (root.TryGetProperty("totalFound", out var tf) && tf.ValueKind == JsonValueKind.Number)
                totalFound = tf.GetInt32();

            // Terminate on the page's actual length, not on a count of
            // successfully-parsed postings: one malformed entry must never
            // silently truncate every later page.
            foreach (var j in arr.EnumerateArray())
            {
                try
                {
                    // The list payload keys the title "name" (NOT "title" —
                    // verified live; "title" would skip every posting).
                    var title = Json.Str(j, "name") ?? Json.Str(j, "title");
                    if (string.IsNullOrWhiteSpace(title))
                        continue;

                    var jobId = Json.Str(j, "id");
                    if (string.IsNullOrWhiteSpace(jobId))
                        continue;
                    var jobUrl = $"https://jobs.smartrecruiters.com/{Uri.EscapeDataString(token)}/{jobId}";

                    // Location: country is a plain string code in the live response
                    // ("us"), not an object with a name; "remote" lives inside
                    // location too, and fullLocation is the formatted string.
                    var location = "";
                    var isRemote = false;
                    if (Json.TryObj(j, "location", out var loc))
                    {
                        isRemote = Json.Bool(loc, "remote");

                        var fullLocation = Json.Str(loc, "fullLocation");
                        if (!string.IsNullOrWhiteSpace(fullLocation))
                        {
                            location = fullLocation;
                        }
                        else
                        {
                            var city = Json.Str(loc, "city");
                            var region = Json.Str(loc, "region");
                            var country = Json.Str(loc, "country");
                            var parts = new[] { city, region, country }.Where(p => !string.IsNullOrWhiteSpace(p));
                            location = string.Join(", ", parts);
                        }
                    }
                    if (isRemote)
                    {
                        location = string.IsNullOrWhiteSpace(location) ? "Remote" : $"{location} (Remote)";
                    }

                    var posting = new JobPosting
                    {
                        Source = JobSource.SmartRecruiters,
                        CompanyName = company,
                        JobTitle = title,
                        Location = location,
                        DescriptionText = "", // The list endpoint doesn't include full descriptions; the
                                              // detail endpoint does, but that's one HTTP call per posting.
                                              // We leave it empty so the ghost scorer treats it as missing-data,
                                              // and the UI still shows title/company/location/score.
                        Url = jobUrl,
                        // The list payload releases postings with "releasedDate"
                        // (verified live; the old "postedOn"/"updatedOn" keys were
                        // never set, leaving every posting undated).
                        PostedAtUtc = DateParsing.Iso(Json.Str(j, "releasedDate")),
                        RawSourceId = jobId
                    };
                    if (isRemote)
                        posting.Extra["remote"] = "true";
                    allJobs.Add(posting);
                }
                catch { /* skip malformed posting */ }
            }

            var pageLen = arr.GetArrayLength();
            if (pageLen < PageSize)
                break;
        }

        return allJobs;
    }

    public async Task<bool> BoardExistsAsync(string token, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(token)) return false;
        try
        {
            var url = $"https://api.smartrecruiters.com/v1/companies/{Uri.EscapeDataString(token)}/postings?limit=1";
            using var resp = await _http.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode)
                return false;

            // "Exists" means reachable AND at least one active posting: an
            // empty-but-alive board would otherwise shadow a real board probe.
            var json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty("totalFound", out var tf)
                && tf.ValueKind == JsonValueKind.Number
                && tf.GetInt32() > 0;
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            throw; // a cancelled probe is not the same as "board not found"
        }
        catch { return false; }
    }
}
