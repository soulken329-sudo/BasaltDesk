using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BasaltDesk;

internal enum Phase { Offline, Opening, Loading, Ready, Working, Unloaded, Sleeping, Conflict, Unreachable, Failed }
internal sealed record Snapshot(Phase Phase, bool Identified = false, int? Context = null, int? Active = null,
    int? Queued = null, double? LastSpeed = null, double? Percent = null, Caption? Detail = null, long? Started = null);

internal sealed class BasaltApi : IDisposable
{
    private readonly HttpClient http = new(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
        { Timeout = Timeout.InfiniteTimeSpan, MaxResponseContentBufferSize = 2 * 1024 * 1024 };

    private static int? Int(JsonNode? n) => n is JsonValue v && v.TryGetValue<int>(out var x) ? x : null;
    private static double? Number(JsonNode? n) => n is JsonValue v && v.TryGetValue<double>(out var x) ? x : null;
    private static bool True(JsonNode? n) => n is JsonValue v && v.TryGetValue<bool>(out var x) && x;

    internal async Task<Snapshot> ReadAsync(Uri url, bool ownListener, CancellationToken cancel)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            timeout.CancelAfter(2300);
            using var response = await http.GetAsync(new Uri(url, "v1/status"), timeout.Token);
            if (!response.IsSuccessStatusCode) return new(ownListener ? Phase.Unreachable : Phase.Conflict,
                Detail: T("StatusHttp", (int)response.StatusCode));
            var data = JsonNode.Parse(await response.Content.ReadAsStringAsync(timeout.Token)) as JsonObject;
            if (data?["service"]?.ToString() != "basalt") return new(Phase.Conflict);
            var model = (data["models"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(m =>
                m["id"]?.ToString() == ModelConfig.Alias && m["owned_by"]?.ToString() == "basalt");
            if (model == null) return ownListener && data["model"] == null ? new(Phase.Opening) : new(Phase.Conflict);
            string? state = model["status"]?["value"]?.ToString();
            if (state == "failed") return new(Phase.Failed, true,
                Detail: model["status"]?["error"]?.ToString() is string error ? (Caption)error : (Caption?)null);
            if (data["model"]?.ToString() is string shown && shown != ModelConfig.Alias)
                return new(Phase.Conflict, Detail: T("WrongModel"));
            int? active = Int(data["concurrency"]?["running"]);
            int? queued = Int(data["concurrency"]?["queued"]);
            var phase = state switch
            {
                "starting" => Phase.Opening,
                "loading" => Phase.Loading,
                "unloaded" => Phase.Unloaded,
                "loaded" when active > 0 || queued > 0 || Int(data["activity"]?["in_flight"]) > 0 => Phase.Working,
                "loaded" when True(data["asleep"]) => Phase.Sleeping,
                "loaded" => Phase.Ready,
                _ => Phase.Unreachable
            };
            return new(phase, true, Int(model["meta"]?["n_ctx"]), active, queued,
                Number(data["last_timings"]?["predicted_per_second"]), Number(data["load"]?["percent"]));
        }
        catch (Exception ex) when (!cancel.IsCancellationRequested &&
            ex is HttpRequestException or JsonException or OperationCanceledException or InvalidOperationException)
        { return new(ownListener ? Phase.Unreachable : Phase.Conflict, Detail: T("StatusUnavailable")); }
    }

    internal async Task ChangeLoadAsync(Uri url, bool load, CancellationToken cancel)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(TimeSpan.FromSeconds(load ? 150 : 20));
        using var response = await http.PostAsJsonAsync(new Uri(url, load ? "v1/load" : "v1/unload"),
            new { model = ModelConfig.Alias }, timeout.Token);
        if (response.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.TooManyRequests)
            throw new InvalidOperationException(T("BusyModel"));
        var result = JsonNode.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
        if (!response.IsSuccessStatusCode)
            throw new IOException(result?["error"]?["message"]?.ToString() ?? T("EngineHttp", (int)response.StatusCode));
        string? status = result?["status"]?.ToString();
        if (load ? status != "loaded" : status is not ("unloaded" or "not loaded"))
            throw new IOException(T("EngineStatus", status is { } knownStatus ? (Caption)knownStatus : T("Unknown")));
    }

    internal async Task<(long Cursor, List<string> Lines)> LogsAsync(Uri url, long cursor, CancellationToken cancel)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(2000);
        var result = await http.GetFromJsonAsync<JsonObject>(new Uri(url, $"api/logs?after={cursor}&limit=100"), timeout.Token);
        long last = (long?)Number(result?["last"]) ?? cursor;
        var lines = new List<string>();
        foreach (var line in result?["lines"] as JsonArray ?? [])
        {
            string message = line?["msg"]?.ToString() ?? "";
            if (message.Contains("basalt load: weights ", StringComparison.Ordinal) ||
                message.Contains("basalt load: share cuda", StringComparison.Ordinal)) continue;
            double timestamp = Number(line?["t"]) ?? 0;
            var when = DateTimeOffset.FromUnixTimeSeconds((long)timestamp).LocalDateTime;
            lines.Add($"{when:HH:mm:ss}   {line?["src"]}   {message}");
        }
        return (last < cursor ? 0 : last, lines);
    }
    public void Dispose() => http.Dispose();
}
