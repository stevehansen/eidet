using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Eidet.Core.Domain;

namespace Eidet.Core.Remote;

/// <summary>
/// A remote memory store over HTTP. The protocol, relative to the configured base URL:
/// <code>
/// GET  {base}/search?q={text}&amp;limit={n}[&amp;type={type}][&amp;tag={tag}...]
///      → { "memories": [ { "id", "type", "content", "tags", "score", "pending", "createdAt", "author",
///                          "signature": { "algorithm", "keyId", "value", "form", "sources" } } ] }
/// POST {base}/feedback  { "id", "used", "reason", "sessionId" }  → any 2xx means accepted
/// </code>
/// Only the query text, limit and filters leave the machine; never the repo. The base URL must be https
/// unless it is a loopback address, and a bearer token, when configured, is read from an environment
/// variable at call time so it never sits in Eidet's config file.
/// </summary>
public sealed class HttpRemoteMemorySource : IRemoteMemorySource
{
    /// <summary>Upper bound on a search response; a store that sends more is treated as failing.</summary>
    private const int MaxResponseBytes = 1024 * 1024;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly HttpClient _http;
    private readonly Uri _base;
    private readonly string? _bearerTokenEnv;

    public HttpRemoteMemorySource(string name, string baseUrl, HttpClient http, string? bearerTokenEnv = null)
    {
        if (!Uri.TryCreate(baseUrl.TrimEnd('/') + "/", UriKind.Absolute, out var uri)
            || !(uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)))
            throw new ArgumentException($"Remote source '{name}' needs an https URL (http only for loopback): {baseUrl}");
        Name = name;
        _base = uri;
        _http = http;
        _bearerTokenEnv = string.IsNullOrWhiteSpace(bearerTokenEnv) ? null : bearerTokenEnv;
    }

    public string Name { get; }

    public async Task<IReadOnlyList<RemoteMemory>> SearchAsync(RemoteQuery query, CancellationToken ct)
    {
        var qs = new List<string>
        {
            "q=" + Uri.EscapeDataString(query.Text),
            "limit=" + query.Limit,
        };
        if (query.Type is { } type) qs.Add("type=" + type.ToString().ToLowerInvariant());
        foreach (var tag in query.Tags ?? []) qs.Add("tag=" + Uri.EscapeDataString(tag));

        using var request = Authorize(new HttpRequestMessage(HttpMethod.Get, new Uri(_base, "search?" + string.Join('&', qs))));
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > MaxResponseBytes)
            throw new InvalidOperationException("response too large");

        await using var body = await response.Content.ReadAsStreamAsync(ct);
        using var bounded = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = await body.ReadAsync(buffer, ct)) > 0)
        {
            if (bounded.Length + read > MaxResponseBytes) throw new InvalidOperationException("response too large");
            bounded.Write(buffer, 0, read);
        }
        bounded.Position = 0;

        var page = await JsonSerializer.DeserializeAsync<SearchResponse>(bounded, Json, ct);
        return (page?.Memories ?? [])
            .Select(ToMemory)
            .OfType<RemoteMemory>()
            .ToList();
    }

    public async Task<bool> SendFeedbackAsync(RemoteFeedback feedback, CancellationToken ct)
    {
        var payload = new FeedbackRequest(feedback.Id, feedback.Used, ReasonName(feedback.Reason), feedback.SessionId);
        using var request = Authorize(new HttpRequestMessage(HttpMethod.Post, new Uri(_base, "feedback"))
        {
            Content = JsonContent.Create(payload, options: Json),
        });
        using var response = await _http.SendAsync(request, ct);
        return response.IsSuccessStatusCode;
    }

    private HttpRequestMessage Authorize(HttpRequestMessage request)
    {
        if (_bearerTokenEnv is not null && Environment.GetEnvironmentVariable(_bearerTokenEnv) is { Length: > 0 } token)
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    /// <summary>A row with an unknown type or no id/content is dropped rather than guessed at.</summary>
    private static RemoteMemory? ToMemory(WireMemory w)
    {
        if (string.IsNullOrWhiteSpace(w.Id) || string.IsNullOrWhiteSpace(w.Content)
            || !Enum.TryParse<MemoryType>(w.Type, ignoreCase: true, out var type) || !Enum.IsDefined(type)
            || int.TryParse(w.Type, out _))
            return null;

        return new RemoteMemory
        {
            Id = w.Id,
            Type = type,
            Content = w.Content,
            Tags = w.Tags ?? [],
            Score = w.Score ?? 0,
            Pending = w.Pending ?? false,
            CreatedAt = w.CreatedAt?.ToUniversalTime(),
            Author = w.Author,
            Signature = w.Signature is { } s && !string.IsNullOrWhiteSpace(s.Value)
                ? new EntrySignature
                {
                    Algorithm = s.Algorithm ?? "",
                    KeyId = s.KeyId ?? "",
                    Value = s.Value,
                    Form = s.Form ?? "",
                    Sources = s.Sources ?? [],
                }
                : null,
        };
    }

    private static string? ReasonName(FizzleReason? reason) => reason switch
    {
        null => null,
        FizzleReason.WrongContext => "wrong_context",
        FizzleReason.Incorrect => "incorrect",
        FizzleReason.VersionDrift => "version_drift",
        _ => "other",
    };

    private sealed record SearchResponse(List<WireMemory>? Memories);

    private sealed record WireMemory(
        string? Id, string? Type, string? Content, List<string>? Tags, double? Score, bool? Pending,
        DateTime? CreatedAt, string? Author, WireSignature? Signature);

    private sealed record WireSignature(string? Algorithm, string? KeyId, string? Value, string? Form, List<string>? Sources);

    private sealed record FeedbackRequest(string Id, bool Used, string? Reason, string? SessionId);
}
