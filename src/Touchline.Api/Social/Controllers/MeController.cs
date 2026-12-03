using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Touchline.Api.Social.Users;

namespace Touchline.Api.Social.Controllers;

public sealed record MeResponse(int UserId, string Username, bool IsModerator);

[ApiController]
[Authorize]
[Route("api/v1/social/me")]
public sealed class MeController(SocialUserService users) : ControllerBase
{
    /// <summary>Who the caller is to this service. 403 profile_required until touchline-api has created the profile.</summary>
    [HttpGet]
    public async Task<MeResponse> Get(CancellationToken ct)
    {
        var me = await users.RequireAsync(ct);
        return new MeResponse(me.Id, me.Username, me.IsModerator);
    }
}
