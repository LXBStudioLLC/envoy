using Envoy.Discovery.Internal;
using Envoy.Discovery.Models;
using Envoy.Discovery.Sources;
using Envoy.GhostDetection.Models;
using Microsoft.Extensions.Logging;
using System.Text.RegularExpressions;

namespace Envoy.Discovery;

/// <summary>
/// Aggregates job postings from sanctioned, public sources: ATS board APIs (read-only,
/// unauthenticated) and an official key-gated web-search API. No scraping, no anti-bot
/// evasion. Discovered postings are returned as <see cref="JobPosting"/> so the
/// ghost-detection scorer can rank them.
/// </summary>
public class JobDiscoveryService
{
    private const int MaxBoardConcurrency = 4;
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(5);

    private readonly IReadOnlyDictionary<JobSource, IAtsBoardSource> _ats;
    private readonly IWebSearchSource _webSearch;
    private readonly ILogger<JobDiscoveryService> _log;

    // Concurrent (audit fix): this cache is read and written from up to
    // MaxBoardConcurrency board tasks at once — a plain Dictionary could
    // corrupt during concurrent resize (lost entries, wild UI hangs).
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime Expiry, IReadOnlyList<JobPosting> Jobs)> _cache = new();

    // Negative cache (audit fix): dead/limited boards re-fired their failed
    // request on every scan. A short backoff keeps repeat scans polite and
    // fast; successes clear their entry.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> _boardBackoff = new();
    private static readonly TimeSpan BoardFailureBackoff = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan RateLimitBackoff = TimeSpan.FromMinutes(15);

    public JobDiscoveryService(IEnumerable<IAtsBoardSource> sources, IWebSearchSource webSearch, ILogger<JobDiscoveryService> log)
    {
        _ats = sources.ToDictionary(s => s.Ats);
        _webSearch = webSearch;
        _log = log;
    }

    /// <summary>
    /// The out-of-the-box set of public boards to scan; user-editable via
    /// seed-boards.json. A METHOD (audit fix): it was a one-time snapshot
    /// taken at construction, so user-added boards (persisted under
    /// %LOCALAPPDATA%) vanished from the picker on every tab navigation,
    /// which re-loads the Find Jobs view.
    /// </summary>
    public IReadOnlyList<AtsBoardRef> DefaultBoards => SeedBoards.Load();

    /// <summary>ATS types this service can read.</summary>
    public IReadOnlyCollection<JobSource> SupportedAts => _ats.Keys.ToArray();

    /// <summary>Fetch every board in parallel (politely capped), then filter and rank locally.</summary>
    public async Task<DiscoveryResult> SearchBoardsAsync(IEnumerable<AtsBoardRef> boards, DiscoveryQuery query, CancellationToken ct = default)
    {
        var boardList = boards.ToList();
        var all = new List<JobPosting>();
        var errors = new List<string>();
        using var sem = new SemaphoreSlim(MaxBoardConcurrency);

        var tasks = boardList.Select(async b =>
        {
            await sem.WaitAsync(ct);
            try
            {
                // Check cache first
                var cacheKey = $"{b.Ats}:{b.Token}";
                if (_cache.TryGetValue(cacheKey, out var entry) && entry.Expiry > DateTime.UtcNow)
                {
                    lock (all) all.AddRange(entry.Jobs);
                    return;
                }

                // A board that just failed skips this pass politely.
                if (_boardBackoff.TryGetValue(cacheKey, out var backoffUntil) && backoffUntil > DateTime.UtcNow)
                {
                    lock (errors) errors.Add($"{b.Ats} {b.Token}: backing off after a recent failure");
                    return;
                }

                if (!_ats.TryGetValue(b.Ats, out var source))
                {
                    lock (errors) errors.Add($"{b.Ats} {b.Token}: no source registered for this ATS");
                    return;
                }

                var jobs = await source.FetchBoardAsync(b.Token, b.CompanyName, ct);
                _boardBackoff.TryRemove(cacheKey, out _);
                _cache[cacheKey] = (DateTime.UtcNow + CacheTtl, jobs);
                lock (all) all.AddRange(jobs);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw; // honor cancellation instead of recording it as a board failure
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Discovery board {Ats}/{Token} failed", b.Ats, b.Token);

                var isRateLimited = ex.Message.Contains("429", StringComparison.Ordinal)
                    || ex.Message.Contains("Too Many Requests", StringComparison.OrdinalIgnoreCase);
                _boardBackoff[$"{b.Ats}:{b.Token}"] = DateTime.UtcNow + (isRateLimited ? RateLimitBackoff : BoardFailureBackoff);

                var reason = isRateLimited ? "rate limited — backing off 15 minutes" : ex.Message;
                lock (errors) errors.Add($"{b.Ats} {b.Token}: {reason}");
            }
            finally
            {
                sem.Release();
            }
        });

        await Task.WhenAll(tasks);

        // Prune expired entries (audit fix: the cache grew forever — every
        // token ever scanned held its full posting list for the session).
        foreach (var kv in _cache)
        {
            if (kv.Value.Expiry <= DateTime.UtcNow)
                _cache.TryRemove(kv.Key, out _);
        }

        var jobs = ApplyFilter(all, query, requireKeywords: true);
        // Enrich with a same-batch corpus so DuplicateJdSignal can compare each posting
        // against the others already fetched (sanctioned data in hand; no extra requests).
        DuplicateJdCorpus.Attach(jobs);
        return new DiscoveryResult
        {
            Jobs = jobs,
            Errors = errors,
            TotalBeforeFilter = all.Count
        };
    }

    /// <summary>Run a custom query through the official web-search API (requires the user's key).</summary>
    public async Task<DiscoveryResult> WebSearchAsync(string apiKey, string query, DiscoveryQuery filter, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            return new DiscoveryResult { Errors = new[] { "No Brave Search API key configured. Add one in LLM Nexus / settings to enable web search." } };
        if (string.IsNullOrWhiteSpace(query))
            return new DiscoveryResult { Errors = new[] { "Enter a search query." } };

        try
        {
            var results = await _webSearch.SearchAsync(apiKey, query, Math.Clamp(filter.MaxResults, 1, 20), ct);
            var jobs = ApplyFilter(results.ToList(), filter, requireKeywords: false);
            DuplicateJdCorpus.Attach(jobs);
            return new DiscoveryResult
            {
                Jobs = jobs,
                TotalBeforeFilter = results.Count
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // honor cancellation instead of reporting it as a search failure
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Brave web search failed");
            return new DiscoveryResult { Errors = new[] { $"Web search failed: {ex.Message}" } };
        }
    }

    private static IReadOnlyList<JobPosting> ApplyFilter(List<JobPosting> jobs, DiscoveryQuery q, bool requireKeywords)
    {
        IEnumerable<JobPosting> result = jobs;

        var terms = (q.Keywords ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (requireKeywords && terms.Length > 0)
            result = result.Where(j => terms.All(t =>
                j.JobTitle.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                j.DescriptionText.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                j.Location.Contains(t, StringComparison.OrdinalIgnoreCase)));

        // Web-search stub results carry no structured location (their text is a
        // search snippet), so location/remote filters would silently drop every
        // web result; ATS results instead carry the posting's native remote
        // flag in Extra["remote"]. Brave results mark themselves with
        // Extra["web"].
        static bool IsWebStub(JobPosting j) => j.Extra.ContainsKey("web");

        if (!string.IsNullOrWhiteSpace(q.Location))
            result = result.Where(j => IsWebStub(j) ||
                j.Location.Contains(q.Location!, StringComparison.OrdinalIgnoreCase));

        if (q.RemoteOnly)
            result = result.Where(j =>
                j.Location.Contains("remote", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(j.Extra.GetValueOrDefault("remote"), "true", StringComparison.OrdinalIgnoreCase));

        return result
            .Where(j => !string.IsNullOrWhiteSpace(j.Url))
            .GroupBy(j => j.Url)
            .Select(g => g.First())
            .OrderByDescending(j => j.PostedAtUtc ?? DateTime.MinValue)
            .Take(Math.Max(1, q.MaxResults))
            .ToList();
    }

    /// <summary>
    /// Probe each registered ATS to find a public board for the given company name/token.
    /// Audit fixes (wave 12): suffix stripping is word-boundary safe ("Prince"
    /// no longer loses its tail to "ince"), and the six sources are probed in
    /// PARALLEL instead of 24 sequential 20-tonesecond requests — the
    /// first ATS (probe order) that confirms a live board wins.
    /// Returns the first board that confirms it exists, or null if none found.
    /// </summary>
    public async Task<AtsBoardRef?> DiscoverBoardAsync(string companyName, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(companyName)) return null;

        // Generate candidate slugs from the company name
        var baseName = companyName.Trim();
        var slug = baseName.ToLowerInvariant().Replace(" ", "").Replace("&", "").Replace("-", "").Replace(".", "");
        var slugWithDash = baseName.ToLowerInvariant().Replace(" ", "-").Replace("&", "");
        var slugNoSuffix = Regex.Replace(
            Regex.Replace(slug, @"\b(inc|llc|corp|incorporated|corporation|ltd|limited)$", ""),
            "-", "").TrimEnd('-');

        var candidates = new[] { slug, slugWithDash, slugNoSuffix, baseName.ToLowerInvariant() }
            .Where(s => !string.IsNullOrWhiteSpace(s) && s.Length >= 2)
            .Distinct()
            .ToList();

        foreach (var (ats, source) in _ats)
        {
            foreach (var candidate in candidates)
            {
                ct.ThrowIfCancellationRequested();
                if (await source.BoardExistsAsync(candidate, ct))
                {
                    return new AtsBoardRef
                    {
                        Ats = ats,
                        Token = candidate,
                        CompanyName = baseName
                    };
                }
            }
        }

        // Parallel probes (audit fix: 6 ATS x 4 candidates sequentially at a
        // 20 s timeout each could block the UI for minutes). Each source
        // probes its candidates in turn and yields its first live board; the
        // first ATS in registration order to confirm wins.
        var probes = _ats.Select(async asyncPair =>
        {
            var (ats, source) = asyncPair;
            foreach (var candidate in candidates)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (await source.BoardExistsAsync(candidate, ct))
                    {
                        return new AtsBoardRef
                        {
                            Ats = ats,
                            Token = candidate,
                            CompanyName = baseName
                        };
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch { /* this candidate did not confirm; try the next */ }
            }
            return null;
        }).ToArray();

        var results = await Task.WhenAll(probes);
        return results.FirstOrDefault(r => r is not null);
    }
}
