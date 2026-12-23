using System.Net;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Dispatch.Application.Abstractions;
using Dispatch.Application.Docs;
using Dispatch.Application.Interop;
using Dispatch.Application.Load;
using Dispatch.Application.Mock;
using Dispatch.Application.Requests;
using Dispatch.Application.Running;
using Dispatch.Application.Testing;
using Dispatch.Domain;
using Dispatch.Infrastructure.Http;
using Dispatch.Infrastructure.Persistence;
using Dispatch.Infrastructure.Protocols;
using Dispatch.Infrastructure.Protocols.Messaging;
using Dispatch.Infrastructure.Scripting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using MQTTnet.Server;
using ExecutionContext = Dispatch.Application.Abstractions.ExecutionContext;

namespace Dispatch.Tests;

/// <summary>Results that looked fine but were wrong: lost connections, undelivered messages, unanswered requests.</summary>
public sealed class HiddenFailureTests
{
    private static ApiRequest Amqp(string url, Action<AmqpSettings> set)
    {
        var request = new ApiRequest { Kind = RequestKind.Amqp, Url = url };
        request.Protocol.Amqp.ListenSeconds = 3;
        set(request.Protocol.Amqp);
        return request;
    }

    private static Task<ApiResponse> Run(IProtocolExecutor executor, ApiRequest request) =>
        executor.ExecuteAsync(request, new ExecutionContext(), CancellationToken.None);

    [Theory]
    [InlineData("orders", "created", true)]
    [InlineData("missing", "created", false)]
    [InlineData("orders", "nowhere", false)]
    public async Task Amqp_publish_succeeds_only_when_the_message_reached_a_queue(string exchange, string key, bool delivered)
    {
        using var broker = new AmqpTestServer();
        var response = await Run(new AmqpExecutor(), Amqp(broker.Url, s => { s.Mode = MessagingMode.Publish; s.Exchange = exchange; s.RoutingKey = key; s.Payload = "x"; }));
        Assert.True(delivered == response.IsSuccess, response.ReasonPhrase);
    }

    [Fact]
    public async Task Amqp_message_limit_leaves_the_rest_in_the_queue()
    {
        using var broker = new AmqpTestServer("a", "b", "c", "d", "e");
        var response = await Run(new AmqpExecutor(), Amqp(broker.Url, s => { s.Mode = MessagingMode.Subscribe; s.Queue = "q"; s.MaxMessages = 2; }));

        Assert.True(response.IsSuccess, response.ReasonPhrase);
        Assert.Equal(["a", "b"], response.Messages.Where(m => m.Direction == MessageDirection.Received).Select(m => m.Content));
        Assert.Equal(3, broker.Kept);
    }

