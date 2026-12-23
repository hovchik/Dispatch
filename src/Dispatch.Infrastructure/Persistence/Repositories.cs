using System.Runtime.CompilerServices;
using Dispatch.Application.Abstractions;
using Dispatch.Domain;
using Microsoft.EntityFrameworkCore;

namespace Dispatch.Infrastructure.Persistence;

// Repositories create a short-lived DbContext per operation: the recommended pattern for
// desktop apps, where a long-lived context would accumulate tracked entities and stale state.

internal static class DbContextFactoryExtensions
{
    /// <summary>
    /// Opens a context and carries on off the caller's (UI) thread. SQLite's async methods really run synchronously, so a
    /// load awaited on the UI thread would freeze the window until it is done. Small writes stay on the caller's thread:
    /// that keeps them in the order the user made them, and the objects they save are still being edited there.
    /// </summary>
    public static ConfiguredTaskAwaitable<DispatchDbContext> CreateOffUiThread(this IDbContextFactory<DispatchDbContext> factory, CancellationToken ct) =>
        factory.CreateDbContextAsync(ct).ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
}

/// <summary>Encrypts / decrypts the values of variables marked secret, when a protector is configured.</summary>
internal static class SecretVariables
{
    /// <param name="stored">The variables now in the database: a secret we could not decrypt was loaded as empty and must not be overwritten by that.</param>
    public static List<KeyValueItem> Protect(IEnumerable<KeyValueItem> variables, ISecretProtector? protector, List<KeyValueItem>? stored = null) =>
        variables.Select(v =>
        {
            var copy = v.Clone();
            // shortcut: matched by name, so renaming a secret that cannot be decrypted still loses it; give variables ids if that matters.
            if (protector is not null && v.IsSecret)
                copy.Value = v.Value.Length > 0
                    ? protector.Protect(v.Value)
                    : stored?.FirstOrDefault(s => s.IsSecret && s.Key == v.Key && Unprotect(s.Value, protector) is null)?.Value ?? "";
            return copy;
        }).ToList();

    /// <summary>Null when the value was encrypted with a key we don't have (e.g. copied from another machine, or a locked keychain).</summary>
    public static string? Unprotect(string value, ISecretProtector protector)
    {
        try
        {
            return protector.Unprotect(value);
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or FormatException)
        {
            return null;
        }
    }

    public static void Unprotect(List<KeyValueItem> variables, ISecretProtector? protector)
    {
        if (protector is null)
            return;
        foreach (var v in variables.Where(v => v.IsSecret))
            v.Value = Unprotect(v.Value, protector) ?? "";
    }
}

public sealed class CollectionRepository(IDbContextFactory<DispatchDbContext> factory, ISecretProtector? secrets = null) : ICollectionRepository
{
    public async Task<IReadOnlyList<RequestCollection>> GetAllAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateOffUiThread(ct);
        var collections = await db.Collections
            .AsNoTracking()
            .Include(c => c.Requests)
            .OrderBy(c => c.SortOrder).ThenBy(c => c.CreatedAt)
            .ToListAsync(ct);

        foreach (var c in collections)
        {
            c.Requests = c.Requests.OrderBy(r => r.SortOrder).ThenBy(r => r.Name).ToList();
            SecretVariables.Unprotect(c.Variables, secrets);
        }
        return collections;
    }

    public async Task AddAsync(RequestCollection collection, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        collection.SortOrder = (await db.Collections.MaxAsync(c => (int?)c.SortOrder, ct) ?? -1) + 1;
        var plainVariables = collection.Variables;
        collection.Variables = SecretVariables.Protect(plainVariables, secrets);
        try
        {
            db.Collections.Add(collection);
            await db.SaveChangesAsync(ct);
        }
        finally
        {
            collection.Variables = plainVariables;
        }
    }

    public async Task RenameAsync(Guid collectionId, string name, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await db.Collections
            .Where(c => c.Id == collectionId)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.Name, name), ct);
    }

    public async Task UpdateAsync(RequestCollection collection, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var existing = await db.Collections.FirstOrDefaultAsync(c => c.Id == collection.Id, ct)
                       ?? throw new InvalidOperationException("Collection not found.");
        existing.Name = collection.Name;
        existing.Description = collection.Description;
        existing.Variables = SecretVariables.Protect(collection.Variables, secrets, existing.Variables);
        existing.SpecLocation = collection.SpecLocation;
        await db.SaveChangesAsync(ct);
    }

    public async Task DeleteAsync(Guid collectionId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Requests.Where(r => r.CollectionId == collectionId).ExecuteDeleteAsync(ct);
        // Flows and monitors are only reachable through their collection.
        await db.Flows.Where(f => f.CollectionId == collectionId).ExecuteDeleteAsync(ct);
        var monitors = db.Monitors.Where(m => m.CollectionId == collectionId);
        await db.MonitorRuns.Where(r => monitors.Any(m => m.Id == r.MonitorId)).ExecuteDeleteAsync(ct);
        await monitors.ExecuteDeleteAsync(ct);
        await db.Collections.Where(c => c.Id == collectionId).ExecuteDeleteAsync(ct);
        await tx.CommitAsync(ct);
    }

    public async Task SaveRequestAsync(ApiRequest request, CancellationToken ct = default)
    {
        if (request.CollectionId is null)
            throw new InvalidOperationException("A request must belong to a collection to be saved.");

        await using var db = await factory.CreateDbContextAsync(ct);
        request.UpdatedAt = DateTimeOffset.UtcNow;

        var exists = await db.Requests.AnyAsync(r => r.Id == request.Id, ct);
        if (exists)
        {
            db.Requests.Update(request);
        }
        else
        {
            request.SortOrder = (await db.Requests
                .Where(r => r.CollectionId == request.CollectionId)
                .MaxAsync(r => (int?)r.SortOrder, ct) ?? -1) + 1;
            db.Requests.Add(request);
        }
        await db.SaveChangesAsync(ct);
    }

    public async Task DeleteRequestAsync(Guid requestId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await db.Requests.Where(r => r.Id == requestId).ExecuteDeleteAsync(ct);
    }
}

