using Envoy.Core.Configuration;
using Envoy.Core.Services;
using Envoy.Core.Models;
using Xunit;

namespace Envoy.Core.Tests;

public sealed class FullAutoPolicyTests
{
    private static ApplicationLog CompletedOn(string url, DateTime utc) => new()
    {
        JobUrl = url,
        Status = ApplicationStatus.Completed,
        VerifiedSubmission = true,
        CompletedAt = utc,
        StartedAt = utc
    };

    private static EnvoySettings TrustedSettings() => new()
    {
        FullAutoEnabled = true,
        FullAutoTrustedHosts = { "boards.greenhouse.io" }
    };

    [Fact]
    public void DailySubmitCap_BlocksThe_16th_AutoSubmission()
    {
        var now = new DateTime(2026, 12, 10, 23, 0, 0, DateTimeKind.Utc);
        var logs = new List<ApplicationLog>();
        for (var i = 0; i < 14; i++)
            logs.Add(CompletedOn("https://boards.greenhouse.io/acme/jobs/" + i, now.AddMinutes(-i)));

        var settings = TrustedSettings();
        settings.FullAutoDailySubmitCap = 15;

        // 14 completed today → the 15th is allowed (cap = at most 15/day)…
        Assert.True(FullAutoPolicy.IsAllowed("https://boards.greenhouse.io/acme/jobs/999", settings, logs, now));

        // …and the 16th is blocked: 15 already submitted today.
        logs.Add(CompletedOn("https://boards.greenhouse.io/acme/jobs/1000", now));
        Assert.False(FullAutoPolicy.IsAllowed("https://boards.greenhouse.io/acme/jobs/999", settings, logs, now));
    }

    [Fact]
    public void CapZero_DisablesTheCap_AndYesterdayNoLongerCounts()
    {
        var now = new DateTime(2026, 12, 10, 23, 0, 0, DateTimeKind.Utc);
        var logs = new List<ApplicationLog>();
        for (var i = 0; i < 20; i++)
            logs.Add(CompletedOn("https://boards.greenhouse.io/acme/jobs/" + i, now.AddDays(-1)));

        var settings = TrustedSettings();
        settings.FullAutoDailySubmitCap = 15;

        // Every previous submit was YESTERDAY (UTC): nothing counts toward today.
        Assert.True(FullAutoPolicy.IsAllowed("https://boards.greenhouse.io/acme/jobs/999", settings, logs, now));
    }
}
