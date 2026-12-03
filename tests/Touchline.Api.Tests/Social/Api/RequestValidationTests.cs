using Touchline.Api.Tests.Auth;
using System.Net;
using Touchline.Api.Tests.Social.Support;

namespace Touchline.Api.Tests.Social.Api;

/// <summary>
/// Request bodies the API can't read are 400 invalid_request before any database work, so these run without a
/// database. (A validation attribute on a record property instead of its constructor parameter makes ASP.NET throw
/// a 500 at model binding; this catches that.)
/// </summary>
public sealed class RequestValidationTests : IDisposable
{
    private readonly TestTokens _tokens = new();
    private readonly SocialApiFactory _api;

    public RequestValidationTests() => _api = new SocialApiFactory(SocialApiFactory.NoDatabase, _tokens);

    public void Dispose() => _api.Dispose();

    [Theory]
    [InlineData("PUT", "/api/v1/social/posts/1/vote", "{}")]
    [InlineData("PUT", "/api/v1/social/posts/1/vote", "{\"up\": \"maybe\"}")]
    [InlineData("POST", "/api/v1/social/threads/1/posts", "not json")]
    [InlineData("PATCH", "/api/v1/social/posts/1", "[1,2]")]
    public async Task Unreadable_bodies_are_400_invalid_request(string method, string url, string body)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), url)
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
        };
        var response = await Http.Read(await _api.ClientWithToken(_tokens.Create(Guid.NewGuid(), null)).SendAsync(request));
        response.Expect(HttpStatusCode.BadRequest);
        Assert.Equal("invalid_request", response.Code);
    }
}