public sealed class EnvironmentRepository(IDbContextFactory<DispatchDbContext> factory, ISecretProtector? secrets = null) : IEnvironmentRepository
{
    public async Task<IReadOnlyList<ApiEnvironment>> GetAllAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateOffUiThread(ct);
        var environments = await db.Environments.AsNoTracking().OrderBy(e => e.Name).ToListAsync(ct);
        foreach (var environment in environments)
            SecretVariables.Unprotect(environment.Variables, secrets);
        return environments;
    }

    public async Task SaveAsync(ApiEnvironment environment, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var existing = await db.Environments.AsNoTracking().FirstOrDefaultAsync(e => e.Id == environment.Id, ct);
        // Store an encrypted copy; the caller keeps working with plain values.
        var stored = new ApiEnvironment
        {
            Id = environment.Id,
            Name = environment.Name,
            Variables = SecretVariables.Protect(environment.Variables, secrets, existing?.Variables)
        };
        if (existing is not null)
            db.Environments.Update(stored);
        else
            db.Environments.Add(stored);
        await db.SaveChangesAsync(ct);
    }

    public async Task DeleteAsync(Guid environmentId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await db.Environments.Where(e => e.Id == environmentId).ExecuteDeleteAsync(ct);
    }
}

public sealed class HistoryRepository(IDbContextFactory<DispatchDbContext> factory) : IHistoryRepository
{
    /// <summary>Oldest entries beyond this count are pruned on insert.</summary>
    public const int MaxEntries = 500;

    public async Task<IReadOnlyList<HistorySummary>> GetSummariesAsync(int take, CancellationToken ct = default)
    {
        await using var db = await factory.CreateOffUiThread(ct);
        return await db.History.AsNoTracking()
            .OrderByDescending(h => h.Timestamp)
            .Take(take)
            .Select(h => new HistorySummary(h.Id, h.Timestamp, h.Kind, h.Method, h.Url, h.StatusCode, h.ElapsedMs, h.Request, h.Response != null))
            .ToListAsync(ct);
    }

    public async Task<HistoryEntry?> GetAsync(Guid entryId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateOffUiThread(ct);
        return await db.History.AsNoTracking().FirstOrDefaultAsync(h => h.Id == entryId, ct);
    }

    public async Task<IReadOnlyList<HistoryEntry>> GetRecentAsync(int take, CancellationToken ct = default)
    {
        await using var db = await factory.CreateOffUiThread(ct);
        return await db.History.AsNoTracking()
            .OrderByDescending(h => h.Timestamp)
            .Take(take)
            .ToListAsync(ct);
    }

    public async Task AddAsync(HistoryEntry entry, CancellationToken ct = default)
    {
        await using var db = await factory.CreateOffUiThread(ct);
        db.History.Add(entry);
        await db.SaveChangesAsync(ct);

        var stale = db.History.OrderByDescending(h => h.Timestamp).Skip(MaxEntries).Select(h => h.Id);
        await db.History.Where(h => stale.Contains(h.Id)).ExecuteDeleteAsync(ct);
    }

    public async Task DeleteAsync(Guid entryId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await db.History.Where(h => h.Id == entryId).ExecuteDeleteAsync(ct);
    }

