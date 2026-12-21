using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using NotificationPlatform.LoadTest;

// ─────────────────────────────────────────────────────────────────────────────
// Load + chaos test: fire N requests/s at the API, optionally kill a dependency
// mid-run, then prove via Mailpit that every accepted notification was delivered
// EXACTLY once (0 lost, 0 duplicates).
// ─────────────────────────────────────────────────────────────────────────────

LoadTestOptions options;
try
{
    options = LoadTestOptions.Parse(args);
}
catch (ArgumentException ex)
{
    Console.Error.WriteLine(ex.Message);
    Console.Error.WriteLine(LoadTestOptions.Usage);
    return 2;
}

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};
var ct = cts.Token;

using var api = new HttpClient(new SocketsHttpHandler { MaxConnectionsPerServer = 200 })
{
    BaseAddress = options.Api,
    Timeout = TimeSpan.FromSeconds(15),
};
using var mailpitHttp = new HttpClient { BaseAddress = options.Mailpit, Timeout = TimeSpan.FromSeconds(30) };
var mailpit = new Mailpit(mailpitHttp);

// Every subject carries this run tag, so Mailpit can be searched for exactly this run.
var runTag = "LT" + Guid.NewGuid().ToString("N")[..10];
var total = (int)Math.Round(options.Rate * options.Duration.TotalSeconds);

Console.WriteLine($"""
    ┌─ Notification Platform load test ───────────────────────────────
    │ API       {options.Api}
    │ Mailpit   {options.Mailpit}
    │ Tenant    {options.Tenant}   run tag {runTag}
    │ Load      {options.Rate:0.#} req/s for {options.Duration.TotalSeconds:0}s = {total:N0} requests ({options.Rate * 60:N0}/min)
    │ Chaos     {(options.ChaosService is null ? "none" : $"stop '{options.ChaosService}' at +{options.ChaosAt.TotalSeconds:0}s for {options.ChaosFor.TotalSeconds:0}s")}
    └──────────────────────────────────────────────────────────────────
    """);

try
{
    (await api.GetAsync("health/ready", ct)).EnsureSuccessStatusCode();
    (await mailpitHttp.GetAsync("api/v1/info", ct)).EnsureSuccessStatusCode();
}
catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
{
    Console.Error.WriteLine($"Pre-flight failed: {ex.Message}. Is the stack running? (docker compose up -d --build)");
    return 2;
}

// ── 1. Load phase ───────────────────────────────────────────────────────────
var accepted = new ConcurrentDictionary<Guid, DateTimeOffset>();
var stats = new Stats();
using var inFlight = new SemaphoreSlim(500);
var requests = new List<Task>(total);
var clock = Stopwatch.StartNew();

var chaos = options.ChaosService is { } service
    ? Chaos.RunAsync(service, options.ChaosAt, options.ChaosFor, ct)
    : Task.CompletedTask;

using (var progress = new Timer(_ => stats.Print(clock.Elapsed, accepted.Count), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5)))
{
    for (var i = 0; i < total && !ct.IsCancellationRequested; i++)
    {
        // Open-loop pacing: request i is due at i/rate, independent of how slow responses are.
        var due = TimeSpan.FromSeconds(i / options.Rate);
        if (due > clock.Elapsed)
        {
            await Task.Delay(due - clock.Elapsed, ct);
        }

        await inFlight.WaitAsync(ct);
        var n = i;
        requests.Add(Task.Run(
            async () =>
            {
                try
                {
                    await SubmitWithRetriesAsync(n);
                }
                finally
                {
                    inFlight.Release();
                }
            },
            ct));
    }

    await Task.WhenAll(requests);
}

var loadElapsed = clock.Elapsed;
stats.Print(loadElapsed, accepted.Count);
Console.WriteLine($"Load phase done: {accepted.Count:N0}/{total:N0} accepted in {loadElapsed.TotalSeconds:0.0}s " +
    $"({accepted.Count / loadElapsed.TotalMinutes:N0}/min).");
await chaos;

// ── 2. Drain: wait until Mailpit has every accepted notification ───────────
Console.WriteLine("Waiting for delivery to complete...");
var drain = Stopwatch.StartNew();
var lastCount = -1;
var lastProgress = Stopwatch.StartNew();
while (!ct.IsCancellationRequested)
{
    var delivered = await mailpit.CountAsync($"subject:{runTag}", ct);
    if (delivered != lastCount)
    {
        Console.WriteLine($"  [{drain.Elapsed:mm\\:ss}] {delivered:N0}/{accepted.Count:N0} emails in Mailpit");
        lastCount = delivered;
        lastProgress.Restart();
    }

    if (delivered >= accepted.Count || drain.Elapsed > options.DrainTimeout)
    {
        break;
    }

    await Task.Delay(TimeSpan.FromSeconds(2), ct);
}

// Short grace period: a duplicate would arrive AFTER the count reached the target.
await Task.Delay(TimeSpan.FromSeconds(5), ct);

// ── 3. Verify: exactly-once by Message-ID ───────────────────────────────────
var messages = await mailpit.GetAllAsync($"subject:{runTag}", ct);
var byNotification = messages
    .GroupBy(m => ParseNotificationId(m.MessageId))
    .ToDictionary(g => g.Key, g => g.ToList());

var duplicates = byNotification.Values.Sum(g => g.Count - 1);
var lost = accepted.Keys.Where(id => !byNotification.ContainsKey(id)).ToList();
var unexpected = byNotification.Keys.Count(id => id != Guid.Empty && !accepted.ContainsKey(id));

var latencies = byNotification
    .Where(kv => accepted.ContainsKey(kv.Key))
    .Select(kv => (kv.Value.Min(m => m.Created) - accepted[kv.Key]).TotalMilliseconds)
    .Where(ms => ms >= 0)
    .Order()
    .ToArray();