    [Fact]
    public async Task Amqp_connection_lost_while_listening_is_a_failure()
    {
        using var broker = new AmqpTestServer { DropAfterConsume = true };
        var response = await Run(new AmqpExecutor(), Amqp(broker.Url, s => { s.Mode = MessagingMode.Subscribe; s.Queue = "q"; s.ListenSeconds = 20; }));
        Assert.False(response.IsSuccess);
        Assert.True(response.Elapsed < TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Mqtt_connection_lost_while_listening_is_a_failure()
    {
        var port = HttpProtocolExecutorTests.FreePort();
        using var broker = new MqttServerFactory().CreateMqttServer(new MqttServerOptionsBuilder().WithDefaultEndpoint().WithDefaultEndpointPort(port)
            .WithDefaultEndpointBoundIPAddress(IPAddress.Loopback).WithDefaultEndpointBoundIPV6Address(IPAddress.None).Build());
        await broker.StartAsync();
        var request = new ApiRequest { Kind = RequestKind.Mqtt, Url = $"mqtt://127.0.0.1:{port}" };
        request.Protocol.Mqtt = new MqttSettings { Mode = MessagingMode.Subscribe, Topic = "t", ListenSeconds = 20 };

        var listening = new TaskCompletionSource();
        var running = new MqttExecutor().ExecuteAsync(request, new ExecutionContext { Listening = () => listening.TrySetResult() }, CancellationToken.None);
        await listening.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await broker.StopAsync();

        var response = await running.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.False(response.IsSuccess);
    }

    [Fact]
    public async Task Kafka_publish_and_subscribe_fails_when_the_record_is_not_delivered()
    {
        var request = new ApiRequest { Kind = RequestKind.Kafka, Url = $"127.0.0.1:{HttpProtocolExecutorTests.FreePort()}" };
        request.Settings.TimeoutMs = 500;
        request.Protocol.Kafka = new KafkaSettings { Mode = MessagingMode.PublishAndSubscribe, Topic = "t", Payload = "x", ListenSeconds = 5 };
        Assert.False((await Run(new KafkaExecutor(), request)).IsSuccess);
    }

    [Theory]
    [InlineData(RequestKind.WebSocket)]
    [InlineData(RequestKind.Sse)]
    public async Task Stream_cut_off_by_the_server_is_a_failure(RequestKind kind)
    {
        await using var server = await TestServer.StartAsync(app =>
        {
            app.UseWebSockets();
            app.Run(async ctx =>
            {
                if (ctx.WebSockets.IsWebSocketRequest)
                    await ctx.WebSockets.AcceptWebSocketAsync();
                else
                {
                    ctx.Response.ContentType = "text/event-stream";
                    await ctx.Response.WriteAsync("data: 1\n\n");
                    await ctx.Response.Body.FlushAsync();
                }
                await Task.Delay(200);
                ctx.Abort();
            });
        });
        using var pool = new HttpClientPool();
        IProtocolExecutor executor = kind == RequestKind.Sse ? new SseExecutor(new RequestMessageBuilder(), pool)
            : new WebSocketExecutor(new WebSocketConnector(pool));

        var response = await Run(executor, new ApiRequest { Kind = kind, Url = server.BaseUrl });

        Assert.Contains(response.Messages, m => m.Direction == MessageDirection.Error);
        Assert.False(response.IsSuccess);
    }

    /// <summary>Answers the first requests at once and never answers the rest.</summary>
    private sealed class FreezingExecutor(int answered) : IProtocolExecutor
    {
        private int _count;
        public IReadOnlyCollection<RequestKind> Kinds { get; } = [RequestKind.Http];

        public async Task<ApiResponse> ExecuteAsync(ApiRequest request, ExecutionContext context, CancellationToken cancellationToken)
        {
            await Task.Delay(Interlocked.Increment(ref _count) <= answered ? 5 : 60_000, cancellationToken);
            return new ApiResponse { StatusCode = 200, Elapsed = TimeSpan.FromMilliseconds(5) };
        }
    }

    [Theory]
    [InlineData(20, "DEGRADED")]
    [InlineData(int.MaxValue, "PASSED")]
    public async Task Load_test_reports_requests_that_never_finished(int answered, string verdict)
    {
        var sender = new RequestSender([new FreezingExecutor(answered)], new NullHistory());
        var report = await new LoadTester(sender).RunAsync(new Application.Load.LoadOptions
        {
            Requests = [new ApiRequest { Name = "r", Url = "http://x" }], VirtualUsers = 4, Duration = TimeSpan.FromSeconds(2)
        });

        Assert.Equal(verdict, LoadReportWriter.Verdict(report));
        Assert.Equal(verdict != "PASSED", LoadReportWriter.Insights(report).Any(i => i.Text.Contains("still waiting")));
        if (verdict == "DEGRADED")
        {
            Assert.Equal(4, report.Unfinished);
            Assert.Contains("4 unfinished", report.ToText());
        }
    }

    [Fact]
    public void JUnit_report_survives_control_characters()
    {
        var report = new RunReport { Name = "Run\0" };
        report.Results.Add(new RequestRunResult(0, new ApiRequest { Name = "r\u0001" },
            new ApiResponse { StatusCode = 200, TestResults = [new TestResult("t\u0002", false, "Actual: \u001b[31mboom 😀")] }));

        var failure = XDocument.Parse(ReportWriters.JUnit(report)).Descendants("failure").Single();
        Assert.Contains("[31mboom 😀", failure.Value);
    }
}

public sealed class ImportAndExportAccuracyTests
{
    [Theory]
    [InlineData("curl -XPOST https://x/a", HttpVerb.Post, 0, true)]
    [InlineData("curl -sX PUT https://x/a", HttpVerb.Put, 0, true)]
    [InlineData("curl -sk https://x/a", HttpVerb.Get, 0, false)]
    [InlineData("curl -H'Accept: a' -skXDELETE https://x/a", HttpVerb.Delete, 1, false)]
    [InlineData("curl -D headers.txt https://x/a", HttpVerb.Get, 0, true)]
    public void Curl_joined_short_options(string command, HttpVerb method, int headers, bool verify)
    {
        var request = Curl.Parse(command);
        Assert.Equal(("https://x/a", method, headers, verify), (request.Url, request.Method, request.Headers.Count, request.Settings.VerifySsl));
    }

    [Theory]
    [InlineData("--digest -u bob:pw", AuthMode.Digest)]
    [InlineData("-u bob:pw --digest", AuthMode.Digest)]
    [InlineData("--ntlm -u bob:pw", AuthMode.Ntlm)]
    [InlineData("-u bob:pw", AuthMode.Basic)]
    public void Curl_keeps_the_login_type(string options, AuthMode mode)
    {
        var auth = Curl.Parse($"curl {options} https://x/a").Auth;
        Assert.Equal((mode, "bob", "pw"), (auth.Mode, auth.Username, auth.Password));
    }

    [Fact]
    public void Curl_copied_for_windows_cmd()
    {
        var request = Curl.Parse("curl ^\"https://x/a?b=1^&c=2^\" ^\r\n  -H ^\"accept: a^\" ^\r\n  --data-raw ^\"^{^\\^\"n^\\^\":1^}^\"");
        Assert.Equal("https://x/a?b=1&c=2", request.Url);
        Assert.Equal("accept", Assert.Single(request.Headers).Key);
        Assert.Equal("""{"n":1}""", request.Body.Content);
    }

    [Fact]
    public void Unsupported_methods_are_reported_instead_of_becoming_get()
    {
        Assert.Contains("PROPFIND", Assert.Throws<FormatException>(() => Curl.Parse("curl -X PROPFIND https://x/a")).Message);

        string[] exports =
        [
            """{"info":{"name":"c","schema":"getpostman.com"},"item":[{"name":"R","request":{"method":"PROPFIND","url":"https://x"}}]}""",
            """{"log":{"entries":[{"request":{"method":"PROPFIND","url":"https://x/a","headers":[]}}]}}""",
            """{"_type":"export","resources":[{"_id":"w","_type":"workspace","name":"W"},{"_id":"r","_type":"request","parentId":"w","name":"R","method":"PROPFIND","url":"https://x"}]}""",
            """{"type":"collection.insomnia.rest/5.0","name":"W","collection":[{"name":"R","method":"PROPFIND","url":"https://x"}]}""",
            """{"clientName":"Thunder Client","collectionName":"C","folders":[],"requests":[{"name":"R","method":"PROPFIND","url":"https://x"}]}""",
            """{"v":2,"name":"C","folders":[],"requests":[{"name":"R","method":"PROPFIND","endpoint":"https://x"}]}""",
            """{"name":"C","version":"1","items":[{"type":"http-request","name":"R","request":{"method":"PROPFIND","url":"https://x"}}]}""",
            "TRACE https://x/a"
        ];
        foreach (var export in exports)
            Assert.Contains(Dispatch.Infrastructure.Interop.Importer.ImportText(export).Warnings, w => w.Contains("PROPFIND") || w.Contains("TRACE"));
    }

    [Fact]
    public void Recorded_calls_with_an_unsupported_method_say_so()
    {
        Assert.Contains("PROPFIND", Application.Capture.CaptureConverter.ToRequest(new Application.Capture.CapturedExchange { Method = "PROPFIND", Url = "https://x/a" }).Description);
        Assert.Contains("PROPFIND", Application.Webhooks.WebhookReplay.ToRequest(new Application.Webhooks.ReceivedWebhook { Method = "PROPFIND", Path = "/a" }, "https://x").Description);
    }

    [Fact]
    public void Postman_path_variables_replace_whole_names_only()
    {
        var result = Postman.Import(JsonNode.Parse("""
            {"info":{"name":"c","schema":"getpostman.com"},"item":[{"name":"r","request":{"method":"GET","url":{
              "raw":"https://x/users/:id/items/:idItem?at=:id","variable":[{"key":"id","value":"$1"},{"key":"idItem","value":"9"}]}}}]}
            """)!);
        Assert.Equal("https://x/users/$1/items/9?at=$1", result.Collections[0].Requests[0].Url);
    }

    [Theory]
    [InlineData(CodeTarget.CSharp, "new(\"tag\", \"red\")", "new(\"tag\", \"blue\")")]
    [InlineData(CodeTarget.Python, "(\"tag\", \"red\")", "(\"tag\", \"blue\")")]
    [InlineData(CodeTarget.JavaScript, "[\"tag\", \"red\"]", "[\"tag\", \"blue\"]")]
    public void Generated_code_sends_repeated_form_fields(CodeTarget target, string first, string second)
    {
        var code = CodeGenerator.Generate(new ApiRequest
        {
            Method = HttpVerb.Post, Url = "https://x/a",
            Body = new RequestBody { Mode = BodyMode.FormUrlEncoded, FormFields = [new("tag", "red"), new("tag", "blue")] }
        }, target);
        Assert.Contains(first, code);
        Assert.Contains(second, code);
    }

    [Theory]
    [InlineData(CodeTarget.JavaScript, "body: fileInput.files[0]")]
    [InlineData(CodeTarget.Go, "os.Open(\"C:/a.bin\")")]
    public void Generated_code_sends_a_file_body(CodeTarget target, string expected) =>
        Assert.Contains(expected, CodeGenerator.Generate(new ApiRequest
        {
            Method = HttpVerb.Post, Url = "https://x/a", Body = new RequestBody { Mode = BodyMode.Binary, FilePath = "C:/a.bin" }
        }, target));

    [Fact]
    public void Generated_curl_keeps_digest_login_and_uses_the_head_option()
    {
        var digest = new ApiRequest { Url = "https://x/a", Auth = new AuthSettings { Mode = AuthMode.Digest, Username = "bob", Password = "p'w" } };
        var parsed = Curl.Parse(CodeGenerator.Generate(digest, CodeTarget.Curl)).Auth;
        Assert.Equal((AuthMode.Digest, "bob", "p'w"), (parsed.Mode, parsed.Username, parsed.Password));

        Assert.Equal("curl --head 'https://x/a'", CodeGenerator.Generate(new ApiRequest { Method = HttpVerb.Head, Url = "https://x/a" }, CodeTarget.Curl));
    }

    [Fact]
    public void Docs_never_print_credentials()
    {
        var collection = new RequestCollection
        {
            Name = "C",
            Requests =
            [
                new ApiRequest
                {
                    Name = "r", Url = "https://bob:LEAK1@x/a?api_key=LEAK2&page=2", QueryParams = [new("api_key", "LEAK2"), new("page", "2")],
                    Headers = [new("Authorization", "Bearer LEAK3"), new("Cookie", "sid=LEAK4"), new("X-Custom", "LEAK5") { IsSecret = true },
                        new("X-Api-Key", "{{key}}"), new("Accept", "text/plain")],
                    Method = HttpVerb.Post,
                    Body = new RequestBody { Mode = BodyMode.FormUrlEncoded, FormFields = [new("client_secret", "LEAK6"), new("name", "ann")] }
                }
            ]
        };
        foreach (var text in new[] { DocsGenerator.Html(collection), DocsGenerator.MarkdownText(collection) })
        {
            Assert.DoesNotContain("LEAK", text);
            Assert.Contains("{{key}}", text);
            Assert.Contains("text/plain", text);
            Assert.Contains("page=2", text);
        }
        Assert.Equal("Bearer LEAK3", collection.Requests[0].Headers[0].Value); // the collection itself is untouched
    }
}

public sealed class CheckAccuracyTests
{
    [Theory]
    [InlineData("$[?(@.price < 10)].n", "a")]
    [InlineData("$[?(@.price <= 10)].n", "a")]
    [InlineData("$[?(@.price > 1)].n", "a")]
    [InlineData("$[?(@.price != 5)].n", "b")]
    [InlineData("$[?(@.id == 9007199254740993)].n", "a")]
    [InlineData("$[?(@.price == 1e400)].n", "")]
    public void Json_filters(string path, string expected) =>
        Assert.Equal(expected, string.Join(",", JsonPath.Select(JsonNode.Parse(
            """[{"n":"a","price":5,"id":9007199254740993},{"n":"b","id":9007199254740992}]"""), path).Select(JsonPath.ToText)));

    [Theory]
    [InlineData("9007199254740993", AssertionOperator.Equals, "9007199254740992", false)]
    [InlineData("9007199254740993", AssertionOperator.Equals, "9007199254740993", true)]
    [InlineData("0.0000000001", AssertionOperator.Equals, "0", false)]
    [InlineData("0.30000000000000004", AssertionOperator.Equals, "0.3", true)]
    [InlineData("1234567890.12", AssertionOperator.Equals, "1234567890.13", false)]
    [InlineData("1.0", AssertionOperator.Equals, "1", true)]
    [InlineData("1e400", AssertionOperator.Equals, "1e400", true)]
    [InlineData("1e400", AssertionOperator.Equals, "1", false)]
    [InlineData("1", AssertionOperator.Equals, "1e400", false)]
    [InlineData("1e400", AssertionOperator.Equals, "2e400", false)]
    [InlineData("\"123\"", AssertionOperator.IsType, "string", true)]
    [InlineData("\"123\"", AssertionOperator.IsType, "number", false)]
    [InlineData("\"true\"", AssertionOperator.IsType, "boolean", false)]
    [InlineData("123", AssertionOperator.IsType, "integer", true)]
    [InlineData("1.5", AssertionOperator.IsType, "integer", false)]
    [InlineData("null", AssertionOperator.IsType, "null", true)]
    public async Task Value_checks(string json, AssertionOperator op, string expected, bool passes)
    {
        var assertion = new Assertion { Source = ValueSource.JsonPath, Path = "$.v", Operator = op, Expected = expected };
        var result = await new AssertionEvaluator().EvaluateAsync(assertion, new ApiRequest(),
            new ApiResponse { StatusCode = 200, Body = $$"""{"v":{{json}}}""" }, s => s, null, CancellationToken.None);
        Assert.True(passes == result.Passed, result.Message);
    }

    [Theory]
    [InlineData("1234567.89", """{"multipleOf":0.01}""", true)]
    [InlineData("1234567890.12", """{"multipleOf":0.01}""", true)]
    [InlineData("1234567.891", """{"multipleOf":0.01}""", false)]
    [InlineData("7", """{"multipleOf":2}""", false)]
    [InlineData("1e300", """{"multipleOf":10}""", true)]
    [InlineData("5", """{"multipleOf":1e-40}""", true)]
    [InlineData("""{"BAD":1}""", """{"propertyNames":{"pattern":"^[a-z]+$"}}""", false)]
    [InlineData("""{"good":1}""", """{"propertyNames":{"pattern":"^[a-z]+$"}}""", true)]
    [InlineData("""{"x":1}""", """{"unevaluatedProperties":false}""", false)]
    [InlineData("""{"x":1}""", """{"unevaluatedProperties":true}""", true)]
    [InlineData("""{"x":1}""", """{"not":{"unevaluatedProperties":false}}""", false)] // unknown stays unknown inside "not"
    [InlineData("[1]", """{"unevaluatedProperties":false}""", true)] // says nothing about arrays
    [InlineData("""{"unevaluatedProperties":false}""", """{"properties":{"unevaluatedProperties":{"type":"boolean"}}}""", true)] // only a name here
    public void Schema_rules(string instance, string schema, bool valid)
    {
        var errors = JsonSchemaValidator.Validate(instance, schema);
        Assert.True(valid == (errors.Count == 0), string.Join("; ", errors));
    }

    [Fact]
    public void Stateful_mock_gives_new_items_their_own_id()
    {
        static ApiRequest Route(HttpVerb method, string body) => new()
            { Method = method, Url = "http://h/pets", Examples = [new ResponseExample { StatusCode = 200, Body = body }] };
        var table = MockRouteTable.Build([Route(HttpVerb.Get, """[{"id":1,"name":"Rex"}]"""), Route(HttpVerb.Post, """{"id":1,"name":"x","status":"new"}""")]);
        var state = new MockState(table, (_, e) => e.Body);
        var none = new Dictionary<string, string>();
        MockReply Post(string body) => state.Handle("POST", table.Match("POST", "/pets", none, none, body)!, body)!;

        Assert.Equal(2, JsonNode.Parse(Post("""{"name":"Luna"}""").Body)!["id"]!.GetValue<int>());
        Assert.Equal(3, JsonNode.Parse(Post("""{"name":"Milo"}""").Body)!["id"]!.GetValue<int>());
        Assert.Equal(409, Post("""{"id":1,"name":"Again"}""").Status); // an id the caller chose is still a conflict
    }
}

[Collection("Console")]
public sealed class LeftoverDataTests : IDisposable
{
    private readonly string _root = Cli.TempDir();

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_root, true);
    }