    public async Task ClearAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await db.History.ExecuteDeleteAsync(ct);
    }
}

public sealed class FlowRepository(IDbContextFactory<DispatchDbContext> factory) : IFlowRepository
{
    public async Task<IReadOnlyList<TestFlow>> GetAllAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateOffUiThread(ct);
        return await db.Flows.AsNoTracking().OrderBy(f => f.SortOrder).ThenBy(f => f.Name).ToListAsync(ct);
    }

    public async Task SaveAsync(TestFlow flow, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        flow.UpdatedAt = DateTimeOffset.UtcNow;
        if (await db.Flows.AnyAsync(f => f.Id == flow.Id, ct))
            db.Flows.Update(flow);
        else
        {
            flow.SortOrder = (await db.Flows.MaxAsync(f => (int?)f.SortOrder, ct) ?? -1) + 1;
            db.Flows.Add(flow);
        }
        await db.SaveChangesAsync(ct);
    }

    public async Task DeleteAsync(Guid flowId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await db.Flows.Where(f => f.Id == flowId).ExecuteDeleteAsync(ct);
    }
}

public sealed class MonitorRepository(IDbContextFactory<DispatchDbContext> factory, ISecretProtector? secrets = null) : IMonitorRepository
{
    public const int MaxRunsPerMonitor = 200;

    public async Task<IReadOnlyList<MonitorDefinition>> GetAllAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateOffUiThread(ct);
        var monitors = await db.Monitors.AsNoTracking().OrderBy(m => m.Name).ToListAsync(ct);
        if (secrets is not null)
            foreach (var m in monitors)
                foreach (var alert in m.Alerts)
                    alert.SmtpPassword = SecretVariables.Unprotect(alert.SmtpPassword, secrets) ?? "";
        return monitors;
    }

    public async Task SaveAsync(MonitorDefinition monitor, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var existing = await db.Monitors.AsNoTracking().FirstOrDefaultAsync(m => m.Id == monitor.Id, ct);
        var stored = monitor.Clone();
        if (secrets is not null)
            foreach (var alert in stored.Alerts)
                alert.SmtpPassword = alert.SmtpPassword.Length > 0
                    ? secrets.Protect(alert.SmtpPassword)
                    : existing?.Alerts.FirstOrDefault(a => a.SmtpHost == alert.SmtpHost && a.SmtpUser == alert.SmtpUser
                                                           && SecretVariables.Unprotect(a.SmtpPassword, secrets) is null)?.SmtpPassword ?? "";
        if (existing is not null)
            db.Monitors.Update(stored);
        else
            db.Monitors.Add(stored);
        await db.SaveChangesAsync(ct);
    }

    public async Task DeleteAsync(Guid monitorId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await db.MonitorRuns.Where(r => r.MonitorId == monitorId).ExecuteDeleteAsync(ct);
        await db.Monitors.Where(m => m.Id == monitorId).ExecuteDeleteAsync(ct);
    }

    public async Task AddRunAsync(MonitorRun run, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        db.MonitorRuns.Add(run);
        await db.SaveChangesAsync(ct);
        var stale = db.MonitorRuns.Where(r => r.MonitorId == run.MonitorId)
            .OrderByDescending(r => r.StartedAt).Skip(MaxRunsPerMonitor).Select(r => r.Id);
        await db.MonitorRuns.Where(r => stale.Contains(r.Id)).ExecuteDeleteAsync(ct);
    }

    public async Task<IReadOnlyList<MonitorRun>> GetRunsAsync(Guid monitorId, int take, CancellationToken ct = default)
    {
        await using var db = await factory.CreateOffUiThread(ct);
        return await db.MonitorRuns.AsNoTracking().Where(r => r.MonitorId == monitorId)
            .OrderByDescending(r => r.StartedAt).Take(take).ToListAsync(ct);
    }
}

public sealed class SettingsRepository(IDbContextFactory<DispatchDbContext> factory) : ISettingsRepository
{
    public async Task<string?> GetAsync(string key, CancellationToken ct = default)
    {
        await using var db = await factory.CreateOffUiThread(ct);
        return await db.Settings.Where(s => s.Key == key).Select(s => s.Value).FirstOrDefaultAsync(ct);
    }

    public async Task SetAsync(string key, string? value, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        // One statement: a find-then-insert lets two writers of a new key (theme toggles, cookie saves) both insert,
        // and the second fails on the primary key, losing its value.
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO \"Settings\" (\"Key\", \"Value\") VALUES ({key}, {value}) ON CONFLICT(\"Key\") DO UPDATE SET \"Value\" = excluded.\"Value\"", ct);
    }
}
