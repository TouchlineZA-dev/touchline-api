using Touchline.Api.Users;
using Touchline.Api.Social.Data;
using Touchline.Api.Social.Services;

namespace Touchline.Api.Social.Users;

/// <summary>Who is reading: a user id (null when anonymous) and whether they're a moderator.</summary>
public sealed record Viewer(int? Id, bool IsModerator)
{
    public static readonly Viewer Anonymous = new(null, false);

    public static Viewer Of(int userId) => new(userId, false);
}

/// <summary>The caller's app.users row, reduced to what this service may read.</summary>
public sealed record SocialUser(int Id, string Username, bool IsAdmin, bool IsModerator, int? FavouriteClubId);

/// <summary>
/// Finds the caller's app.users row by auth_user_id (the token's sub). touchline-api creates that row at sign-in
/// (GET /api/v1/me); this service never creates or changes it. Only granted columns are selected, never *;
/// optional columns (is_admin, suspended_at, deleted_at, favourite_club_id) are selected only when they're live.
/// </summary>
public sealed class SocialUserService(Db db, SchemaInfo schema, CurrentUser current)
{
    public const string ProfileRequired = "profile_required";
    public const string AccountSuspended = "account_suspended";
    public const string AccountDeleted = "account_deleted";

    private SocialUser? _cached;

    /// <summary>The signed-in caller, or a 403 problem (profile_required, account_suspended, account_deleted).</summary>
    public async Task<SocialUser> RequireAsync(CancellationToken ct = default)
    {
        if (_cached is not null) return _cached;
        var sub = current.AuthUserId ?? throw new ApiProblem(StatusCodes.Status401Unauthorized, AuthChallenge.TokenInvalid,
            "Invalid token", "The access token has no valid user id.");
        _cached = await FindAsync(sub, ct);
        return _cached;
    }

    /// <summary>The caller, who must be a moderator (app.users.is_admin or a social.moderators row); otherwise 403 not_moderator.</summary>
    public async Task<SocialUser> RequireModeratorAsync(CancellationToken ct = default)
    {
        var me = await RequireAsync(ct);
        return me.IsModerator ? me : throw ApiProblem.Forbidden("not_moderator", "Only moderators can do this.");
    }

    /// <summary>
    /// Who is reading, for public routes: the signed-in fan and whether they moderate, or anonymous. Moderators see the
    /// content of hidden threads, posts and rooms (marked isHidden); everyone else gets placeholders.
    /// </summary>
    public async Task<Viewer> ViewerAsync(CancellationToken ct = default)
    {
        if (!current.IsAuthenticated || current.AuthUserId is null) return Viewer.Anonymous;
        try
        {
            var me = await RequireAsync(ct);
            return new Viewer(me.Id, me.IsModerator);
        }
        catch (ApiProblem)
        {
            return Viewer.Anonymous;
        }
    }

    /// <summary>
    /// For public reads: the caller's user id when a valid token with a usable profile was sent, otherwise null
    /// (never a 403: reading doesn't need a profile).
    /// </summary>
    public async Task<int?> OptionalIdAsync(CancellationToken ct = default)
    {
        if (!current.IsAuthenticated || current.AuthUserId is null) return null;
        try
        {
            return (await RequireAsync(ct)).Id;
        }
        catch (ApiProblem)
        {
            return null;
        }
    }

    /// <summary>Looks up any Supabase user (the hub uses this with the connection's user).</summary>
    public async Task<SocialUser> FindAsync(Guid authUserId, CancellationToken ct = default)
    {
        var hasAdmin = await schema.HasColumnAsync("app", "users", "is_admin", ct);
        var hasSuspended = await schema.HasColumnAsync("app", "users", "suspended_at", ct);
        var hasDeleted = await schema.HasColumnAsync("app", "users", "deleted_at", ct);
        var hasClub = await schema.HasColumnAsync("app", "users", "favourite_club_id", ct);
        var hasModerators = await schema.HasTableAsync("social", "moderators", ct);

        var sql = $"""
            SELECT u.id, u.username, u.is_active,
                   {(hasAdmin ? "u.is_admin" : "false")} AS is_admin,
                   {(hasSuspended ? "u.suspended_at IS NOT NULL" : "false")} AS suspended,
                   {(hasDeleted ? "u.deleted_at IS NOT NULL" : "false")} AS deleted,
                   {(hasClub ? "u.favourite_club_id" : "NULL::integer")} AS favourite_club_id,
                   {(hasModerators ? "EXISTS (SELECT 1 FROM social.moderators m WHERE m.user_id = u.id)" : "false")} AS listed_moderator
            FROM app.users u
            WHERE u.auth_user_id = @sub
            """;
        var row = await db.SingleAsync(sql, new { sub = authUserId }, r => new
        {
            Id = r.Get<int>("id"),
            Username = r.Get<string>("username"),
            IsActive = r.Get<bool>("is_active"),
            IsAdmin = r.Get<bool>("is_admin"),
            Suspended = r.Get<bool>("suspended"),
            Deleted = r.Get<bool>("deleted"),
            Club = r.Opt<int>("favourite_club_id"),
            Listed = r.Get<bool>("listed_moderator"),
        }, ct);

        if (row is null)
        {
            throw ApiProblem.Forbidden(ProfileRequired,
                "No Touchline profile for this account yet. Open the app (GET /api/v1/me on touchline-api) to create it, then retry.");
        }
        if (row.Deleted) throw ApiProblem.Forbidden(AccountDeleted, "This account has been deleted.");
        // is_active = false is treated like a suspension (decision for the team, sprint-1 report).
        if (row.Suspended || !row.IsActive) throw ApiProblem.Forbidden(AccountSuspended, "This account is suspended.");

        return new SocialUser(row.Id, row.Username, row.IsAdmin, row.IsAdmin || row.Listed, row.Club);
    }
}
