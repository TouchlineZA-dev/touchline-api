using System.Text.Json.Nodes;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Touchline.Api.Social;

/// <summary>
/// The shared error responses for social operations (/api/v1/social/...): RFC 7807 problem details with a stable
/// "code" (docs/api/errors.md, "Social"). Called by the API's operation transformer (OpenApiSetup.cs) for social paths
/// only, so the rest of the document is unchanged; social paths are in the document only when Social:Enabled is true
/// (docs/api/openapi-v1-social.json). The SignalR hub isn't part of OpenAPI; it's documented in docs/social/live-rooms.md.
/// </summary>
public static class SocialOpenApi
{
    public const string PathPrefix = "api/v1/social";

    public static bool IsSocialPath(string relativePath) => relativePath.StartsWith(PathPrefix, StringComparison.Ordinal);

    public static void Apply(OpenApiOperation operation, OpenApiOperationTransformerContext context)
    {
        var authed = context.Description.ActionDescriptor.EndpointMetadata.OfType<Microsoft.AspNetCore.Authorization.IAuthorizeData>().Any();
        var writes = context.Description.HttpMethod is "POST" or "PUT" or "PATCH";
        operation.Responses ??= new OpenApiResponses();
        Add(operation, "400", "The request can't be accepted (code: invalid_request, invalid_text, invalid_call, ...; 'errors' lists the problems). Language and link " +
            "refusals (blocked_content, keep_it_clean, keep_it_clean_cooldown, link_not_allowed) also carry message, strike and mutedUntil (docs/api/errors.md).",
            "invalid_request", 400, "The request can't be accepted");
        Add(operation, "404", "Not found (code: thread_not_found, post_not_found, call_not_found, room_not_found, fixture_not_found, ...)", "post_not_found", 404, "Not found");
        if (authed)
        {
            Add(operation, "401", "No usable token. code token_expired (retry: refresh): refresh the Supabase session and retry once. " +
                "code token_missing or token_invalid (retry: sign_in): sign in again.", "token_expired", 401, "Session expired", e => e["retry"] = "refresh");
            Add(operation, "403", "Not allowed (code: profile_required, account_suspended, account_deleted, not_author, not_a_member, not_moderator, " +
                "muted: with message, strike and mutedUntil)",
                "profile_required", 403, "Forbidden");
        }
        if (writes)
        {
            Add(operation, "409", "Conflict (code: call_locked, call_exists, already_voted, edit_window_closed, room_closed, already_reported, no_change, ...)",
                "call_locked", 409, "Conflict");
            Add(operation, "429", "Too many requests (code: rate_limited). Wait and retry; Retry-After says how long.", "rate_limited", 429, "Too many requests");
        }
        Add(operation, "503", "Database or schema not available (code: database_unavailable, schema_not_ready)", "database_unavailable", 503, "Service unavailable");
    }

    private static void Add(OpenApiOperation operation, string status, string description, string? code, int statusCode, string title,
        Action<JsonObject>? extra = null)
    {
        if (operation.Responses!.ContainsKey(status)) return;
        var example = new JsonObject
        {
            ["type"] = "https://tools.ietf.org/html/rfc9110",
            ["title"] = title,
            ["status"] = statusCode,
            ["detail"] = "Human-readable explanation.",
        };
        if (code is not null) example["code"] = code;
        extra?.Invoke(example);
        operation.Responses[status] = new OpenApiResponse
        {
            Description = description,
            Content = new Dictionary<string, OpenApiMediaType>
            {
                ["application/problem+json"] = new OpenApiMediaType { Example = example },
            },
        };
    }
}
