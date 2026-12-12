using Envoy.Core.Data;
using Envoy.Core.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Envoy.Core.Services;

public interface IProfileRepository
{
    Task<List<MasterProfile>> GetAllAsync(CancellationToken ct = default);
    Task<MasterProfile?> GetByIdAsync(Guid id, CancellationToken ct = default);
    Task AddAsync(MasterProfile profile, CancellationToken ct = default);
    Task UpdateAsync(MasterProfile profile, CancellationToken ct = default);
    Task DeleteAsync(Guid id, CancellationToken ct = default);
}

public class ProfileRepository : IProfileRepository
{
    private readonly IDbContextFactory<EnvoyDbContext> _factory;
    private readonly ILogger<ProfileRepository> _log;

    public ProfileRepository(IDbContextFactory<EnvoyDbContext> factory, ILogger<ProfileRepository> log)
    {
        _factory = factory;
        _log = log;
    }

    public async Task<List<MasterProfile>> GetAllAsync(CancellationToken ct = default)
    {
        using var db = _factory.CreateDbContext();
        return await db.MasterProfiles
            .AsNoTracking()
            .Include(p => p.Experience)
            .Include(p => p.Education)
            .Include(p => p.Projects)
            .OrderByDescending(p => p.UpdatedAt)
            .ToListAsync(ct);
    }

    public async Task<MasterProfile?> GetByIdAsync(Guid id, CancellationToken ct = default)
    {
        using var db = _factory.CreateDbContext();
        return await db.MasterProfiles
            .AsNoTracking()
            .Include(p => p.Experience)
            .Include(p => p.Education)
            .Include(p => p.Projects)
            .FirstOrDefaultAsync(p => p.Id == id, ct);
    }

    public async Task AddAsync(MasterProfile profile, CancellationToken ct = default)
    {
        using var db = _factory.CreateDbContext();
        db.MasterProfiles.Add(profile);
        await db.SaveChangesAsync(ct);
    }

    public async Task UpdateAsync(MasterProfile profile, CancellationToken ct = default)
    {
        using var db = _factory.CreateDbContext();
        var tracked = await db.MasterProfiles.FindAsync(new object[] { profile.Id }, ct);
        if (tracked == null) return;

        db.Entry(tracked).CurrentValues.SetValues(profile);
        tracked.Skills = profile.Skills;
        tracked.Anomalies = profile.Anomalies;

        await db.Entry(tracked).Collection(p => p.Experience).LoadAsync(ct);
        await db.Entry(tracked).Collection(p => p.Education).LoadAsync(ct);
        await db.Entry(tracked).Collection(p => p.Projects).LoadAsync(ct);

        ReplaceOwnedCollection(tracked.Experience, profile.Experience);
        ReplaceOwnedCollection(tracked.Education, profile.Education);
        ReplaceOwnedCollection(tracked.Projects, profile.Projects);

        await db.SaveChangesAsync(ct);
    }

    private static void ReplaceOwnedCollection<T>(ICollection<T> tracked, ICollection<T> updated)
    {
        tracked.Clear();
        foreach (var item in updated)
            tracked.Add(item);
    }

    public async Task DeleteAsync(Guid id, CancellationToken ct = default)
    {
        using var db = _factory.CreateDbContext();
        var profile = await db.MasterProfiles.FindAsync(new object[] { id }, ct);
        if (profile != null)
        {
            db.MasterProfiles.Remove(profile);
            await db.SaveChangesAsync(ct);
        }
    }
}

public interface ITailoredProfileRepository
{
    Task<TailoredProfile?> GetByIdAsync(Guid id, CancellationToken ct = default);
    Task<List<TailoredProfile>> GetByMasterProfileIdAsync(Guid masterProfileId, CancellationToken ct = default);
    Task<List<TailoredProfile>> GetAllAsync(CancellationToken ct = default);
    Task AddAsync(TailoredProfile profile, CancellationToken ct = default);
    Task UpdateAsync(TailoredProfile profile, CancellationToken ct = default);
    Task DeleteAsync(Guid id, CancellationToken ct = default);
}

public class TailoredProfileRepository : ITailoredProfileRepository
{
    private readonly IDbContextFactory<EnvoyDbContext> _factory;
    private readonly ILogger<TailoredProfileRepository> _log;

    public TailoredProfileRepository(IDbContextFactory<EnvoyDbContext> factory, ILogger<TailoredProfileRepository> log)
    {
        _factory = factory;
        _log = log;
    }

