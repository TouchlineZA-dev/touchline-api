using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Touchline.Api.Tests.Social.Support;

namespace Touchline.Api.Tests.Social.Db;

/// <summary>GET /api/v1/social/me against a real database, connecting as social_api_user.</summary>
[Collection(DbCollection.Name)]
public sealed class MeEndpointTests(PostgresFixture db)
{
    private async Task<(HttpStatusCode Status, JsonElement Body)> GetMe(string token)
    {
        var response = await db.Api.ClientWithToken(token).GetAsync("/api/v1/social/me");
        return (response.StatusCode, await response.Content.ReadFromJsonAsync<JsonElement>());
    }

    [SkippableFact]
    public async Task Me_returns_the_profile_touchline_api_created()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var user = await db.NewUserAsync();
        var (status, body) = await GetMe(user.Token);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(user.Id, body.GetProperty("userId").GetInt32());
        Assert.Equal(user.Username, body.GetProperty("username").GetString());
        Assert.False(body.GetProperty("isModerator").GetBoolean());
    }

    [SkippableFact]
    public async Task Me_without_a_profile_is_403_profile_required_and_creates_nothing()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var sub = Guid.NewGuid();
        var (status, body) = await GetMe(db.Tokens.Create(sub, "new@example.invalid"));
        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Equal("profile_required", body.GetProperty("code").GetString());
        Assert.Equal(0L, await db.ScalarAsync<long>("SELECT count(*) FROM app.users WHERE auth_user_id = $1", sub));
    }

    [SkippableFact]
    public async Task Suspended_and_deleted_accounts_are_refused()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        Assert.Equal("account_suspended", (await GetMe((await db.NewUserAsync(suspended: true)).Token)).Body.GetProperty("code").GetString());
        Assert.Equal("account_suspended", (await GetMe((await db.NewUserAsync(active: false)).Token)).Body.GetProperty("code").GetString());
        Assert.Equal("account_deleted", (await GetMe((await db.NewUserAsync(deleted: true)).Token)).Body.GetProperty("code").GetString());
    }

    [SkippableFact]
    public async Task Admins_and_listed_moderators_are_moderators()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var admin = await db.NewUserAsync(isAdmin: true);
        Assert.True((await GetMe(admin.Token)).Body.GetProperty("isModerator").GetBoolean());

        var listed = await db.NewUserAsync();
        await db.ExecAsync("INSERT INTO social.moderators (user_id, granted_by) VALUES ($1, 'test')", listed.Id);
        Assert.True((await GetMe(listed.Token)).Body.GetProperty("isModerator").GetBoolean());
    }

    [SkippableFact]
    public async Task Health_is_ok_with_the_database()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var response = await db.Api.CreateClient().GetAsync("/api/v1/social/health");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("ok", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString());
    }

    [SkippableFact]
    public async Task The_api_role_cannot_read_private_user_columns()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        await using var conn = new Npgsql.NpgsqlConnection(db.Db.ApiConnectionString);
        await conn.OpenAsync();
        await using var cmd = new Npgsql.NpgsqlCommand("SELECT email FROM app.users LIMIT 1", conn);
        var ex = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => cmd.ExecuteScalarAsync());
        Assert.Equal("42501", ex.SqlState);
    }
}
