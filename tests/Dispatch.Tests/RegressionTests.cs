using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Dispatch.Application.Interop;
using Dispatch.Application.Monitoring;
using Dispatch.Application.Requests;
using Dispatch.Application.Running;
using Dispatch.Application.Sync;
using Dispatch.Application.Webhooks;
using Dispatch.Domain;
using Dispatch.Infrastructure.Http;
using Dispatch.Infrastructure.Interop;
using Dispatch.Infrastructure.Mock;
using Dispatch.Infrastructure.Persistence;
using Dispatch.Infrastructure.Security;
using Dispatch.Infrastructure.Sync;
using Dispatch.Infrastructure.Webhooks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace Dispatch.Tests;

/// <summary>Data that used to be lost: requests moved between collections by a sync, and secrets that could not be decrypted.</summary>
public sealed class DataLossTests : IAsyncLifetime
{
    private readonly string _root = Cli.TempDir();
    private DbFactory _factory = null!;

    public async Task InitializeAsync()
    {
        _factory = new DbFactory(Path.Combine(_root, "test.db"));
        await new DatabaseInitializer(_factory).InitializeAsync();
    }

    public Task DisposeAsync()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_root, true);
        return Task.CompletedTask;
    }

    [Fact]
    public async Task A_request_file_copied_from_another_synced_collection_becomes_a_copy()
    {
        var repository = new CollectionRepository(_factory);
        var sync = new FolderSyncService(repository, Path.Combine(_root, "state"));
        var a = new RequestCollection { Name = "A" };
        var b = new RequestCollection { Name = "B" };
        await repository.AddAsync(a);
        await repository.AddAsync(b);
        await repository.SaveRequestAsync(new ApiRequest { Name = "List", Url = "https://x/list", CollectionId = a.Id });
        var (folderA, folderB) = (Path.Combine(_root, "a"), Path.Combine(_root, "b"));
        await sync.SyncAsync(a.Id, folderA);
        await sync.SyncAsync(b.Id, folderB);
        File.Copy(Path.Combine(folderA, "000-list.request.json"), Path.Combine(folderB, "000-list.request.json"));

        await sync.SyncAsync(b.Id, folderB);
        var again = await sync.SyncAsync(b.Id, folderB);
        await sync.SyncAsync(a.Id, folderA);

        Assert.True(again.InSync, again.Summary);
        var saved = await repository.GetAllAsync();
        var inA = Assert.Single(saved.Single(c => c.Id == a.Id).Requests);
        var inB = Assert.Single(saved.Single(c => c.Id == b.Id).Requests);
        Assert.NotEqual(inA.Id, inB.Id);
        Assert.True(File.Exists(Path.Combine(folderA, "000-list.request.json")));

        // The recorded state knows the copy by its new id, so deleting it in the app deletes the file instead of bringing it back.
        await repository.DeleteRequestAsync(inB.Id);
        await sync.SyncAsync(b.Id, folderB);
        Assert.Empty((await repository.GetAllAsync()).Single(c => c.Id == b.Id).Requests);
    }

    [Fact]
    public async Task Secrets_that_cannot_be_decrypted_survive_a_save()
    {
        var good = new SecretProtector(() => Enumerable.Repeat((byte)7, 32).ToArray());
        var wrong = new SecretProtector(() => new byte[32]);
        var environment = new ApiEnvironment { Name = "Prod", Variables = [new("pw", "hunter2") { IsSecret = true }, new("other", "old") { IsSecret = true }] };
        var collection = new RequestCollection { Name = "C", Variables = [new("pw", "hunter2") { IsSecret = true }] };
        var monitor = new MonitorDefinition { Name = "M", Alerts = [new AlertTarget { Channel = AlertChannel.Email, Target = "a@x", SmtpHost = "smtp", SmtpPassword = "hunter2" }] };
        await new EnvironmentRepository(_factory, good).SaveAsync(environment);
        await new CollectionRepository(_factory, good).AddAsync(collection);
        await new MonitorRepository(_factory, good).SaveAsync(monitor);

        // Load and save with another key, changing something else.
        var environments = new EnvironmentRepository(_factory, wrong);
        var loaded = (await environments.GetAllAsync()).Single(e => e.Id == environment.Id);
        Assert.Equal("", loaded.Variables[0].Value);
        loaded.Name = "Renamed";
        loaded.Variables[1].Value = "typed again";
        await environments.SaveAsync(loaded);
        var collections = new CollectionRepository(_factory, wrong);
        await collections.UpdateAsync((await collections.GetAllAsync()).Single(c => c.Id == collection.Id));
        var monitors = new MonitorRepository(_factory, wrong);
        await monitors.SaveAsync((await monitors.GetAllAsync()).Single());

        Assert.Equal("hunter2", (await new EnvironmentRepository(_factory, good).GetAllAsync()).Single(e => e.Id == environment.Id).Variables[0].Value);
        Assert.Equal("typed again", (await environments.GetAllAsync()).Single(e => e.Id == environment.Id).Variables[1].Value);
        Assert.Equal("hunter2", (await new CollectionRepository(_factory, good).GetAllAsync()).Single(c => c.Id == collection.Id).Variables[0].Value);
        Assert.Equal("hunter2", (await new MonitorRepository(_factory, good).GetAllAsync()).Single().Alerts[0].SmtpPassword);
    }

    [Fact]
    public async Task A_readable_secret_can_still_be_cleared()
    {
        var repository = new EnvironmentRepository(_factory, new SecretProtector(() => new byte[32]));
        var environment = new ApiEnvironment { Name = "E", Variables = [new("pw", "x") { IsSecret = true }] };
        await repository.SaveAsync(environment);
        environment.Variables[0].Value = "";
        await repository.SaveAsync(environment);
        Assert.Equal("", (await repository.GetAllAsync()).Single(e => e.Id == environment.Id).Variables[0].Value);
    }

    [Fact]
    public async Task Sync_warns_when_it_writes_a_literal_credential_to_the_folder()
    {
        var repository = new CollectionRepository(_factory);
        var sync = new FolderSyncService(repository, Path.Combine(_root, "state"));
        var collection = new RequestCollection { Name = "A" };
        await repository.AddAsync(collection);
        await repository.SaveRequestAsync(new ApiRequest
        {
            Name = "List", Url = "https://x/list", CollectionId = collection.Id,
            Auth = new AuthSettings { Mode = AuthMode.Basic, Username = "ann", Password = "correct-horse" }
        });

        var first = await sync.SyncAsync(collection.Id, Path.Combine(_root, "a"));
        var second = await sync.SyncAsync(collection.Id, Path.Combine(_root, "a"));

        var warning = Assert.Single(first.Warnings);
        Assert.Contains("List", warning);
        Assert.Contains("Password", warning);
        Assert.DoesNotContain("correct-horse", warning);
        Assert.Empty(second.Warnings); // nothing written, nothing to repeat
    }

    private sealed class DbFactory(string path) : IDbContextFactory<DispatchDbContext>
    {
        public DispatchDbContext CreateDbContext() =>
            new(new DbContextOptionsBuilder<DispatchDbContext>().UseSqlite($"Data Source={path};Pooling=False").Options);
    }
}

