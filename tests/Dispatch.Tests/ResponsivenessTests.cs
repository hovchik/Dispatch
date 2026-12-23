using System.Data.Common;
using Dispatch.Application.Abstractions;
using Dispatch.Domain;
using Dispatch.Infrastructure;
using Dispatch.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Dispatch.Tests;

/// <summary>SQLite's async methods run synchronously, so loading must leave the UI thread by itself or the window freezes.</summary>
public sealed class ResponsivenessTests : IDisposable
{
    private readonly string _root = Cli.TempDir();

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_root, true);
    }

    [Fact]
    public async Task Loading_does_not_run_sql_on_the_ui_thread()
    {
        var watch = new SqlOnUiThread();
        var factory = new DbFactory(Path.Combine(_root, "t.db"), watch);
        var history = new HistoryRepository(factory);
        var monitors = new MonitorRepository(factory);
        var loads = new (string Name, Func<Task> Run)[]
        {
            ("startup", () => new DatabaseInitializer(factory).InitializeAsync()),
            ("collections", () => new CollectionRepository(factory).GetAllAsync()),
            ("environments", () => new EnvironmentRepository(factory).GetAllAsync()),
            ("add history", () => history.AddAsync(new HistoryEntry { Url = "http://x" })),
            ("history", () => history.GetSummariesAsync(10)),
            ("history entry", () => history.GetAsync(Guid.NewGuid())),
            ("recent history", () => history.GetRecentAsync(10)),
            ("flows", () => new FlowRepository(factory).GetAllAsync()),
            ("monitors", () => monitors.GetAllAsync()),
            ("monitor runs", () => monitors.GetRunsAsync(Guid.NewGuid(), 10)),
            ("settings", () => new SettingsRepository(factory).GetAsync("theme"))
        };
        foreach (var (name, run) in loads)
        {
            watch.Reset();
            Task task;
            var before = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(new UiContext());
            try { task = run(); }
            finally { SynchronizationContext.SetSynchronizationContext(before); }
            await task;
            Assert.True(watch.Commands > 0, name);
            Assert.True(watch.OnUi == 0, $"{name} ran SQL on the UI thread");
        }
    }

    [Fact]
    public async Task Changes_made_while_the_database_is_being_created_wait_for_it()
    {
        await using var services = new ServiceCollection().AddDispatchCore(Path.Combine(_root, "new.db")).BuildServiceProvider();
        var collections = services.GetRequiredService<ICollectionRepository>();

        var startup = services.GetRequiredService<DatabaseInitializer>().InitializeAsync();
        await collections.AddAsync(new RequestCollection { Name = "Added at once" });
        await startup;

        Assert.Contains(await collections.GetAllAsync(), c => c.Name == "Added at once");
    }

    /// <summary>Stands for the UI thread: work posted back to it still counts as running on it.</summary>
    private sealed class UiContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) => ThreadPool.QueueUserWorkItem(_ =>
        {
            SetSynchronizationContext(this);
            try { d(state); }
            finally { SetSynchronizationContext(null); }
        });
    }

    private sealed class SqlOnUiThread : DbCommandInterceptor
    {
        public int Commands;
        public int OnUi;
        public void Reset() => Commands = OnUi = 0;

        public override DbCommand CommandCreated(CommandEndEventData eventData, DbCommand result)
        {
            Interlocked.Increment(ref Commands);
            if (SynchronizationContext.Current is UiContext)
                Interlocked.Increment(ref OnUi);
            return result;
        }
    }

    private sealed class DbFactory(string path, IInterceptor interceptor) : IDbContextFactory<DispatchDbContext>
    {
        public DispatchDbContext CreateDbContext() => new(new DbContextOptionsBuilder<DispatchDbContext>()
            .UseSqlite($"Data Source={path};Pooling=False").AddInterceptors(interceptor).Options);
    }
}
