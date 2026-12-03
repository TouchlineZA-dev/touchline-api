using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Touchline.Api.Social.Services;
using Touchline.Api.Social.Users;

namespace Touchline.Api.Social.Controllers;

public sealed record CreatePostRequest(string? Body, long? ParentId);

public sealed record EditPostRequest(string? Body);

public sealed record VoteRequest([System.ComponentModel.DataAnnotations.Required] bool? Up);

/// <summary>Posts, replies, edits and upvotes. The author is always the token's user.</summary>
[ApiController]
[Route("api/v1/social")]
public sealed class PostsController(PostService posts, SocialUserService users) : ControllerBase
{
    /// <summary>Post a take, or reply with parentId (replies are one level deep).</summary>
    [HttpPost("threads/{threadId:long}/posts")]
    [Authorize]
    [EnableRateLimiting(SocialRateLimitPolicies.Posts)]
    public async Task<ActionResult<PostView>> Create(long threadId, CreatePostRequest request, CancellationToken ct)
    {
        var me = await users.RequireAsync(ct);
        var post = await posts.CreateAsync(threadId, me.Id, request.Body, request.ParentId, ct);
        return CreatedAtAction(nameof(Get), new { id = post.Id }, post);
    }

    [HttpGet("posts/{id:long}")]
    public async Task<PostView> Get(long id, CancellationToken ct) => await posts.GetAsync(id, await users.ViewerAsync(ct), ct);

    /// <summary>Replies to a top-level post, oldest first.</summary>
    [HttpGet("posts/{id:long}/replies")]
    public async Task<Paged<PostView>> Replies(long id, [FromQuery] int? page, CancellationToken ct) =>
        await posts.RepliesAsync(id, page, await users.ViewerAsync(ct), ct);

    /// <summary>Edit your own take within the edit window. Saved as a signed revision; the original stays.</summary>
    [HttpPatch("posts/{id:long}")]
    [Authorize]
    [EnableRateLimiting(SocialRateLimitPolicies.Posts)]
    public async Task<PostView> Edit(long id, EditPostRequest request, CancellationToken ct) =>
        await posts.EditAsync(id, (await users.RequireAsync(ct)).Id, request.Body, ct);

    /// <summary>The original and every edit.</summary>
    [HttpGet("posts/{id:long}/revisions")]
    public async Task<IReadOnlyList<RevisionView>> Revisions(long id, CancellationToken ct) => await posts.RevisionsAsync(id, await users.ViewerAsync(ct), ct);

    /// <summary>Upvote a take ({"up": true}) or withdraw the upvote ({"up": false}).</summary>
    [HttpPut("posts/{id:long}/vote")]
    [Authorize]
    [EnableRateLimiting(SocialRateLimitPolicies.Votes)]
    public async Task<VoteResult> Vote(long id, VoteRequest request, CancellationToken ct) =>
        await posts.VoteAsync(id, (await users.RequireAsync(ct)).Id, request.Up!.Value, ct);
}
