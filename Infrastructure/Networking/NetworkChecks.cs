using System.Net.Http.Headers;
using System.Text.Json;

namespace DSHLauncher;

internal sealed record HttpProbeResult(bool Reachable, int StatusCode, long LatencyMs, string Error);

internal sealed record GenerationProbeResult(bool Ok, long LatencyMs, int CompletionTokens, double? TokensPerSecond, string Error);

internal static class NetworkChecks
{
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(4) };
    // Generation can take much longer than a health check; its timeout is enforced with a CancellationToken instead.
    private static readonly HttpClient LongClient = new() { Timeout = Timeout.InfiniteTimeSpan };

    /// <summary>Any HTTP response (even 401/404) proves the server is listening; latency is the round-trip time.</summary>
    public static async Task<HttpProbeResult> ProbeHttpAsync(string url, CancellationToken ct = default)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            using var response = await Client.GetAsync(url, ct).ConfigureAwait(false);
            return new HttpProbeResult(true, (int)response.StatusCode, watch.ElapsedMilliseconds, "");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { return new HttpProbeResult(false, 0, watch.ElapsedMilliseconds, ex.Message); }
    }

    /// <summary>
    /// A real one-token (or few-token) chat completion. /health can say "ok" while the engine is wedged;
    /// only an actual generation proves it can answer. Also yields a tokens-per-second figure for benchmarking.
    /// </summary>
    public static async Task<GenerationProbeResult> GenerationProbeAsync(string baseUrl, string model, string? apiKey, int maxTokens,
        string prompt, TimeSpan timeout, CancellationToken ct = default)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        try
        {
            var body = JsonSerializer.Serialize(new
            {
                model,
                messages = new[] { new { role = "user", content = prompt } },
                max_tokens = maxTokens,
                temperature = 0,
                stream = false
            });
            using var req = new HttpRequestMessage(HttpMethod.Post, baseUrl.TrimEnd('/') + "/v1/chat/completions")
            { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
            AddAuth(req, apiKey);
            using var response = await LongClient.SendAsync(req, timeoutCts.Token).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            watch.Stop();
            if (!response.IsSuccessStatusCode)
                return new GenerationProbeResult(false, watch.ElapsedMilliseconds, 0, null, $"HTTP {(int)response.StatusCode}: {SecretRedactor.Redact(Truncate(text, 300))}");
            return ParseGenerationResponse(text, watch.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { return new GenerationProbeResult(false, watch.ElapsedMilliseconds, 0, null, $"No answer within {timeout.TotalSeconds:0}s (the engine may be busy or hung)."); }
        catch (Exception ex) { return new GenerationProbeResult(false, watch.ElapsedMilliseconds, 0, null, ex.Message); }
    }

    internal static GenerationProbeResult ParseGenerationResponse(string json, long elapsedMs)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var tokens = 0;
            if (root.TryGetProperty("usage", out var usage) && usage.TryGetProperty("completion_tokens", out var ct) && ct.TryGetInt32(out var n)) tokens = n;
            double? tps = null;
            // llama.cpp reports its own generation speed, which excludes prompt processing and HTTP overhead.
            if (root.TryGetProperty("timings", out var timings) && timings.TryGetProperty("predicted_per_second", out var pps) && pps.TryGetDouble(out var rate) && rate > 0) tps = rate;
            else if (tokens > 0 && elapsedMs > 0) tps = tokens * 1000.0 / elapsedMs;
            var hasChoice = root.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0;
            return hasChoice
                ? new GenerationProbeResult(true, elapsedMs, tokens, tps, "")
                : new GenerationProbeResult(false, elapsedMs, tokens, tps, "The response contained no completion choices.");
        }
        catch (Exception ex) { return new GenerationProbeResult(false, elapsedMs, 0, null, "Unreadable response: " + ex.Message); }
    }

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..max] + "...";

    public static async Task<bool> IsInferenceHealthyAsync(string baseUrl, string? apiKey = null, bool requireStatusOk = false, CancellationToken ct = default)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, baseUrl.TrimEnd('/') + "/health");
            AddAuth(req, apiKey);
            using var response = await Client.SendAsync(req, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return false;
            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(text)) return true;
            try
            {
                using var doc = JsonDocument.Parse(text);
                if (requireStatusOk)
                    return doc.RootElement.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String && status.GetString()!.Equals("ok", StringComparison.OrdinalIgnoreCase);
                return true;
            }
            catch { return true; }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return false; }
    }

    public static async Task<List<string>> GetModelIdsAsync(string baseUrl, string? apiKey = null, CancellationToken ct = default)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, baseUrl.TrimEnd('/') + "/v1/models");
            AddAuth(req, apiKey);
            using var response = await Client.SendAsync(req, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            var ids = new List<string>();
            if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
                foreach (var item in data.EnumerateArray())
                    if (item.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(id.GetString()))
                        ids.Add(id.GetString()!);
            return ids;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return []; }
    }

    public static async Task<(bool Match, List<string> Ids)> CheckModelIdentityAsync(string baseUrl, string expectedId, string? apiKey = null, bool requireSingleModel = false, CancellationToken ct = default)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, baseUrl.TrimEnd('/') + "/v1/models");
            AddAuth(req, apiKey);
            using var response = await Client.SendAsync(req, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            var ids = new List<string>();
            if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in data.EnumerateArray())
                    if (item.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String) ids.Add(id.GetString()!);
            }
            return (ids.Contains(expectedId, StringComparer.Ordinal) && (!requireSingleModel || (ids.Count == 1 && ids[0] == expectedId)), ids);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return (false, []); }
    }

    public static async Task<(bool Healthy, string Error)> IsSearxngHealthyAsync(string baseUrl, CancellationToken ct = default)
    {
        try
        {
            var url = baseUrl.TrimEnd('/') + "/search?q=test&format=json";
            using var response = await Client.GetAsync(url, ct).ConfigureAwait(false);
            if ((int)response.StatusCode != 200) return (false, $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}");
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!body.Contains("\"results\"", StringComparison.OrdinalIgnoreCase)) return (false, "HTTP 200 but response did not contain SearXNG JSON 'results'. Check search.formats includes json.");
            return (true, "");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { return (false, ex.Message); }
    }

    private static void AddAuth(HttpRequestMessage req, string? key)
    {
        if (!string.IsNullOrWhiteSpace(key)) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
    }
}