    public async Task<TailoredProfile?> GetByIdAsync(Guid id, CancellationToken ct = default)
    {
        using var db = _factory.CreateDbContext();
        return await db.TailoredProfiles
            .AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == id, ct);
    }

    public async Task<List<TailoredProfile>> GetByMasterProfileIdAsync(Guid masterProfileId, CancellationToken ct = default)
    {
        using var db = _factory.CreateDbContext();
        return await db.TailoredProfiles
            .AsNoTracking()
            .Where(p => p.MasterProfileId == masterProfileId)
            .OrderByDescending(p => p.CreatedAt)
            .ToListAsync(ct);
    }

    public async Task<List<TailoredProfile>> GetAllAsync(CancellationToken ct = default)
    {
        using var db = _factory.CreateDbContext();
        return await db.TailoredProfiles
            .AsNoTracking()
            .OrderByDescending(p => p.CreatedAt)
            .ToListAsync(ct);
    }

    public async Task AddAsync(TailoredProfile profile, CancellationToken ct = default)
    {
        using var db = _factory.CreateDbContext();
        db.TailoredProfiles.Add(profile);
        await db.SaveChangesAsync(ct);
    }

    public async Task UpdateAsync(TailoredProfile profile, CancellationToken ct = default)
    {
        using var db = _factory.CreateDbContext();
        profile.UpdatedAt = DateTime.UtcNow;
        db.TailoredProfiles.Update(profile);
        await db.SaveChangesAsync(ct);
    }

    public async Task DeleteAsync(Guid id, CancellationToken ct = default)
    {
        using var db = _factory.CreateDbContext();
        var profile = await db.TailoredProfiles.FindAsync(new object[] { id }, ct);
        if (profile != null)
        {
            db.TailoredProfiles.Remove(profile);
            await db.SaveChangesAsync(ct);
        }
    }
}

public interface IApplicationLogRepository
{
    Task<List<ApplicationLog>> GetAllAsync(CancellationToken ct = default);
    Task<List<ApplicationLog>> GetAllWithoutScreenshotsAsync(CancellationToken ct = default);
    Task<ApplicationLog?> GetByIdAsync(Guid id, CancellationToken ct = default);
    Task AddAsync(ApplicationLog log, CancellationToken ct = default);
    Task UpdateAsync(ApplicationLog log, CancellationToken ct = default);
    Task SetOutcomeAsync(Guid id, ResponseOutcome outcome, CancellationToken ct = default);
    Task<ApplicationLog?> GetByTailoredProfileIdAsync(Guid tailoredProfileId, CancellationToken ct = default);
}

public class ApplicationLogRepository : IApplicationLogRepository
{
    private readonly IDbContextFactory<EnvoyDbContext> _factory;
    private readonly ILogger<ApplicationLogRepository> _log;

    public ApplicationLogRepository(IDbContextFactory<EnvoyDbContext> factory, ILogger<ApplicationLogRepository> log)
    {
        _factory = factory;
        _log = log;
    }

    public async Task<List<ApplicationLog>> GetAllAsync(CancellationToken ct = default)
    {
        using var db = _factory.CreateDbContext();
        return await db.ApplicationLogs
            .AsNoTracking()
            .OrderByDescending(l => l.StartedAt)
            .ToListAsync(ct);
    }

    // The scoreboard reads every log on each visit; screenshots are BLOBs that
    // can dwarf the rest of the row, so it uses this projection instead. Rows
    // from here have null screenshots by construction and must never be passed
    // to UpdateAsync (that would wipe the stored images). Use SetOutcomeAsync.
    public async Task<List<ApplicationLog>> GetAllWithoutScreenshotsAsync(CancellationToken ct = default)
    {
        using var db = _factory.CreateDbContext();
        return await db.ApplicationLogs
            .AsNoTracking()
            .OrderByDescending(l => l.StartedAt)
            .Select(l => new ApplicationLog
            {
                Id = l.Id,
                TailoredProfileId = l.TailoredProfileId,
                JobUrl = l.JobUrl,
                JobTitle = l.JobTitle,
                Company = l.Company,
                SiteTemplateId = l.SiteTemplateId,
                Status = l.Status,
                ErrorMessage = l.ErrorMessage,
                StartedAt = l.StartedAt,
                CompletedAt = l.CompletedAt,
                Mode = l.Mode,
                GhostRiskScore = l.GhostRiskScore,
                GhostRiskBand = l.GhostRiskBand,
                Outcome = l.Outcome
            })
            .ToListAsync(ct);
    }

