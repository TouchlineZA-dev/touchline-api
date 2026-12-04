namespace Touchline.Api.Social.Data;

/// <summary>
/// SQL fragments for migration 022 (Fan Zone) shared by the read paths. Before 022 is live they fall back to what the
/// queries did before: nothing is removed, nobody is blocked, every room member counts.
/// </summary>
public static class FanZoneSql
{
    /// <summary>True when the author removed this post or room message (a signed author_remove record exists).</summary>
    public static string Removed(bool fanZone, string targetType, string idExpr) => fanZone
        ? $"EXISTS (SELECT 1 FROM social.author_removals ar WHERE ar.target_type = '{targetType}' AND ar.target_id = {idExpr})"
        : "false";

    /// <summary>True when the caller (@me) has blocked this author. Needs the @me parameter (NULL when anonymous).</summary>
    public static string BlockedByMe(bool fanZone, string authorExpr) => fanZone
        ? $"(@me::integer IS NOT NULL AND EXISTS (SELECT 1 FROM social.blocks_current bc WHERE bc.blocker_id = @me::integer AND bc.blocked_id = {authorExpr}))"
        : "false";

    /// <summary>The current members of rooms: those who haven't left (022), or every member before it.</summary>
    public static string Members(bool fanZone) => fanZone ? "social.room_members_current" : "social.room_members";
}
