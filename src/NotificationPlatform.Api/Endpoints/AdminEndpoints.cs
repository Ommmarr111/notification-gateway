using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http.HttpResults;
using NotificationPlatform.Infrastructure.Admin;
using RabbitMQ.Client.Exceptions;

namespace NotificationPlatform.Api.Endpoints;

/// <summary>
/// Operational endpoints, protected by a shared key in <c>X-Admin-Key</c> (config <c>Admin:ApiKey</c>).
/// When no key is configured they are not mapped at all: fail closed.
/// </summary>
internal static class AdminEndpoints
{
    public const string AdminKeyHeader = "X-Admin-Key";
    public const int DefaultReplayLimit = 100;

    public static IEndpointRouteBuilder MapAdminEndpoints(this IEndpointRouteBuilder app)
    {
        var key = app.ServiceProvider.GetRequiredService<IConfiguration>()["Admin:ApiKey"];
        if (string.IsNullOrWhiteSpace(key))
        {
            return app;
        }

        var group = app.MapGroup("/api/admin").AddEndpointFilter(new AdminKeyFilter(key));
        group.MapGet("/queues", GetQueuesAsync).WithName("GetQueues");
        group.MapPost("/dlq/replay", ReplayAsync).WithName("ReplayDeadLetters");
        return app;
    }

    private static async Task<Results<Ok<QueueOverview>, ProblemHttpResult>> GetQueuesAsync(
        QueueAdministration admin, CancellationToken ct)
    {
        try
        {
            return TypedResults.Ok(await admin.GetOverviewAsync(ct));
        }
        catch (Exception ex) when (IsBrokerFailure(ex))
        {
            return BrokerUnavailable(ex);
        }
    }

    /// <param name="limit">Max dead letters to inspect (1-1000, default 100).</param>
    private static async Task<Results<Ok<DeadLetterReplayReport>, ProblemHttpResult>> ReplayAsync(
        QueueAdministration admin, CancellationToken ct, int? limit = null)
    {
        if (limit is < 1 or > QueueAdministration.MaxReplayLimit)
        {
            return TypedResults.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                type: "admin.invalid_limit",
                title: "Invalid limit.",
                detail: $"limit must be between 1 and {QueueAdministration.MaxReplayLimit}.");
        }

        try
        {
            return TypedResults.Ok(await admin.ReplayDeadLettersAsync(limit ?? DefaultReplayLimit, ct));
        }
        catch (Exception ex) when (IsBrokerFailure(ex))
        {
            return BrokerUnavailable(ex);
        }
    }

    private static bool IsBrokerFailure(Exception ex) =>
        ex is BrokerUnreachableException or AlreadyClosedException or OperationInterruptedException;

    private static ProblemHttpResult BrokerUnavailable(Exception ex) =>
        TypedResults.Problem(
            statusCode: StatusCodes.Status503ServiceUnavailable,
            type: "admin.broker_unavailable",
            title: "RabbitMQ is unavailable.",
            detail: ex.Message);

    private sealed class AdminKeyFilter(string expectedKey) : IEndpointFilter
    {
        private readonly byte[] _expected = Encoding.UTF8.GetBytes(expectedKey);

        public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
        {
            var provided = context.HttpContext.Request.Headers[AdminKeyHeader].ToString();

            // Constant-time comparison: don't leak how much of the key matched.
            return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(provided), _expected)
                ? await next(context)
                : TypedResults.Problem(
                    statusCode: StatusCodes.Status401Unauthorized,
                    type: "admin.unauthorized",
                    title: $"A valid {AdminKeyHeader} header is required.");
        }
    }
}