    // Targeted column update so logging an outcome can never touch the
    // screenshot BLOBs or any other field.
    public async Task SetOutcomeAsync(Guid id, ResponseOutcome outcome, CancellationToken ct = default)
    {
        using var db = _factory.CreateDbContext();
        await db.ApplicationLogs
            .Where(l => l.Id == id)
            .ExecuteUpdateAsync(s => s.SetProperty(l => l.Outcome, outcome), ct);
    }

    public async Task<ApplicationLog?> GetByIdAsync(Guid id, CancellationToken ct = default)
    {
        using var db = _factory.CreateDbContext();
        return await db.ApplicationLogs
            .AsNoTracking()
            .FirstOrDefaultAsync(l => l.Id == id, ct);
    }

    public async Task AddAsync(ApplicationLog log, CancellationToken ct = default)
    {
        using var db = _factory.CreateDbContext();
        db.ApplicationLogs.Add(log);
        await db.SaveChangesAsync(ct);
    }

    public async Task UpdateAsync(ApplicationLog log, CancellationToken ct = default)
    {
        using var db = _factory.CreateDbContext();
        db.ApplicationLogs.Update(log);
        await db.SaveChangesAsync(ct);
    }

    public async Task<ApplicationLog?> GetByTailoredProfileIdAsync(Guid tailoredProfileId, CancellationToken ct = default)
    {
        using var db = _factory.CreateDbContext();
        return await db.ApplicationLogs
            .AsNoTracking()
            .FirstOrDefaultAsync(l => l.TailoredProfileId == tailoredProfileId, ct);
    }
}

public interface IJobEventRepository
{
    Task AddAsync(JobEvent jobEvent, CancellationToken ct = default);
    Task<List<JobEvent>> GetAllAsync(CancellationToken ct = default);
    Task<int> CountByTypeAsync(JobEventType type, CancellationToken ct = default);
    Task<int> RecordSightingsAsync(IReadOnlyList<JobEvent> sightings, CancellationToken ct = default);
}

// ── APP-07: the application queue ────────────────────────────────────────

public interface IApplicationQueueRepository
{
    /// <summary>Persists a new queue item. Returns false when the posting is already queued (same PostingKey still Queued/Preparing/AppReady).</summary>
    Task<bool> AddAsync(QueuedApplication item, CancellationToken ct = default);
    Task<List<QueuedApplication>> GetAllAsync(CancellationToken ct = default);
    Task<QueuedApplication?> GetNextQueuedAsync(Guid masterProfileId, CancellationToken ct = default);
    /// <summary>APP-11: next Queued row regardless of owning profile (rows carry their own stamp; different profiles interleave oldest-first instead of starving).</summary>
    Task<QueuedApplication?> GetNextQueuedAnyProfileAsync(CancellationToken ct = default);
    Task UpdateAsync(QueuedApplication item, CancellationToken ct = default);
    Task RemoveAsync(Guid id, CancellationToken ct = default);
    Task<bool> HasActiveKeyAsync(string postingKey, CancellationToken ct = default);
}

public class ApplicationQueueRepository : IApplicationQueueRepository
{
    private readonly IDbContextFactory<EnvoyDbContext> _factory;
    private readonly ILogger<ApplicationQueueRepository> _log;

    public ApplicationQueueRepository(IDbContextFactory<EnvoyDbContext> factory, ILogger<ApplicationQueueRepository> log)
    {
        _factory = factory;
        _log = log;
    }

    // Review fix (#6): Submitting IS active — the one-active-per-key /
    // one-active-per-company invariants must hold THROUGH the submit, not
    // stop the moment the submit click is launched (the old sets went blind
    // mid-submit and let a duplicate enqueue through).
    private static readonly QueueItemStatus[] ActiveStatuses =
        { QueueItemStatus.Queued, QueueItemStatus.Preparing, QueueItemStatus.AppReady, QueueItemStatus.Submitting };

    public async Task<bool> HasActiveKeyAsync(string postingKey, CancellationToken ct = default)
    {
        using var db = _factory.CreateDbContext();
        return await db.QueuedApplications
            .AnyAsync(q => q.PostingKey == postingKey && ActiveStatuses.Contains(q.Status), ct);
    }