Console.WriteLine($"""

    ┌─ Result ─────────────────────────────────────────────────────────
    │ Requests sent ............ {total:N0}
    │ Accepted (202) ........... {accepted.Count:N0}   (client retries: {stats.Retries:N0}, gave up: {stats.GaveUp:N0}, 429s: {stats.RateLimited:N0})
    │ Emails in Mailpit ........ {messages.Count:N0}
    │ Unique notifications ..... {byNotification.Count:N0}
    │ DUPLICATES ............... {duplicates:N0}
    │ LOST ..................... {lost.Count:N0}
    │ Unexpected ............... {unexpected:N0}
    │ Submit → inbox latency ... p50 {Percentile(latencies, 0.50):N0} ms · p95 {Percentile(latencies, 0.95):N0} ms · p99 {Percentile(latencies, 0.99):N0} ms · max {(latencies.Length > 0 ? latencies[^1] : 0):N0} ms
    └──────────────────────────────────────────────────────────────────
    """);

foreach (var id in lost.Take(10))
{
    using var request = new HttpRequestMessage(HttpMethod.Get, $"api/notifications/{id}");
    request.Headers.Add("X-Tenant-Id", options.Tenant);
    using var response = await api.SendAsync(request, ct);
    Console.WriteLine($"  lost {id}: {(response.IsSuccessStatusCode ? await response.Content.ReadAsStringAsync(ct) : response.StatusCode.ToString())}");
}

var passed = duplicates == 0 && lost.Count == 0 && stats.GaveUp == 0;
Console.ForegroundColor = passed ? ConsoleColor.Green : ConsoleColor.Red;
Console.WriteLine(passed ? "PASS: every accepted notification was delivered exactly once." : "FAIL");
Console.ResetColor();
return passed ? 0 : 1;

// ── helpers ─────────────────────────────────────────────────────────────────

async Task SubmitWithRetriesAsync(int n)
{
    // The SAME idempotency key on every retry: a retry after a timeout can never create a duplicate.
    var key = $"{runTag}-{n}";
    for (var attempt = 1; attempt <= 10; attempt++)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "api/notifications")
            {
                Content = JsonContent.Create(new
                {
                    recipient = $"user{n % 500}@loadtest.local",
                    subject = $"{runTag} #{n}",
                    body = $"Load test message {n} of run {runTag}.",
                }),
            };
            request.Headers.Add("X-Tenant-Id", options.Tenant);
            request.Headers.Add("Idempotency-Key", key);

            var sentAt = DateTimeOffset.UtcNow;
            using var response = await api.SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.Accepted)
            {
                var body = await response.Content.ReadFromJsonAsync<SubmitResponse>(ct);
                accepted.TryAdd(body!.Id, sentAt);
                stats.Ok();
                return;
            }

            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                stats.Limited();
                await Task.Delay(response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(1), ct);
                continue;
            }

            if ((int)response.StatusCode < 500)
            {
                stats.Failed($"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync(ct)}");
                return; // a 4xx won't get better by retrying
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            // network error / timeout: retry with the same key
        }

        stats.Retry();
        await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt), ct);
    }

    stats.Failed("gave up after 10 attempts");
}

static Guid ParseNotificationId(string messageId)
{
    // Message-ID is "<notification id (N format)>@domain", deterministic per notification.
    var local = messageId.Trim('<', '>').Split('@')[0];
    return Guid.TryParseExact(local, "N", out var id) ? id : Guid.Empty;
}

static double Percentile(double[] sorted, double p) =>
    sorted.Length == 0 ? 0 : sorted[Math.Min(sorted.Length - 1, (int)Math.Ceiling(p * sorted.Length) - 1)];

internal sealed record SubmitResponse(Guid Id);

internal sealed class Stats
{
    private long _ok;
    private long _retries;
    private long _rateLimited;
    private long _gaveUp;
    private string? _lastError;

    public long Retries => Interlocked.Read(ref _retries);

    public long RateLimited => Interlocked.Read(ref _rateLimited);

    public long GaveUp => Interlocked.Read(ref _gaveUp);

    public void Ok() => Interlocked.Increment(ref _ok);

    public void Retry() => Interlocked.Increment(ref _retries);

    public void Limited() => Interlocked.Increment(ref _rateLimited);

    public void Failed(string error)
    {
        Interlocked.Increment(ref _gaveUp);
        _lastError = error;
    }

    public void Print(TimeSpan elapsed, int accepted) =>
        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"  [{elapsed:mm\\:ss}] accepted {accepted,6:N0} · retries {Retries,5:N0} · 429 {RateLimited,4:N0} · failed {GaveUp,3:N0}{(_lastError is null ? "" : $" (last: {_lastError})")}"));
}

/// <summary>Stops a docker compose service mid-run and starts it again.</summary>
internal static class Chaos
{
    public static async Task RunAsync(string service, TimeSpan at, TimeSpan downFor, CancellationToken ct)
    {
        await Task.Delay(at, ct);
        await ComposeAsync("stop", service);
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine($"  >>> CHAOS: '{service}' STOPPED (back in {downFor.TotalSeconds:0}s)");
        Console.ResetColor();

        await Task.Delay(downFor, ct);
        await ComposeAsync("start", service);
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine($"  >>> CHAOS: '{service}' STARTED again");
        Console.ResetColor();
    }

    private static async Task ComposeAsync(string verb, string service)
    {
        using var process = Process.Start(new ProcessStartInfo("docker", ["compose", verb, service])
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        }) ?? throw new InvalidOperationException("Could not start docker.");
        await process.WaitForExitAsync();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"docker compose {verb} {service} failed (run from the repo root): {await process.StandardError.ReadToEndAsync()}");
        }
    }
}
