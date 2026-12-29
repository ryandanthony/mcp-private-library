using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using McpPrivateLibrary.Configuration;
using Microsoft.Extensions.Options;
using Pgvector;

namespace McpPrivateLibrary.Services;

public interface IEmbeddingService
{
    int Dimensions { get; }
    Task<IReadOnlyList<Vector>> EmbedAsync(IReadOnlyList<string> inputs, CancellationToken ct = default);
    Task<Vector> EmbedOneAsync(string input, CancellationToken ct = default);
}

/// <summary>
/// Embeddings via OpenRouter's OpenAI-compatible /embeddings endpoint. An API key is required;
/// the service fails fast at startup if one is not configured (no offline fallback).
/// </summary>
public sealed class OpenRouterEmbeddingService : IEmbeddingService
{
    private readonly HttpClient _http;
    private readonly EmbeddingOptions _options;
    private readonly ILogger<OpenRouterEmbeddingService> _logger;

    public OpenRouterEmbeddingService(
        HttpClient http,
        IOptions<LibraryOptions> options,
        ILogger<OpenRouterEmbeddingService> logger)
    {
        _http = http;
        _options = options.Value.Embedding;
        _logger = logger;

        if (!_options.HasApiKey)
        {
            throw new InvalidOperationException(
                "No OpenRouter API key configured. Set Library:Embedding:ApiKey (e.g. in appsettings.Local.json) " +
                "to enable embeddings. There is no offline fallback.");
        }

        _http.BaseAddress = new Uri(_options.BaseUrl.TrimEnd('/') + "/");
        _http.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _options.ApiKey);
        // OpenRouter recommends these attribution headers.
        _http.DefaultRequestHeaders.TryAddWithoutValidation("HTTP-Referer", "https://github.com/mcp-private-library");
        _http.DefaultRequestHeaders.TryAddWithoutValidation("X-Title", "MCP Private Library");
    }

    public int Dimensions => _options.Dimensions;

    public async Task<Vector> EmbedOneAsync(string input, CancellationToken ct = default)
    {
        var result = await EmbedAsync(new[] { input }, ct);
        return result[0];
    }

    public async Task<IReadOnlyList<Vector>> EmbedAsync(IReadOnlyList<string> inputs, CancellationToken ct = default)
    {
        if (inputs.Count == 0) return Array.Empty<Vector>();
        return await EmbedRemoteAsync(inputs, ct);
    }

    private async Task<IReadOnlyList<Vector>> EmbedRemoteAsync(IReadOnlyList<string> inputs, CancellationToken ct)
    {
        var request = new EmbeddingRequest(_options.Model, inputs);

        // Single inputs are interactive searches, so give up quickly. Ingestion batches run
        // concurrently and can trip rate limits; ride those out rather than failing a long job.
        var maxAttempts = inputs.Count == 1 ? 4 : 8;
        for (var attempt = 1; ; attempt++)
        {
            string failure;
            TimeSpan? retryAfter = null;
            Exception? cause = null;
            try
            {
                using var resp = await _http.PostAsJsonAsync("embeddings", request, ct);
                if (resp.IsSuccessStatusCode)
                {
                    var parsed = await resp.Content.ReadFromJsonAsync<EmbeddingResponse>(cancellationToken: ct);
                    // Preserve input order using the index field.
                    if (parsed?.Data?.Count == inputs.Count)
                        return parsed.Data
                            .OrderBy(d => d.Index)
                            .Select(d => new Vector(NormalizeDimension(d.Embedding)))
                            .ToList();

                    // OpenRouter can report an upstream provider error in the body of a 200.
                    failure = $"expected {inputs.Count} embeddings, got {parsed?.Data?.Count ?? 0}";
                }
                else
                {
                    var status = (int)resp.StatusCode;
                    failure = $"{status}: {await resp.Content.ReadAsStringAsync(ct)}";
                    if (status != 429 && status < 500)
                        throw new InvalidOperationException($"OpenRouter embeddings failed ({failure})");
                    retryAfter = resp.Headers.RetryAfter?.Delta;
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested &&
                ex is HttpRequestException or IOException or OperationCanceledException or JsonException)
            {
                // Connection failure, truncated body, or the HttpClient timeout.
                failure = ex.Message;
                cause = ex;
            }

            if (attempt >= maxAttempts)
                throw new InvalidOperationException($"OpenRouter embeddings failed after {attempt} attempts ({failure})", cause);

            var delay = RetryDelay(attempt, retryAfter);
            _logger.LogWarning("Embeddings request failed ({Failure}); retry {Attempt}/{Max} after {Delay}ms",
                failure, attempt, maxAttempts, (int)delay.TotalMilliseconds);
            await Task.Delay(delay, ct);
        }
    }

    /// <summary>
    /// Exponential backoff capped at 30s, or the server's Retry-After (capped at 60s) when given.
    /// Jittered so concurrent workers that were throttled together don't all retry together.
    /// </summary>
    private static TimeSpan RetryDelay(int attempt, TimeSpan? retryAfter)
    {
        var baseMs = retryAfter is { } wait
            ? Math.Min(60_000, wait.TotalMilliseconds)
            : Math.Min(30_000, 500 * Math.Pow(2, attempt - 1));
        return TimeSpan.FromMilliseconds(baseMs * (1 + Random.Shared.NextDouble() / 2));
    }

    private float[] NormalizeDimension(float[] embedding)
    {
        if (embedding.Length == _options.Dimensions) return embedding;
        // Guard against config/model mismatch: pad or truncate to the configured column size.
        _logger.LogWarning("Embedding dim {Actual} != configured {Expected}; adjusting.",
            embedding.Length, _options.Dimensions);
        var adjusted = new float[_options.Dimensions];
        Array.Copy(embedding, adjusted, Math.Min(embedding.Length, _options.Dimensions));
        return adjusted;
    }

    private sealed record EmbeddingRequest(
        [property: JsonPropertyName("model")] string Model,
        [property: JsonPropertyName("input")] IReadOnlyList<string> Input);

    private sealed record EmbeddingResponse(
        [property: JsonPropertyName("data")] List<EmbeddingDatum>? Data);

    private sealed record EmbeddingDatum(
        [property: JsonPropertyName("index")] int Index,
        [property: JsonPropertyName("embedding")] float[] Embedding);
}