    public async Task<bool> AddAsync(QueuedApplication item, CancellationToken ct = default)
    {
        if (await HasActiveKeyAsync(item.PostingKey, ct))
        {
            _log.LogInformation("Queue add skipped: {Key} is already active in the queue", item.PostingKey);
            return false;
        }

        using var db = _factory.CreateDbContext();
        db.QueuedApplications.Add(item);
        await db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<List<QueuedApplication>> GetAllAsync(CancellationToken ct = default)
    {
        using var db = _factory.CreateDbContext();
        return await db.QueuedApplications
            .OrderBy(q => q.Status == QueueItemStatus.Preparing ? 0 : 1)
            .ThenBy(q => q.CreatedAt)
            .ToListAsync(ct);
    }

    public async Task<QueuedApplication?> GetNextQueuedAsync(Guid masterProfileId, CancellationToken ct = default)
    {
        using var db = _factory.CreateDbContext();
        return await db.QueuedApplications
            .Where(q => q.MasterProfileId == masterProfileId && q.Status == QueueItemStatus.Queued)
            .OrderBy(q => q.CreatedAt)
            .FirstOrDefaultAsync(ct);
    }

    /// <summary>Next Queued row for any profile — the stamps travel with the rows,
    /// so one worker tailors for whichever profile each row was queued with.</summary>
    public async Task<QueuedApplication?> GetNextQueuedAnyProfileAsync(CancellationToken ct = default)
    {
        using var db = _factory.CreateDbContext();
        return await db.QueuedApplications
            .Where(q => q.Status == QueueItemStatus.Queued)
            .OrderBy(q => q.CreatedAt)
            .FirstOrDefaultAsync(ct);
    }

    public async Task UpdateAsync(QueuedApplication item, CancellationToken ct = default)
    {
        // Every persisted queue change is a real transition; stamp it so the
        // day-scoped accounting (tray "sent today", daily cap on submits) is
        // truthful even for rows queued the day before.
        item.UpdatedAt = DateTime.UtcNow;

        using var db = _factory.CreateDbContext();
        var tracked = await db.QueuedApplications.FirstOrDefaultAsync(q => q.Id == item.Id, ct);
        if (tracked == null) return;

        db.Entry(tracked).CurrentValues.SetValues(item);
        await db.SaveChangesAsync(ct);
    }

    public async Task RemoveAsync(Guid id, CancellationToken ct = default)
    {
        using var db = _factory.CreateDbContext();
        var item = await db.QueuedApplications.FirstOrDefaultAsync(q => q.Id == id, ct);
        if (item != null)
        {
            db.QueuedApplications.Remove(item);
            await db.SaveChangesAsync(ct);
        }
    }
}

public class JobEventRepository : IJobEventRepository
{
    private readonly IDbContextFactory<EnvoyDbContext> _factory;
    private readonly ILogger<JobEventRepository> _log;

    public JobEventRepository(IDbContextFactory<EnvoyDbContext> factory, ILogger<JobEventRepository> log)
    {
        _factory = factory;
        _log = log;
    }

    public async Task AddAsync(JobEvent jobEvent, CancellationToken ct = default)
    {
        using var db = _factory.CreateDbContext();
        db.JobEvents.Add(jobEvent);
        await db.SaveChangesAsync(ct);
    }

    public async Task<List<JobEvent>> GetAllAsync(CancellationToken ct = default)
    {
        using var db = _factory.CreateDbContext();
        return await db.JobEvents
            .AsNoTracking()
            .OrderByDescending(e => e.OccurredAt)
            .ToListAsync(ct);
    }

    public async Task<int> CountByTypeAsync(JobEventType type, CancellationToken ct = default)
    {
        using var db = _factory.CreateDbContext();
        return await db.JobEvents
            .AsNoTracking()
            .CountAsync(e => e.Type == type, ct);
    }

    // Sightings are deduplicated per posting per UTC day: re-running the same
    // search minutes later must not inflate the ledger, while a listing seen
    // again on a later day lands as a new row — that day-by-day trail is the
    // history the repost-frequency signal wants. Non-Sighted events in the
    // batch are ignored. Returns the number of rows actually inserted.
    public async Task<int> RecordSightingsAsync(IReadOnlyList<JobEvent> sightings, CancellationToken ct = default)
    {
        if (sightings.Count == 0) return 0;

        using var db = _factory.CreateDbContext();
        var dayStart = DateTime.UtcNow.Date;
        var seenToday = (await db.JobEvents
            .AsNoTracking()
            .Where(e => e.Type == JobEventType.Sighted && e.OccurredAt >= dayStart)
            .Select(e => e.PostingKey)
            .ToListAsync(ct)).ToHashSet();

        var fresh = new List<JobEvent>();
        foreach (var sighting in sightings)
        {
            if (sighting.Type == JobEventType.Sighted && seenToday.Add(sighting.PostingKey))
                fresh.Add(sighting);
        }

        if (fresh.Count == 0) return 0;
        db.JobEvents.AddRange(fresh);
        await db.SaveChangesAsync(ct);
        return fresh.Count;
    }
}