[Collection("Console")]
public sealed class CliDataLossTests
{
    [Fact]
    public async Task Update_snapshots_refuses_to_rewrite_a_folder_with_an_unreadable_request()
    {
        await using var server = await TestServer.StartAsync(app => app.MapGet("/user", () => Results.Json(new { id = 1 })));
        var dir = Cli.TempDir();
        var folder = Path.Combine(dir, "repo");
        DispatchFormat.ExportFolder(new RequestCollection
        {
            Name = "Snap",
            Requests =
            [
                new ApiRequest { Name = "user", Url = server.BaseUrl + "/user", Assertions = [new Assertion { Source = ValueSource.Snapshot }] },
                new ApiRequest { Name = "other", Url = server.BaseUrl + "/user", SortOrder = 1 }
            ]
        }, folder);
        var conflicted = Path.Combine(folder, "001-other.request.json");
        await File.WriteAllTextAsync(conflicted, "<<<<<<< HEAD\n{}\n=======\n{}\n>>>>>>> branch\n");

        var (exit, output) = await Cli.RunAsync("run", folder, "--db", Path.Combine(dir, "db.sqlite"), "--no-color", "--update-snapshots");

        Assert.Equal(2, exit);
        Assert.Contains("001-other.request.json", output);
        Assert.StartsWith("<<<<<<<", await File.ReadAllTextAsync(conflicted));
    }

