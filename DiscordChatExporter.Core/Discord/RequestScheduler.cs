using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AsyncKeyedLock;

namespace DiscordChatExporter.Core.Discord;

// One scheduler per authenticated client. Never put credentials or query strings in keys.
// Serialize headers per major resource, allowing different channels to make progress together.
internal sealed class RequestScheduler
{
    private readonly AsyncKeyedLocker<string> _locks = new();
    private readonly Dictionary<string, string> _buckets = new();
    private readonly Dictionary<string, long> _until = new();
    private readonly object _sync = new();

    private static (string Major, string Route) Key(HttpRequestMessage request)
    {
        var parts = request.RequestUri!.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Skip(2).ToArray();
        var major = parts.Length >= 2 && parts[0] is "channels" or "guilds"
            ? parts[0] + "/" + parts[1] : "other";
        return (major, request.Method + "/" + string.Join("/", parts.Select(p =>
            ulong.TryParse(p, out _) ? ":id" : p)));
    }

    private static string? Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;

    private static double Seconds(string? value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
        && double.IsFinite(seconds) && seconds > 0 ? seconds : 0;

    private void Expire(string key, long deadline)
    {
        lock (_sync)
            if (_until.GetValueOrDefault(key) == deadline)
                _until.Remove(key);
    }

    public async ValueTask<HttpResponseMessage> SendAsync(
        HttpClient client, HttpRequestMessage request, bool advisory,
        Func<TimeSpan, CancellationToken, ValueTask> wait,
        Action<TimeSpan, Action> setRetry, CancellationToken ct)
    {
        var (major, route) = Key(request);
        using var lease = await _locks.LockAsync(major, ct);
        while (true)
        {
            long deadline;
            string key;
            lock (_sync)
            {
                key = major + ":" + _buckets.GetValueOrDefault(route, route);
                if (_until.GetValueOrDefault("*") > _until.GetValueOrDefault(key))
                    key = "*";
                deadline = _until.GetValueOrDefault(key);
            }
            var remaining = deadline - Environment.TickCount64;
            if (remaining <= 0)
                break;
            await wait(TimeSpan.FromMilliseconds(remaining), ct);
            Expire(key, deadline);
        }

        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        try
        {
            var bucket = Header(response, "X-RateLimit-Bucket");
            var limited = response.StatusCode == HttpStatusCode.TooManyRequests;
            var global = Header(response, "X-RateLimit-Global") == "true"
                || Header(response, "X-RateLimit-Scope") == "global";
            double seconds = 0;
            if (limited)
            {
                seconds = Math.Max(Seconds(Header(response, "Retry-After")),
                    response.Headers.RetryAfter?.Date is { } date
                        ? (date - DateTimeOffset.UtcNow).TotalSeconds : 0);
                try
                {
                    using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                    if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        if (doc.RootElement.TryGetProperty("retry_after", out var retry))
                            seconds = Math.Max(seconds, Seconds(retry.ToString()));
                        if (doc.RootElement.TryGetProperty("global", out var flag))
                            global |= flag.ValueKind == JsonValueKind.True;
                    }
                }
                catch (JsonException) { } // Proxy errors may be plain text.
                if (seconds <= 0)
                    seconds = Seconds(Header(response, "X-RateLimit-Reset-After"));
                seconds = seconds > 0 ? seconds + 0.05 : 1;
            }
            else if (advisory && Header(response, "X-RateLimit-Remaining") == "0")
            {
                seconds = Seconds(Header(response, "X-RateLimit-Reset-After"));
                if (seconds <= 0)
                    seconds = Seconds(Header(response, "X-RateLimit-Reset"))
                        - (response.Headers.Date ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds();
            }

            lock (_sync)
            {
                if (!string.IsNullOrEmpty(bucket))
                    _buckets[route] = bucket;
                if (seconds > 0)
                {
                    var key = global ? "*" : major + ":" + _buckets.GetValueOrDefault(route, route);
                    var delay = TimeSpan.FromMilliseconds(Math.Ceiling(seconds * 1000));
                    var deadline = Environment.TickCount64 + (long)delay.TotalMilliseconds;
                    _until[key] = Math.Max(deadline, _until.GetValueOrDefault(key));
                    if (limited)
                        setRetry(delay, () => Expire(key, deadline));
                }
            }
            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }
}
