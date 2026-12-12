using Envoy.Core.Data;
using Envoy.Core.Models;
using Envoy.Core.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Envoy.Core.Tests;

/// <summary>
/// Review-pass fix (#6) pin: Submitting IS an active queue status — the
/// one-active-per-key invariant (AddAsync / HasActiveKeyAsync) holds THROUGH
/// the submit, not only up to it.
/// </summary>
public sealed class QueueSubmittingGuardTests : IDisposable
{
    private sealed class TestFactory : IDbContextFactory<EnvoyDbContext>
    {
        private readonly DbContextOptions<EnvoyDbContext> _options;
        public TestFactory(DbContextOptions<EnvoyDbContext> options) => _options = options;
        public EnvoyDbContext CreateDbContext() => new(_options);
    }

    private readonly SqliteConnection _connection;
    private readonly ApplicationQueueRepository _repo;
    private static readonly Guid Profile = Guid.NewGuid();

    public QueueSubmittingGuardTests()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        _connection.Open();
        var options = new DbContextOptionsBuilder<EnvoyDbContext>().UseSqlite(_connection).Options;
        using var db = new EnvoyDbContext(options);
        db.Database.EnsureCreated();
        _repo = new ApplicationQueueRepository(new TestFactory(options), Mock.Of<ILogger<ApplicationQueueRepository>>());
    }

    public void Dispose() => _connection.Dispose();

    private static QueuedApplication Item(string key) => new()
    {
        MasterProfileId = Profile,
        PostingKey = key,
        JobUrl = "https://x.com/" + key,
        JobTitle = "Engineer",
        Company = "Acme",
        DescriptionText = new string('x', 200)
    };

    [Fact]
    public async Task SubmittingRow_IsActive_ForTheKeyGuard()
    {
        var item = Item("k-sub");
        item.Status = QueueItemStatus.Submitting;
        await _repo.AddAsync(item);

        Assert.True(await _repo.HasActiveKeyAsync("k-sub"));
        Assert.False(await _repo.AddAsync(Item("k-sub"))); // re-enqueue refused mid-submit
    }

    [Fact]
    public async Task SubmittingRow_IsActive_ForTheCompanyGuard_ServiceLevel()
    {
        // The service-level one-active-per-company check reads GetAllAsync and
        // its own ActiveStatuses set — pin the service behavior end to end:
        // while one Acme row is Submitting, a second Acme row is refused.
        var service = new ApplicationQueueService(_repo,
            new StubPreparer(), Mock.Of<ILogger<ApplicationQueueService>>(),
            submitter: null, gate: null, settings: null);
        try
        {
            var inFlight = Item("k-sub");
            inFlight.Status = QueueItemStatus.Submitting;
            inFlight.Company = "Acme";
            inFlight.PostingKey = "k-sub";
            await _repo.AddAsync(inFlight);

            var second = Item("k-second");
            second.Company = "Acme";
            second.PostingKey = "k-second";

            var (enqueued, reason) = await service.EnqueueAsync(second, autoStart: false);

            Assert.False(enqueued);
            Assert.Contains("one active per company", reason, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            service.Dispose();
        }
    }

    private sealed class StubPreparer : IApplicationPreparer
    {
        public Task<Guid> PrepareAsync(QueuedApplication item, CancellationToken ct) => Task.FromResult(Guid.NewGuid());
    }
}
