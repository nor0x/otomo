using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Otomo.TestKit;

/// <summary>
/// Serves recorded HTTP exchanges from <c>tests/fixtures/providers/&lt;kind&gt;/&lt;name&gt;.json</c> (spec 04 §10) and
/// records the requests it saw. A fixture is <c>{ "exchanges": [ { "request": { "method", "path", "query"? },
/// "response": { "status", "headers"?, "body"? | "bodyLines"? } } ] }</c>; requests take the first unused exchange
/// with the same method and path. <c>bodyLines</c> are joined with newlines (server-sent events).
/// </summary>
public sealed class ReplayHttpMessageHandler : HttpMessageHandler
{
    private readonly List<(Exchange Exchange, bool Used)> _exchanges = [];
    private readonly Lock _lock = new();

    public List<RecordedRequest> Requests { get; } = [];

    public static string FixturePath(string kind, string name) =>
        Path.Combine(RepoPaths.Root, "tests", "fixtures", "providers", kind, name + ".json");

    public static ReplayHttpMessageHandler FromFixtures(string kind, params string[] names)
    {
        var handler = new ReplayHttpMessageHandler();
        foreach (var name in names)
        {
            handler.Load(FixturePath(kind, name));
        }
        return handler;
    }

    public ReplayHttpMessageHandler Load(string path)
    {
        var root = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        foreach (var node in root["exchanges"]!.AsArray())
        {
            Add(node!["request"]!["method"]!.GetValue<string>(), node["request"]!["path"]!.GetValue<string>(), node["response"]!.AsObject(),
                node["request"]!["query"]?.GetValue<string>());
        }
        return this;
    }

    /// <summary>Adds an exchange in code.</summary>
    public ReplayHttpMessageHandler Add(string method, string path, JsonObject response, string? query = null)
    {
        lock (_lock)
        {
            _exchanges.Add((new Exchange(method.ToUpperInvariant(), path, query, response), false));
        }
        return this;
    }

    public RecordedRequest Single(string path) => Requests.Single(r => r.Uri.AbsolutePath == path);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var recorded = new RecordedRequest(request.Method.Method, request.RequestUri!,
            request.Headers.Concat(request.Content?.Headers ?? Enumerable.Empty<KeyValuePair<string, IEnumerable<string>>>())
                .ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase),
            body);
        Exchange exchange;
        lock (_lock)
        {
            Requests.Add(recorded);
            var index = _exchanges.FindIndex(e => !e.Used && e.Exchange.Method == request.Method.Method
                && e.Exchange.Path == request.RequestUri!.AbsolutePath
                && (e.Exchange.Query is null || request.RequestUri.Query.TrimStart('?').Contains(e.Exchange.Query, StringComparison.Ordinal)));
            if (index < 0)
            {
                return new HttpResponseMessage(HttpStatusCode.NotImplemented)
                {
                    Content = new StringContent($"No recorded exchange for {request.Method} {request.RequestUri}"),
                };
            }
            exchange = _exchanges[index].Exchange;
            _exchanges[index] = (exchange, true);
        }
        return ToResponse(exchange.Response);
    }

    private static HttpResponseMessage ToResponse(JsonObject response)
    {
        var status = (HttpStatusCode)(response["status"]?.GetValue<int>() ?? 200);
        string text;
        var contentType = "application/json";
        if (response["bodyLines"] is JsonArray lines)
        {
            text = string.Join("\n", lines.Select(l => l!.GetValue<string>())) + "\n";
            contentType = "text/event-stream";
        }
        else if (response["body"] is JsonNode body)
        {
            text = body.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
        }
        else
        {
            text = "";
        }
        var message = new HttpResponseMessage(status) { Content = new StringContent(text, Encoding.UTF8) };
        message.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(contentType);
        if (response["headers"] is JsonObject headers)
        {
            foreach (var (name, value) in headers)
            {
                var v = value!.GetValue<string>();
                if (name.Equals("content-type", StringComparison.OrdinalIgnoreCase))
                {
                    message.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(v);
                }
                else
                {
                    message.Headers.TryAddWithoutValidation(name, v);
                }
            }
        }
        return message;
    }

    private sealed record Exchange(string Method, string Path, string? Query, JsonObject Response);
}

public sealed record RecordedRequest(string Method, Uri Uri, IReadOnlyDictionary<string, string> Headers, string? Body)
{
    public JsonNode? Json => Body is null ? null : JsonNode.Parse(Body);
}
