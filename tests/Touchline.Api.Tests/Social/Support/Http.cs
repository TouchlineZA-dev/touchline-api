using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Touchline.Api.Tests.Social.Support;

/// <summary>Small JSON helpers for API tests.</summary>
public static class Http
{
    public sealed record Result(HttpStatusCode Status, JsonElement Body)
    {
        public string? Code => Body.ValueKind == JsonValueKind.Object && Body.TryGetProperty("code", out var c) ? c.GetString() : null;

        public Result Expect(HttpStatusCode status)
        {
            Assert.True(Status == status, $"Expected {(int)status} but got {(int)Status}: {Body}");
            return this;
        }
    }

    public static async Task<Result> Read(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        var body = string.IsNullOrWhiteSpace(text) ? default : JsonDocument.Parse(text).RootElement.Clone();
        return new Result(response.StatusCode, body);
    }

    public static async Task<Result> GetJson(this SocialApiFactory api, string url, string? token = null) =>
        await Read(await api.ClientWithToken(token).GetAsync(url));

    public static async Task<Result> PostJson(this SocialApiFactory api, string url, object? body, string? token = null) =>
        await Read(await api.ClientWithToken(token).PostAsJsonAsync(url, body));

    public static async Task<Result> PutJson(this SocialApiFactory api, string url, object? body, string? token = null) =>
        await Read(await api.ClientWithToken(token).PutAsJsonAsync(url, body));

    public static async Task<Result> PatchJson(this SocialApiFactory api, string url, object? body, string? token = null) =>
        await Read(await api.ClientWithToken(token).PatchAsJsonAsync(url, body));

    public static long Long(this JsonElement e, string name) => e.GetProperty(name).GetInt64();

    public static int Int(this JsonElement e, string name) => e.GetProperty(name).GetInt32();

    public static string? Str(this JsonElement e, string name) => e.GetProperty(name).GetString();

    public static bool Bool(this JsonElement e, string name) => e.GetProperty(name).GetBoolean();

    public static bool IsNull(this JsonElement e, string name) => e.GetProperty(name).ValueKind == JsonValueKind.Null;
}
