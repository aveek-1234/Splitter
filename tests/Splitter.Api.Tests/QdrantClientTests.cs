using Splitter.Api.Ai;

namespace Splitter.Api.Tests;

public class QdrantClientTests
{
    [Fact]
    public async Task Search_only_covers_records_of_the_given_user()
    {
        var http = FakeHttp.Ok("""{"result":[]}""");

        await new QdrantClient(new HttpClient(http), TestConfig.Create()).SearchAsync([0.1f], "user-a", 8);

        var condition = Assert.Single(http.Requests).Json
            .GetProperty("filter").GetProperty("must").EnumerateArray().Single();
        Assert.Equal("participantIds", condition.GetProperty("key").GetString());
        Assert.Equal("user-a", condition.GetProperty("match").GetProperty("value").GetString());
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public async Task Search_without_a_user_is_refused(string userId)
    {
        var http = FakeHttp.Ok();
        var qdrant = new QdrantClient(new HttpClient(http), TestConfig.Create());

        await Assert.ThrowsAnyAsync<ArgumentException>(() => qdrant.SearchAsync([0.1f], userId, 8));
        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task Delete_sends_the_id_as_points()
    {
        var http = FakeHttp.Ok();

        await new QdrantClient(new HttpClient(http), TestConfig.Create()).DeleteAsync("point-1");

        var points = Assert.Single(http.Requests).Json.GetProperty("points");
        Assert.Equal("point-1", points.EnumerateArray().Single().GetString());
    }
}
