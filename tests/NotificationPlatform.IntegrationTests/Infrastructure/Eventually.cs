namespace NotificationPlatform.IntegrationTests.Infrastructure;

internal static class Eventually
{
    public static async Task<T> MatchesAsync<T>(
        Func<Task<T>> probe, Func<T, bool> condition, string because, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(30));
        var ct = TestContext.Current.CancellationToken;
        T last;
        do
        {
            last = await probe();
            if (condition(last))
            {
                return last;
            }

            await Task.Delay(100, ct);
        }
        while (DateTime.UtcNow < deadline);

        throw new TimeoutException($"Timed out waiting until {because}. Last value: {last}");
    }

    public static Task TrueAsync(Func<bool> condition, string because, TimeSpan? timeout = null) =>
        MatchesAsync(() => Task.FromResult(condition()), ok => ok, because, timeout);
}
