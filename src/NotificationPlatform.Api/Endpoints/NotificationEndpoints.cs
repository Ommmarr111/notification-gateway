using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using NotificationPlatform.Application.Notifications.Get;
using NotificationPlatform.Application.Notifications.Submit;
using NotificationPlatform.Application.Abstractions;
using NotificationPlatform.Infrastructure.Observability;

namespace NotificationPlatform.Api.Endpoints;

internal static class NotificationEndpoints
{
    public const string TenantHeader = "X-Tenant-Id";
    public const string IdempotencyKeyHeader = "Idempotency-Key";
    public const string ReplayedHeader = "Idempotent-Replayed";

    public const string MissingHeaderError = "request.missing_header";
    public const string IdempotencyKeyMismatchError = "notification.idempotency_key_mismatch";
    public const string RateLimitedError = "rate_limit.exceeded";
    public const string QuotaExceededError = "rate_limit.quota_exceeded";

    public static IEndpointRouteBuilder MapNotificationEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/notifications");
        group.MapPost("/", SubmitAsync).WithName("SubmitNotification");
        group.MapGet("/{id:guid}", GetAsync).WithName("GetNotification");
        return app;
    }

    /// <summary>
    /// 202: accepted (or an idempotent replay of an earlier accept — same body, plus <c>Idempotent-Replayed: true</c>).
    /// 400: missing header / invalid input. 422: the key was already used for a different request.
    /// 429: the tenant's rate limit or daily quota is exhausted (with <c>Retry-After</c>).
    /// </summary>
    private static async Task<Results<Accepted<SubmitNotificationResponse>, ProblemHttpResult>> SubmitAsync(
        [FromHeader(Name = TenantHeader)] string? tenantId,
        [FromHeader(Name = IdempotencyKeyHeader)] string? idempotencyKey,
        SubmitNotificationRequest request,
        SubmitNotificationHandler handler,
        HttpContext http,
        CancellationToken ct)
    {
        if (MissingHeader(tenantId, idempotencyKey) is { } missing)
        {
            return missing;
        }

        var result = await handler.HandleAsync(
            new SubmitNotificationCommand(tenantId, idempotencyKey, request.Recipient, request.Subject, request.Body), ct);

        PlatformTelemetry.Submissions.Add(1, new KeyValuePair<string, object?>("outcome", OutcomeTag(result)));

        switch (result.Status)
        {
            case SubmitNotificationStatus.RateLimited:
                return RateLimited(result.RateLimit!, http);

            case SubmitNotificationStatus.IdempotencyKeyMismatch:
                return TypedResults.Problem(
                    statusCode: StatusCodes.Status422UnprocessableEntity,
                    type: IdempotencyKeyMismatchError,
                    title: "Idempotency key reuse.",
                    detail: $"The {IdempotencyKeyHeader} was already used for a different request. Use a new key for a new notification.",
                    extensions: new Dictionary<string, object?> { ["code"] = IdempotencyKeyMismatchError });

            case SubmitNotificationStatus.Replayed:
                http.Response.Headers[ReplayedHeader] = "true";
                break;
        }

        return TypedResults.Accepted(
            $"/api/notifications/{result.NotificationId}",
            new SubmitNotificationResponse(result.NotificationId));
    }

    private static async Task<Results<Ok<NotificationDetails>, NotFound, ProblemHttpResult>> GetAsync(
        Guid id,
        [FromHeader(Name = TenantHeader)] string? tenantId,
        GetNotificationHandler handler,
        CancellationToken ct)
    {
        if (MissingHeader(tenantId, "n/a") is { } missing)
        {
            return missing;
        }

        var details = await handler.HandleAsync(new GetNotificationQuery(tenantId, id), ct);
        return details is null ? TypedResults.NotFound() : TypedResults.Ok(details);
    }

    private static ProblemHttpResult RateLimited(RateLimitDecision decision, HttpContext http)
    {
        var seconds = (int)Math.Max(1, Math.Ceiling(decision.RetryAfter.TotalSeconds));
        http.Response.Headers.RetryAfter = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);

        var (code, detail) = decision.Rejection == RateLimitRejection.Quota
            ? (QuotaExceededError, "The tenant's daily quota for this channel is used up.")
            : (RateLimitedError, "Too many requests for this tenant and channel.");

        return TypedResults.Problem(
            statusCode: StatusCodes.Status429TooManyRequests,
            type: code,
            title: "Too many requests.",
            detail: $"{detail} Retry after {seconds}s.",
            extensions: new Dictionary<string, object?> { ["code"] = code, ["retryAfterSeconds"] = seconds });
    }

    private static string OutcomeTag(SubmitNotificationResult result) => result.Status switch
    {
        SubmitNotificationStatus.Accepted => "accepted",
        SubmitNotificationStatus.Replayed => "replayed",
        SubmitNotificationStatus.IdempotencyKeyMismatch => "mismatch",
        _ => result.RateLimit?.Rejection == RateLimitRejection.Quota ? "quota_exceeded" : "rate_limited",
    };

    private static ProblemHttpResult? MissingHeader(string? tenantId, string? idempotencyKey)
    {
        var header = string.IsNullOrEmpty(tenantId) ? TenantHeader
            : string.IsNullOrEmpty(idempotencyKey) ? IdempotencyKeyHeader
            : null;

        return header is null
            ? null
            : TypedResults.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                type: MissingHeaderError,
                title: "Missing required header.",
                detail: $"The '{header}' header is required.",
                extensions: new Dictionary<string, object?> { ["code"] = MissingHeaderError });
    }
}

internal sealed record SubmitNotificationRequest(string? Recipient, string? Subject, string? Body);

internal sealed record SubmitNotificationResponse(Guid Id);