    [Theory]
    [InlineData("run")]
    [InlineData("flow")]
    public async Task Save_env_also_saves_removed_variables(string command)
    {
        var db = Path.Combine(_root, "test.db");
        var factory = new DbFactory(db);
        await new DatabaseInitializer(factory).InitializeAsync();
        var environment = new ApiEnvironment { Name = "E", Variables = [new("tok", "old"), new("keep", "1")] };
        await new EnvironmentRepository(factory).SaveAsync(environment);
        await using var server = await TestServer.StartAsync(app => app.Run(ctx => ctx.Response.WriteAsync("ok")));
        var request = new ApiRequest { Name = "logout", Url = server.BaseUrl, PreRequestScript = "pm.environment.unset('tok');" };
        var collection = new RequestCollection { Name = "C", Requests = [request] };
        request.CollectionId = collection.Id;
        await new CollectionRepository(factory).AddAsync(collection);
        await new FlowRepository(factory).SaveAsync(new TestFlow
        {
            Name = "F", CollectionId = collection.Id, Steps = [new FlowStep { RequestId = request.Id }]
        });

        var (exit, output) = await Cli.RunAsync(command, "C", "--env", "E", "--save-env", "--db", db);

        Assert.True(exit == 0, output);
        Assert.Equal("keep", Assert.Single((await new EnvironmentRepository(factory).GetAllAsync()).Single(e => e.Name == "E").Variables).Key);
    }

