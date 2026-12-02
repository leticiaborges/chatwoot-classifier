using System.Net;
using System.Text;
using ChatwootClassifier.Chatwoot;
using Microsoft.Extensions.Options;

namespace ChatwootClassifier.Tests;

public class ChatwootClientTests
{
    private static readonly ChatwootOptions Options = new()
    {
        BaseUrl = "https://chatwoot.test",
        AccountId = 7,
        InboxIds = [3],
        ApiToken = "token",
    };

    private static (ChatwootClient Client, List<HttpRequestMessage> Requests) CreateClient(
        Func<HttpRequestMessage, string> respond, ChatwootOptions? options = null, List<string>? bodies = null)
    {
        var requests = new List<HttpRequestMessage>();
        var handler = new FakeHandler(req =>
        {
            requests.Add(req);
            if (req.Content is not null) bodies?.Add(req.Content.ReadAsStringAsync().GetAwaiter().GetResult());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(respond(req), Encoding.UTF8, "application/json"),
            };
        });
        var http = new HttpClient(handler) { BaseAddress = new Uri("https://chatwoot.test/") };
        return (new ChatwootClient(http, Microsoft.Extensions.Options.Options.Create(options ?? Options)), requests);
    }

    [Fact]
    public async Task Empty_inbox_list_sends_no_inbox_filter_and_returns_all_inboxes()
    {
        var from = new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
        var to = from.AddDays(1);
        var inside = from.AddHours(5).ToUnixTimeSeconds();
        var allInboxes = new ChatwootOptions { BaseUrl = "https://chatwoot.test", AccountId = 7, ApiToken = "token" };
        var bodies = new List<string>();

        var (client, _) = CreateClient(req => req.RequestUri!.Query switch
        {
            "?page=1" => $$"""
                { "payload": [
                  { "id": 10, "inbox_id": 3, "status": "open", "created_at": {{inside}} },
                  { "id": 12, "inbox_id": 4, "status": "open", "created_at": {{inside}} }
                ] }
                """,
            _ => """{ "payload": [] }""",
        }, allInboxes, bodies);

        var result = new List<ChatwootConversation>();
        await foreach (var c in client.GetConversationsAsync(from, to)) result.Add(c);

        Assert.True(allInboxes.AllInboxes);
        allInboxes.Validate(); // empty list is allowed
        Assert.Equal([10L, 12L], result.Select(c => c.Id));
        Assert.DoesNotContain("inbox_id", bodies[0]);
        Assert.Contains("created_at", bodies[0]);
    }

    [Fact]
    public async Task GetConversations_pages_until_empty_and_applies_exact_date_and_inbox_filter()
    {
        var from = new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
        var to = new DateTimeOffset(2026, 11, 2, 0, 0, 0, TimeSpan.Zero);
        var inside = from.AddHours(5).ToUnixTimeSeconds();
        var outside = to.AddHours(1).ToUnixTimeSeconds();

        var (client, requests) = CreateClient(req => req.RequestUri!.Query switch
        {
            "?page=1" => $$"""
                { "meta": {}, "payload": [
                  { "id": 10, "inbox_id": 3, "status": "resolved", "created_at": {{inside}}, "last_activity_at": {{inside}},
                    "meta": { "sender": { "id": 99, "name": "Fulano" } } },
                  { "id": 11, "inbox_id": 3, "status": "open", "created_at": {{outside}}, "last_activity_at": null },
                  { "id": 12, "inbox_id": 4, "status": "open", "created_at": {{inside}} }
                ] }
                """,
            _ => """{ "meta": {}, "payload": [] }""",
        });

        var result = new List<ChatwootConversation>();
        await foreach (var c in client.GetConversationsAsync(from, to)) result.Add(c);

        var only = Assert.Single(result);
        Assert.Equal(10, only.Id);
        Assert.Equal(99, only.Meta?.Sender?.Id);
        Assert.Equal(2, requests.Count);
        Assert.All(requests, r => Assert.Equal(HttpMethod.Post, r.Method));
        Assert.Equal("/api/v1/accounts/7/conversations/filter", requests[0].RequestUri!.AbsolutePath);
    }

    [Fact]
    public async Task GetMessages_pages_backwards_with_before_and_returns_oldest_first()
    {
        var (client, requests) = CreateClient(req => req.RequestUri!.Query switch
        {
            "" => """
                { "data": { "payload": [
                  { "id": 102, "content": "segunda", "message_type": 1, "private": false, "created_at": 1764000200, "sender_type": "User", "sender": { "name": "Agente" } },
                  { "id": 103, "content": null, "message_type": 2, "private": false, "created_at": "2025-11-24T16:05:00Z" }
                ] } }
                """,
            "?before=102" => """
                { "payload": [
                  { "id": 101, "content": "primeira", "message_type": 0, "private": false, "created_at": 1764000100, "sender_type": "Contact" }
                ] }
                """,
            _ => """{ "payload": [] }""",
        });

        var messages = await client.GetMessagesAsync(55);

        Assert.Equal([101L, 102L, 103L], messages.Select(m => m.Id));
        Assert.Equal(TimeSpan.Zero, messages[2].CreatedAt.Offset);
        Assert.Equal(3, requests.Count);
        Assert.Equal("?before=101", requests[2].RequestUri!.Query);
    }

    [Fact]
    public async Task Error_message_contains_status_but_not_body()
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent("secret body with personal data"),
        });
        var http = new HttpClient(handler) { BaseAddress = new Uri("https://chatwoot.test/") };
        var client = new ChatwootClient(http, Microsoft.Extensions.Options.Options.Create(Options));

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetMessagesAsync(1));

        Assert.Contains("401", ex.Message);
        Assert.DoesNotContain("secret", ex.Message);
    }

    [Theory]
    [InlineData("http://chatwoot.test")]
    [InlineData("")]
    public void Validate_rejects_non_https_or_missing_url(string url)
    {
        var options = new ChatwootOptions { BaseUrl = url, AccountId = 1, InboxIds = [1], ApiToken = "t" };
        Assert.Throws<InvalidOperationException>(options.Validate);
    }

    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(respond(request));
    }
}
