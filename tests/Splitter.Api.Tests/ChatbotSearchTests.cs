using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Splitter.Api.Ai;

namespace Splitter.Api.Tests;

public class ChatbotSearchTests
{
    private const string Hits = """
        {"result":[
          {"score":0.9,"payload":{"sourceTable":"expenses","sourceId":"secret"}},
          {"score":0.8,"payload":{"sourceTable":"settlements","sourceId":"s1"}},
          {"score":0.7,"payload":{"sourceTable":"expenses","sourceId":"e1"}}]}
        """;

    // Convex leaves out "secret" because the user is not part of it.
    private readonly FakeConvex _convex = new(path => path switch
    {
        "users:getCurrentUser" => """{"_id":"user-a"}""",
        "chatbot:getRecordsByIdsForCurrentUser" => """
            {"expenses":[{"id":"e1","description":"Scuba diving","amount":4000}],
             "settlements":[{"id":"s1","paidByName":"Rahul","receivedByName":"Priya","amount":500}]}
            """,
        _ => "{}",
    });

    // The model asks for a search, trying to name another user, and then answers.
    private readonly FakeHttp _groq = new(request => (HttpStatusCode.OK,
        request.Json.GetProperty("messages").GetArrayLength() == 2
            ? """
              {"choices":[{"message":{"tool_calls":[{"id":"c1","function":{"name":"search_related",
              "arguments":"{\"question\":\"beach trip\",\"userId\":\"user-b\",\"limit\":500}"}}]}}]}
              """
            : """{"choices":[{"message":{"content":"Here you go."}}]}"""));

    private async Task<(JsonElement Result, FakeHttp Qdrant)> AskAsync(FakeHttp? ollama = null)
    {
        var config = TestConfig.Create();
        var qdrant = FakeHttp.Ok(Hits);
        var chatbot = new ChatbotService(
            _convex,
            new OllamaClient(new HttpClient(ollama ?? FakeHttp.Ollama()), config),
            new QdrantClient(new HttpClient(qdrant), config),
            new GroqClient(new HttpClient(_groq), config),
            new FoundryAgentClient(config, null),
            NullLogger<ChatbotService>.Instance);
        var result = await chatbot.AskAsync("show my beach trip", "token-a", CancellationToken.None);
        return (JsonSerializer.SerializeToElement(result), qdrant);
    }

    private string ToolResult() => _groq.Requests[1].Json.GetProperty("messages")[3].GetProperty("content").GetString()!;

    [Fact]
    public async Task User_comes_from_the_login_not_from_the_model()
    {
        var (_, qdrant) = await AskAsync();

        var search = Assert.Single(qdrant.Requests);
        Assert.Contains("user-a", search.Body);
        Assert.DoesNotContain("user-b", search.Body);
        Assert.Equal(20, search.Json.GetProperty("limit").GetInt32());
        Assert.All(_convex.Calls, call => Assert.Equal("token-a", call.Token));
    }

    [Fact]
    public async Task Record_rejected_by_convex_reaches_neither_the_model_nor_the_sources()
    {
        var (result, _) = await AskAsync();

        Assert.DoesNotContain("secret", ToolResult());
        Assert.DoesNotContain("secret", result.GetRawText());
    }

    [Fact]
    public async Task Sources_keep_the_search_order()
    {
        var (result, _) = await AskAsync();

        Assert.True(result.GetProperty("ragUsed").GetBoolean());
        Assert.Equal(
            ["Rahul paid Priya, ₹500.00", "Scuba diving, ₹4000.00"],
            result.GetProperty("sources").EnumerateArray().Select(s => s.GetProperty("payload").GetProperty("text").GetString()));
    }

    [Fact]
    public async Task Chat_still_answers_when_search_is_down()
    {
        var (result, _) = await AskAsync(new FakeHttp(_ => (HttpStatusCode.ServiceUnavailable, "down")));

        Assert.Equal("Here you go.", result.GetProperty("answer").GetString());
        Assert.Contains("unavailable", ToolResult());
    }
}