    [Fact]
    public async Task Deleting_a_collection_deletes_its_flows_and_monitors_only()
    {
        var factory = new DbFactory(Path.Combine(_root, "test.db"));
        await new DatabaseInitializer(factory).InitializeAsync();
        var collections = new CollectionRepository(factory);
        var monitors = new MonitorRepository(factory);
        var flows = new FlowRepository(factory);
        var gone = new RequestCollection { Name = "Gone" };
        var kept = new RequestCollection { Name = "Kept" };
        foreach (var c in new[] { gone, kept })
        {
            await collections.AddAsync(c);
            await flows.SaveAsync(new TestFlow { Name = c.Name, CollectionId = c.Id });
            var monitor = new MonitorDefinition { Name = c.Name, CollectionId = c.Id };
            await monitors.SaveAsync(monitor);
            await monitors.AddRunAsync(new MonitorRun { MonitorId = monitor.Id });
        }

        await collections.DeleteAsync(gone.Id);

        Assert.Equal("Kept", Assert.Single(await flows.GetAllAsync()).Name);
        Assert.Equal("Kept", Assert.Single(await monitors.GetAllAsync()).Name);
        await using var db = factory.CreateDbContext();
        Assert.Equal(1, await db.MonitorRuns.CountAsync());
    }

    private sealed class DbFactory(string path) : IDbContextFactory<DispatchDbContext>
    {
        public DispatchDbContext CreateDbContext() =>
            new(new DbContextOptionsBuilder<DispatchDbContext>().UseSqlite($"Data Source={path};Pooling=False").Options);
    }
}
