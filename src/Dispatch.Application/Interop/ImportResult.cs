using Dispatch.Domain;

namespace Dispatch.Application.Interop;

public sealed class ImportResult
{
    public string Format { get; init; } = "";
    public List<RequestCollection> Collections { get; } = [];
    public List<ApiEnvironment> Environments { get; } = [];
    public List<string> Warnings { get; } = [];

    public int RequestCount => Collections.Sum(c => c.Requests.Count);

    /// <summary>The method of an imported request. One Dispatch does not have becomes GET, with a warning.</summary>
    internal static HttpVerb Method(string? method, string? requestName, List<string> warnings)
    {
        if (string.IsNullOrWhiteSpace(method))
            return HttpVerb.Get;
        if (Enum.TryParse<HttpVerb>(method, ignoreCase: true, out var verb))
            return verb;
        warnings.Add($"{requestName}: the HTTP method {method} is not supported, so it was imported as GET.");
        return HttpVerb.Get;
    }

    public static ImportResult Single(string format, RequestCollection collection)
    {
        var result = new ImportResult { Format = format };
        result.Collections.Add(collection);
        return result;
    }
}