    [Fact]
    public async Task Export_to_a_folder_with_an_unreadable_request_changes_nothing()
    {
        var dir = Cli.TempDir();
        var source = Path.Combine(dir, "api.dispatch.json");
        await File.WriteAllTextAsync(source, DispatchFormat.ExportCollection(new RequestCollection { Name = "Api", Requests = [new ApiRequest { Name = "List", Url = "https://x" }] }));
        var folder = Directory.CreateDirectory(Path.Combine(dir, "out")).FullName;
        var conflicted = Path.Combine(folder, "007-mine.request.json");
        await File.WriteAllTextAsync(conflicted, "<<<<<<< HEAD");

        var (exit, output) = await Cli.RunAsync("export", source, "--format", "folder", "--out", folder, "--db", Path.Combine(dir, "db.sqlite"));

        Assert.Equal(2, exit);
        Assert.Contains("007-mine.request.json", output);
        Assert.Equal([conflicted], Directory.GetFiles(folder));
    }

    [Fact]
    public async Task Export_warns_about_a_literal_credential()
    {
        var dir = Cli.TempDir();
        var source = Path.Combine(dir, "api.dispatch.json");
        await File.WriteAllTextAsync(source, DispatchFormat.ExportCollection(new RequestCollection
        {
            Name = "Api",
            Requests = [new ApiRequest { Name = "List", Url = "https://x", Auth = new AuthSettings { Mode = AuthMode.Bearer, Token = "correct-horse" } }]
        }));

        var (exit, output) = await Cli.RunAsync("export", source, "--format", "folder", "--out", Path.Combine(dir, "out"), "--db", Path.Combine(dir, "db.sqlite"));

        Assert.Equal(0, exit);
        Assert.Contains("warning: List: Auth Token is a literal value", output);
        Assert.DoesNotContain("correct-horse", output);
    }
}

public sealed class HttpRegressionTests : IDisposable
{
    private readonly HttpClientPool _pool = new();

    public void Dispose() => _pool.Dispose();

    [Theory]
    [InlineData("POST", 303, 307, "GET", "")]
    [InlineData("POST", 307, 307, "POST", "x")]
    [InlineData("POST", 301, 308, "GET", "")]
    [InlineData("DELETE", 301, 302, "DELETE", "")]
    [InlineData("DELETE", 303, 307, "GET", "")]
    [InlineData("HEAD", 303, 302, "HEAD", "")]
    public async Task Each_redirect_continues_from_the_previous_hop(string method, int first, int second, string expectedMethod, string expectedBody)
    {
        var last = "";
        await using var server = await TestServer.StartAsync(app => app.Run(async ctx =>
        {
            using var reader = new StreamReader(ctx.Request.Body);
            var body = await reader.ReadToEndAsync();
            switch (ctx.Request.Path)
            {
                case "/a": ctx.Response.StatusCode = first; ctx.Response.Headers.Location = "/b"; break;
                case "/b": ctx.Response.StatusCode = second; ctx.Response.Headers.Location = "/c"; break;
                default: last = $"{ctx.Request.Method}|{body}"; break;
            }
        }));
        var executor = new HttpProtocolExecutor(new RequestMessageBuilder(), new HttpRequestExecutor(_pool), new CookieJar());
        var request = new ApiRequest
        {
            Method = Enum.Parse<HttpVerb>(method, ignoreCase: true), Url = server.BaseUrl + "/a",
            Body = method == "POST" ? new RequestBody { Mode = BodyMode.Text, Content = "x" } : new RequestBody()
        };

        var response = await executor.SendAsync(request, CancellationToken.None);

        Assert.Equal(200, response.StatusCode);
        Assert.Equal($"{expectedMethod}|{expectedBody}", last);
    }

    [Fact]
    public async Task A_rejected_cookie_does_not_drop_the_others()
    {
        await using var server = await TestServer.StartAsync(app => app.MapGet("/", (HttpContext ctx) =>
        {
            ctx.Response.Headers.Append("Set-Cookie", "bad=1; Domain=other.example");
            ctx.Response.Headers.Append("Set-Cookie", "sid=2; Path=/; Expires=Wed, 01 Jan 2098 00:00:00 GMT");
            return "ok";
        }));
        var jar = new CookieJar();

        var response = await new HttpProtocolExecutor(new RequestMessageBuilder(), new HttpRequestExecutor(_pool), jar)
            .SendAsync(new ApiRequest { Url = server.BaseUrl + "/" }, CancellationToken.None);

        Assert.Equal(["sid"], jar.GetAll().Select(c => c.Name));
        Assert.Equal(2, response.Headers.Count(h => h.Name == "Set-Cookie"));
    }

