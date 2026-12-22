using System.Text;
using Dispatch.Application.Interop;
using Dispatch.Application.Running;
using Dispatch.Domain;
using Dispatch.Infrastructure;
using Dispatch.Infrastructure.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Dispatch.Cli;

public static class Program
{
    public const int ExitOk = 0;
    public const int ExitTestsFailed = 1;
    public const int ExitError = 2;

    private const string Usage = """
        Dispatch CLI - run API collections from the terminal and CI.

        Usage:
          dispatch run <collection> [options]     Run a collection and report results
          dispatch import <file|url>              Import into the Dispatch app (Postman, OpenAPI, HAR, WSDL, .proto, ...)
          dispatch export <collection> [options]  Export a saved collection
          dispatch list                           List saved collections and environments
          dispatch mock <collection> [options]    Serve a collection's examples as a mock server
                                                  (--dynamic: fresh fake data from schemas, --stateful: CRUD memory)
          dispatch load <collection> [options]    Load test a collection (HTTP and streaming requests; --baseline base.json
                                                  --max-regression 10%, --save-baseline base.json, -r cli,html,json,csv)
          dispatch docs <collection> [options]    Generate API documentation (--format html|md, --out <file>)
          dispatch scan <collection> [options]    Security-test a collection you are authorised to test
          dispatch minimize <collection> [...]    Shrink a request to the parts its outcome depends on
                                                  (--request n, --match status|class|tests|body, --contains text)
          dispatch ratelimit <collection> [...]   Discover an endpoint's real rate limit (--request n, --expect-limit)
          dispatch paginate <collection> [...]    Walk a list endpoint's pages: duplicates, gaps, totals, loops (--request n,
                                                  --strategy auto|link|next|cursor|page|offset, --page-size n)
          dispatch idempotency <collection> [...] Check a request is safe to retry: same key, reused key, parallel
                                                  duplicates (--request n, --key-header h, --parallel n)
          dispatch cache <collection> [...]       Check HTTP caching: Cache-Control, Vary, ETag / 304 revalidation (--request n)
          dispatch impact <collection> [...]      What breaks because a response changed shape (--request n,
                                                  --baseline snapshot|example|file, --current file)
          dispatch laws <traffic.har|collection>  Infer API laws and anomalies from traffic (--runs n, --write,
                                                  --fail-on-anomaly)
          dispatch flow <collection> [--name n]   Run saved test flow(s) of a collection
          dispatch monitor [--once|--watch] [...]  Run scheduled monitors and send alerts
          dispatch capture [--port 8899] [...]     Record proxied traffic to a HAR or Dispatch collection
                                                  (--network 3g, or --latency 300ms --bandwidth 1mbps --loss 2%,
                                                  --insecure for servers with a self-signed certificate)
          dispatch fuzz-client [--port 8899] [...] Vary responses to an app through a proxy to find how it breaks
                                                  (--host h, --window 5s, --kinds NullField,EmptyArray,…, --duration 10m)
          dispatch lint <collection> [...]     Static checks: undefined/unused variables, hard-coded secrets, no assertions,
                                                  duplicates, stale examples (--fail-on warning, --disable DP008, -r cli,html,json)
          dispatch sync <collection> <folder>     Two-way sync between a saved collection and a git-friendly folder
                                                  (--watch, --resolve app|folder)
          dispatch coverage <spec> <source>       Score a collection, run.json or HAR against an OpenAPI spec (--run,
                                                  --min 80 gates CI)
          dispatch breaking <old> <new> [...]     Classify spec changes as breaking / non-breaking (--collection c lists
                                                  what breaks, --fail-on breaking|any|never)
          dispatch openapi <collection|traffic.har>  Generate an OpenAPI 3.0 spec from a collection, its history or a HAR
                                                  (-o api.yaml, --format yaml|json, --title, --server)
          dispatch scaffold <spec.yaml> [-o f]    Create tests from an OpenAPI spec: happy paths, schema checks, 4xx negatives
                                                  (--save puts them in the app)
          dispatch compare <collection> -e a -e b  Run against two environments or base URLs and diff every response
                                                  (--ignore $.timestamp, --fail-on-diff, -r cli,html,json)
          dispatch tls <host[:port]|collection>    Inspect TLS: chain, expiry, protocol, cipher, ALPN (--warn-days 21)
          dispatch webhooks [--port 9000] [...]    Receive and record webhooks locally (--out hooks.json, --expect n,
                                                  --path /hooks/orders, --duration 10m, --status 200)
          dispatch version

        <collection> is a file (Dispatch, Postman, Insomnia, Thunder Client, Hoppscotch, Bruno, HAR, OpenAPI, .http), a Dispatch or Bruno folder, a URL,
        or the name of a collection saved in the app.

        Run options:
          -e, --env <file|name>        Environment to use
          -d, --data <file.csv|json>   Data-driven run: one iteration per row
          -n, --iterations <n>         Number of iterations (default 1)
              --folder <name>          Only run requests in this folder (repeatable)
              --request <name>         Only run requests with this name (repeatable)
              --var <key=value>        Set a variable (repeatable; overrides the environment)
              --delay <ms>             Pause between requests
              --timeout <ms>           Default request timeout
              --bail                   Stop at the first failure
              --insecure               Don't verify TLS certificates
          -r, --reporter <list>        cli, junit, html, json (default cli)
          -o, --out <dir>              Where report files go (default ./dispatch-reports)
              --save-env               Write variables set during the run back to a saved environment
              --update-snapshots       Record the current responses as the new snapshots (and save them)
              --no-color               Plain console output
              --db <path>              Dispatch database (default: the desktop app's)

        Exit codes: 0 all passed, 1 some requests or tests failed, 2 usage or setup error.
        """;

    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            Console.WriteLine(Usage);
            return args.Length == 0 ? ExitError : ExitOk;
        }

        using var cancel = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cancel.Cancel();
        };

        try
        {
            var command = args[0];
            var rest = args.Skip(1).ToArray();
            return command switch
            {
                "run" => await RunCommand.ExecuteAsync(rest, cancel.Token),
                "import" => await ImportAsync(rest, cancel.Token),
                "export" => await ExportAsync(rest, cancel.Token),
                "list" or "ls" => await ListAsync(rest, cancel.Token),
                "mock" => await MockCommand.ExecuteAsync(rest, cancel.Token),
                "load" => await LoadCommand.ExecuteAsync(rest, cancel.Token),
                "docs" => await DocsAsync(rest, cancel.Token),
                "scan" => await ScanCommand.ExecuteAsync(rest, cancel.Token),
                "minimize" or "minimise" => await MinimizeCommand.ExecuteAsync(rest, cancel.Token),
                "ratelimit" or "rate-limit" => await RateLimitCommand.ExecuteAsync(rest, cancel.Token),
                "paginate" or "pagination" => await PaginateCommand.ExecuteAsync(rest, cancel.Token),
                "idempotency" or "idempotent" => await IdempotencyCommand.ExecuteAsync(rest, cancel.Token),
                "cache" or "caching" => await CacheCommand.ExecuteAsync(rest, cancel.Token),
                "impact" => await ImpactCommand.ExecuteAsync(rest, cancel.Token),
                "laws" => await LawsCommand.ExecuteAsync(rest, cancel.Token),
                "flow" => await FlowCommand.ExecuteAsync(rest, cancel.Token),
                "monitor" => await MonitorCommand.ExecuteAsync(rest, cancel.Token),
                "capture" => await CaptureCommand.ExecuteAsync(rest, cancel.Token),
                "fuzz-client" => await FuzzClientCommand.ExecuteAsync(rest, cancel.Token),
                "lint" => await LintCommand.ExecuteAsync(rest, cancel.Token),
                "sync" => await SyncCommand.ExecuteAsync(rest, cancel.Token),
                "coverage" => await CoverageCommand.ExecuteAsync(rest, cancel.Token),
                "breaking" => await BreakingCommand.ExecuteAsync(rest, cancel.Token),
                "openapi" => await OpenApiCommand.ExecuteAsync(rest, cancel.Token),
                "scaffold" => await ScaffoldCommand.ExecuteAsync(rest, cancel.Token),
                "compare" => await CompareCommand.ExecuteAsync(rest, cancel.Token),
                "tls" => await TlsCommand.ExecuteAsync(rest, cancel.Token),
                "webhooks" or "webhook" => await WebhooksCommand.ExecuteAsync(rest, cancel.Token),
                "version" or "--version" => Version(),
                _ => throw new UsageException($"Unknown command '{command}'. Run 'dispatch --help'.")
            };
        }
        catch (UsageException ex)
        {
            Console.Error.WriteLine($"error: {ex.Message}");
            return ExitError;
        }
        catch (Exception ex) when (ex is FormatException or FileNotFoundException or IOException or HttpRequestException
                                       or InvalidOperationException or UnauthorizedAccessException or ArgumentException
                                       or System.Net.Sockets.SocketException or System.Text.Json.JsonException
                                       or Microsoft.Data.Sqlite.SqliteException or System.Security.Cryptography.CryptographicException)
        {
            Console.Error.WriteLine($"error: {ex.Message}");
            return ExitError;
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("Cancelled.");
            return ExitError;
        }
    }

    internal static ServiceProvider BuildServices(string? databasePath)
    {
        var services = new ServiceCollection();
        services.AddDispatchCore(databasePath ?? DispatchPaths.DefaultDatabase);
        return services.BuildServiceProvider();
    }

    private static int Version()
    {
        Console.WriteLine($"dispatch {typeof(Program).Assembly.GetName().Version?.ToString(3)}");
        return ExitOk;
    }

    private static async Task<int> ImportAsync(string[] args, CancellationToken cancellationToken)
    {
        var parsed = Arguments.Parse(args, new HashSet<string>(), null);
        if (parsed.Positionals.Count == 0)
            throw new UsageException("Usage: dispatch import <file|folder|url> [--db <path>]");
        await using var services = BuildServices(parsed.Option("db"));
        var workspace = new Workspace(services);
        var importer = services.GetRequiredService<Dispatch.Infrastructure.Interop.Importer>();

        foreach (var source in parsed.Positionals)
        {
            var result = source.StartsWith("http", StringComparison.OrdinalIgnoreCase) && !File.Exists(source)
                ? await importer.ImportUrlAsync(source, cancellationToken)
                : await importer.ImportPathAsync(source, cancellationToken);
            await workspace.SaveImportAsync(result);
            Console.WriteLine($"Imported {result.Format}: {result.Collections.Count} collection(s), {result.RequestCount} request(s), " +
                              $"{result.Environments.Count} environment(s) from {source}");
            foreach (var warning in result.Warnings)
                Console.Error.WriteLine($"warning: {warning}");
        }
        return ExitOk;
    }

    private static async Task<int> ExportAsync(string[] args, CancellationToken cancellationToken)
    {
        var parsed = Arguments.Parse(args, new HashSet<string>(), new Dictionary<string, string> { ["o"] = "out", ["f"] = "format" });
        if (parsed.Positionals.Count == 0)
            throw new UsageException("Usage: dispatch export <collection> [--format dispatch|folder|postman|http] [--out <path>]");
        await using var services = BuildServices(parsed.Option("db"));
        var workspace = new Workspace(services);
        var (collection, _) = await workspace.LoadCollectionAsync(parsed.Positionals[0], null);
        var format = (parsed.Option("format") ?? "dispatch").ToLowerInvariant();
        var slug = DispatchFormat.Slug(collection.Name);
        foreach (var secret in Dispatch.Application.Lint.CollectionLinter.HardcodedSecrets(collection))
            Console.Error.WriteLine($"warning: {secret.Owner}: {secret.Message}");

        switch (format)
        {
            case "folder":
                var directory = parsed.Option("out") ?? slug;
                DispatchFormat.ExportFolder(collection, directory);
                Console.WriteLine($"Wrote {collection.Requests.Count} request file(s) to {Path.GetFullPath(directory)}");
                return ExitOk;
            case "dispatch" or "postman" or "http":
                var content = format switch
                {
                    "postman" => Postman.Export(collection),
                    "http" => HttpFile.Export(collection),
                    _ => DispatchFormat.ExportCollection(collection)
                };
                var path = parsed.Option("out") ?? format switch
                {
                    "postman" => $"{slug}.postman_collection.json",
                    "http" => $"{slug}.http",
                    _ => $"{slug}.dispatch.json"
                };
                if (path == "-")
                    Console.WriteLine(content);
                else
                {
                    await File.WriteAllTextAsync(path, content, cancellationToken);
                    Console.WriteLine($"Wrote {Path.GetFullPath(path)}");
                }
                return ExitOk;
            default:
                throw new UsageException($"Unknown format '{format}'. Use dispatch, folder, postman or http.");
        }
    }

    private static async Task<int> DocsAsync(string[] args, CancellationToken cancellationToken)
    {
        var parsed = Arguments.Parse(args, new HashSet<string>(["no-examples", "no-code", "no-tests"]),
            new Dictionary<string, string> { ["o"] = "out", ["f"] = "format" });
        if (parsed.Positionals.Count != 1)
            throw new UsageException("Usage: dispatch docs <collection> [--format html|md] [--out <file>|-] [--no-examples] [--no-code] [--no-tests]");
        await using var services = BuildServices(parsed.Option("db"));
        var (collection, _) = await new Workspace(services).LoadCollectionAsync(parsed.Positionals[0], parsed.Option("collection"));
        var format = (parsed.Option("format") ?? "html").ToLowerInvariant();
        var options = new Dispatch.Application.Docs.DocsOptions
        {
            IncludeExamples = !parsed.Flag("no-examples"),
            IncludeCodeSamples = !parsed.Flag("no-code"),
            IncludeTests = !parsed.Flag("no-tests")
        };
        var content = format switch
        {
            "html" => Dispatch.Application.Docs.DocsGenerator.Html(collection, options),
            "md" or "markdown" => Dispatch.Application.Docs.DocsGenerator.MarkdownText(collection, options),
            _ => throw new UsageException($"Unknown format '{format}'. Use html or md.")
        };
        var path = parsed.Option("out") ?? DispatchFormat.Slug(collection.Name) + (format == "html" ? ".html" : ".md");
        if (path == "-")
        {
            Console.WriteLine(content);
            return ExitOk;
        }
        await File.WriteAllTextAsync(path, content, cancellationToken);
        Console.WriteLine($"Wrote documentation for {collection.Requests.Count} endpoint(s) to {Path.GetFullPath(path)}");
        return ExitOk;
    }

    private static async Task<int> ListAsync(string[] args, CancellationToken cancellationToken)
    {
        var parsed = Arguments.Parse(args, new HashSet<string>(), null);
        cancellationToken.ThrowIfCancellationRequested();
        await using var services = BuildServices(parsed.Option("db"));
        var workspace = new Workspace(services);
        Console.WriteLine("Collections:");
        foreach (var c in await workspace.SavedCollectionsAsync())
            Console.WriteLine($"  {c.Name}  ({c.Requests.Count} requests)");
        Console.WriteLine("Environments:");
        foreach (var e in await workspace.SavedEnvironmentsAsync())
            Console.WriteLine($"  {e.Name}  ({e.Variables.Count} variables)");
        return ExitOk;
    }

    /// <summary>Applies --folder / --request filters.</summary>
    internal static List<ApiRequest> Filter(RequestCollection collection, Arguments args)
    {
        var folders = args.RawOptions("folder");
        var names = args.RawOptions("request");
        var requests = collection.Requests.OrderBy(r => r.SortOrder).ToList();
        if (folders.Count > 0)
            requests = requests.Where(r => folders.Any(f => r.Folder.Equals(f, StringComparison.OrdinalIgnoreCase)
                                                            || r.Folder.StartsWith(f.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase))).ToList();
        if (names.Count > 0)
            requests = requests.Where(r => names.Any(n => r.Name.Equals(n, StringComparison.OrdinalIgnoreCase))).ToList();
        if (requests.Count == 0)
            throw new UsageException("No requests match the given filters.");
        return requests;
    }
}
