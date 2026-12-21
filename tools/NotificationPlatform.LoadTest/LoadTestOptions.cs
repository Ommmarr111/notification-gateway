using System.Globalization;

namespace NotificationPlatform.LoadTest;

internal sealed record LoadTestOptions
{
    public Uri Api { get; init; } = new("http://localhost:5080");

    public Uri Mailpit { get; init; } = new("http://localhost:8025");

    /// <summary>Requests per second (20/s = 1,200/min).</summary>
    public double Rate { get; init; } = 20;

    public TimeSpan Duration { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>Max time to wait for the backlog to drain after the load phase.</summary>
    public TimeSpan DrainTimeout { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Compose service to stop mid-run (e.g. rabbitmq, mailpit, worker). Null = no chaos.</summary>
    public string? ChaosService { get; init; }

    public TimeSpan ChaosAt { get; init; } = TimeSpan.FromSeconds(15);

    public TimeSpan ChaosFor { get; init; } = TimeSpan.FromSeconds(20);

    public string Tenant { get; init; } = $"load-{DateTime.UtcNow:yyyyMMddHHmmss}";

    public static string Usage => """
        Usage: dotnet run --project tools/NotificationPlatform.LoadTest -- [options]

          --rate <n>             requests per second            (default 20  = 1,200/min)
          --duration <seconds>   length of the load phase       (default 60)
          --chaos <service>      docker compose service to stop mid-run: rabbitmq | mailpit | worker | redis
          --chaos-at <seconds>   when to stop it                (default 15)
          --chaos-for <seconds>  how long it stays down         (default 20)
          --drain <seconds>      max wait for delivery to finish (default 300)
          --api <url>            API base URL                   (default http://localhost:5080)
          --mailpit <url>        Mailpit base URL               (default http://localhost:8025)
          --tenant <id>          tenant id                      (default load-<timestamp>)

        Exit code 0 = every accepted notification delivered exactly once.
        """;

    public static LoadTestOptions Parse(string[] args)
    {
        var options = new LoadTestOptions();
        for (var i = 0; i < args.Length; i++)
        {
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"Missing value for {args[i]}.");
            double Number() => double.Parse(Next(), CultureInfo.InvariantCulture);

            options = args[i] switch
            {
                "--rate" => options with { Rate = Number() },
                "--duration" => options with { Duration = TimeSpan.FromSeconds(Number()) },
                "--drain" => options with { DrainTimeout = TimeSpan.FromSeconds(Number()) },
                "--chaos" => options with { ChaosService = Next() },
                "--chaos-at" => options with { ChaosAt = TimeSpan.FromSeconds(Number()) },
                "--chaos-for" => options with { ChaosFor = TimeSpan.FromSeconds(Number()) },
                "--api" => options with { Api = new Uri(Next()) },
                "--mailpit" => options with { Mailpit = new Uri(Next()) },
                "--tenant" => options with { Tenant = Next() },
                _ => throw new ArgumentException($"Unknown option '{args[i]}'."),
            };
        }

        if (options.Rate <= 0 || options.Duration <= TimeSpan.Zero)
        {
            throw new ArgumentException("--rate and --duration must be positive.");
        }

        return options;
    }
}
