using System.Diagnostics;
using System.Text;

namespace NotificationPlatform.Infrastructure.Observability;

/// <summary>
/// W3C trace-context (traceparent / tracestate) in and out of string maps, using the BCL
/// <see cref="DistributedContextPropagator"/> — the same propagator ASP.NET Core and HttpClient use.
/// This is what carries ONE trace across the async hops: HTTP → outbox row → AMQP headers → consumer.
/// </summary>
internal static class TraceContext
{
    /// <summary>Captures the current activity's context (empty when there is no activity).</summary>
    public static Dictionary<string, string> Capture(Activity? activity = null)
    {
        var carrier = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        activity ??= Activity.Current;
        if (activity is not null)
        {
            DistributedContextPropagator.Current.Inject(
                activity,
                carrier,
                static (state, key, value) =>
                {
                    if (state is Dictionary<string, string> map && value is not null)
                    {
                        map[key] = value;
                    }
                });
        }

        return carrier;
    }

    /// <summary>Parent context from string headers (outbox JSON).</summary>
    public static ActivityContext Extract(IReadOnlyDictionary<string, string>? headers) =>
        headers is null ? default : Extract(key => headers.TryGetValue(key, out var v) ? v : null);

    /// <summary>Parent context from AMQP headers (values arrive as UTF-8 byte arrays).</summary>
    public static ActivityContext Extract(IDictionary<string, object?>? headers) =>
        headers is null
            ? default
            : Extract(key => headers.TryGetValue(key, out var v) ? v switch
            {
                byte[] bytes => Encoding.UTF8.GetString(bytes),
                string s => s,
                _ => null,
            } : null);

    private static ActivityContext Extract(Func<string, string?> lookup)
    {
        DistributedContextPropagator.Current.ExtractTraceIdAndState(
            lookup,
            static (state, key, out value, out values) =>
            {
                values = null;
                value = ((Func<string, string?>)state!)(key);
            },
            out var traceParent,
            out var traceState);

        return ActivityContext.TryParse(traceParent, traceState, isRemote: true, out var context) ? context : default;
    }
}