    [Fact]
    public async Task Localhost_does_not_wait_for_the_address_nobody_listens_on()
    {
        await using var server = await TestServer.StartAsync(app => app.MapGet("/", () => "ok")); // IPv4 only

        var watch = Stopwatch.StartNew();
        var response = await new HttpRequestExecutor(_pool).ExecuteAsync(
            new HttpRequestMessage(HttpMethod.Get, server.BaseUrl.Replace("127.0.0.1", "localhost")), new RequestSettings(), CancellationToken.None);

        Assert.Equal(200, response.StatusCode);
        Assert.True(watch.ElapsedMilliseconds < 1500, $"took {watch.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task A_refused_connection_is_still_an_error_response()
    {
        var response = await new HttpRequestExecutor(_pool).ExecuteAsync(
            new HttpRequestMessage(HttpMethod.Get, $"http://localhost:{HttpProtocolExecutorTests.FreePort()}/"), new RequestSettings(), CancellationToken.None);

        Assert.False(response.HasResponse);
        Assert.StartsWith("Could not connect", response.Error);
    }

    [Fact]
    public async Task Mock_server_and_webhook_receiver_answer_on_every_loopback_address_they_advertise()
    {
        if (!Socket.OSSupportsIPv6)
            return;
        await using var mock = new MockServer();
        await mock.StartAsync([], new MockServerOptions { Port = HttpProtocolExecutorTests.FreePort() });
        await using var webhooks = new WebhookReceiver();
        await webhooks.StartAsync(new WebhookReceiverOptions { Port = HttpProtocolExecutorTests.FreePort() });
        using var client = new HttpClient();

        foreach (var url in new[] { mock.BaseUrl!, webhooks.BaseUrl! })
            foreach (var host in new[] { "127.0.0.1", "[::1]" })
                using (var response = await client.GetAsync($"http://{host}:{url.Port}/"))
                    Assert.NotNull(response);
    }

    [Fact]
    public async Task Servers_on_an_automatic_port_advertise_the_address_they_listen_on()
    {
        await using var webhooks = new WebhookReceiver();
        await webhooks.StartAsync(new WebhookReceiverOptions { Port = 0 });
        Assert.Equal("127.0.0.1", webhooks.BaseUrl!.Host);
    }
}

public sealed class MiscRegressionTests
{
    private sealed class FailingAlertSender(Exception error) : IAlertSender
    {
        public Task SendAsync(AlertTarget target, AlertMessage message, CancellationToken ct) => throw error;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // HttpClient reports its own timeout as a cancellation
    public async Task A_failed_alert_shows_in_the_run_summary(bool timeout)
    {
        var sender = new RequestSender([new FakeExecutor(_ => new ApiResponse { StatusCode = 200, Succeeded = true })], new NullHistory());
        var service = new MonitorService(new CollectionRunner(sender),
            new FailingAlertSender(timeout ? new TaskCanceledException("timed out") : new HttpRequestException("404 (Not Found)")));
        var monitor = new MonitorDefinition { Name = "M", Alerts = [new AlertTarget { Channel = AlertChannel.Slack, Trigger = AlertTrigger.EveryRun, Target = "https://hooks/x" }] };
        var context = new MonitorContext(new RequestCollection { Requests = [new ApiRequest { Name = "Ping", Url = "http://x" }] }, null);

        var run = await service.RunOnceAsync(monitor, context, null);

        Assert.True(run.Passed);
        Assert.Contains("Slack alert was not sent: " + (timeout ? "timed out" : "404 (Not Found)"), run.Summary);
    }

    [Fact]
    public void Yaml_aliases_cannot_multiply_without_limit()
    {
        var yaml = "a0: &a0 [x,x,x,x,x,x,x,x,x,x]\n" + string.Concat(Enumerable.Range(1, 6).Select(i =>
            $"a{i}: &a{i} [{string.Join(",", Enumerable.Repeat($"*a{i - 1}", 10))}]\n"));

        Assert.Throws<FormatException>(() => Yaml.ToJson(yaml));
        Assert.Equal("""{"a":[1,2],"b":[1,2]}""", Yaml.ToJson("a: &x [1, 2]\nb: *x")!.ToJsonString());
    }
}
