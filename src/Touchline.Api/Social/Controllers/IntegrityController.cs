using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Touchline.Api.Social.Services;
using Touchline.Social.Core.Integrity;

namespace Touchline.Api.Social.Controllers;

public sealed record PublicKeysResponse(IReadOnlyList<PublicKeyResponse> Keys);

/// <param name="Spki">SubjectPublicKeyInfo, base64 (the body of a PEM "PUBLIC KEY").</param>
/// <param name="X">JWK x, base64url.</param>
/// <param name="Y">JWK y, base64url.</param>
public sealed record PublicKeyResponse(string Id, string Alg, string Crv, string Spki, string X, string Y, bool Active);

/// <summary>Public verification material. No sign-in: anyone can check a signature.</summary>
[ApiController]
[Route("api/v1/social/integrity")]
public sealed class IntegrityController(IntegrityKeys keys, VerificationService verification, Touchline.Api.Social.Users.SocialUserService users) : ControllerBase
{
    /// <summary>Every key that has signed records: the active one and older ones kept for verification.</summary>
    [HttpGet("keys")]
    public PublicKeysResponse GetKeys() => new(keys.Signing.PublicKeys()
        .Select(k => new PublicKeyResponse(k.KeyId, SigningKeyRing.Algorithm, SigningKeyRing.Curve, k.Spki, k.X, k.Y, k.Active))
        .ToList());

    /// <summary>Recompute a record from its row and check it against its hash, ledger entry and signature.</summary>
    [HttpGet("records/{type}/{id:long}")]
    [EnableRateLimiting(SocialRateLimitPolicies.Verification)]
    public async Task<RecordVerification> Record(string type, long id, CancellationToken ct) => await verification.RecordAsync(type, id, await users.ViewerAsync(ct), ct);

    /// <summary>Check a stretch of a chain (links, entry hashes, signatures). limit max 5000; continue from nextFromSeq.</summary>
    [HttpGet("chains/{chain}/verify")]
    [EnableRateLimiting(SocialRateLimitPolicies.Verification)]
    public async Task<ChainVerification> Chain(string chain, [FromQuery] long? fromSeq, [FromQuery] int? limit, CancellationToken ct) =>
        await verification.ChainAsync(chain, fromSeq, limit, await users.ViewerAsync(ct), ct);

    /// <summary>The newest signed checkpoint (the daily social-ledger workflow publishes this).</summary>
    [HttpGet("checkpoints/latest")]
    public Task<CheckpointView> LatestCheckpoint(CancellationToken ct) => verification.LatestCheckpointAsync(ct);

    [HttpGet("checkpoints")]
    public Task<Paged<CheckpointView>> Checkpoints([FromQuery] int? page, [FromQuery] int? pageSize, CancellationToken ct) =>
        verification.CheckpointsAsync(page, pageSize, ct);
}
