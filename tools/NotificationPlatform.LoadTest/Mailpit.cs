using System.Net.Http.Json;
using System.Text.Json.Serialization;

namespace NotificationPlatform.LoadTest;

/// <summary>Minimal client for Mailpit's REST API (search + paging).</summary>
internal sealed class Mailpit(HttpClient http)
{
    private const int PageSize = 1000;

    public async Task<int> CountAsync(string query, CancellationToken ct)
    {
        var page = await SearchAsync(query, start: 0, limit: 1, ct);
        return page.MessagesCount;
    }

    public async Task<List<MailpitMessage>> GetAllAsync(string query, CancellationToken ct)
    {
        var all = new List<MailpitMessage>();
        for (var start = 0; ; start += PageSize)
        {
            var page = await SearchAsync(query, start, PageSize, ct);
            all.AddRange(page.Messages);
            if (page.Messages.Count < PageSize)
            {
                return all;
            }
        }
    }

    private async Task<SearchResult> SearchAsync(string query, int start, int limit, CancellationToken ct) =>
        (await http.GetFromJsonAsync<SearchResult>(
            $"api/v1/search?query={Uri.EscapeDataString(query)}&start={start}&limit={limit}", ct))!;

    private sealed record SearchResult(
        [property: JsonPropertyName("messages_count")] int MessagesCount,
        [property: JsonPropertyName("messages")] List<MailpitMessage> Messages);
}

internal sealed record MailpitMessage(
    [property: JsonPropertyName("MessageID")] string MessageId,
    [property: JsonPropertyName("Subject")] string Subject,
    [property: JsonPropertyName("Created")] DateTimeOffset Created);
