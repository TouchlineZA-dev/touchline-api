using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace Touchline.Api.Social.Services;

/// <summary>
/// A refusal with an HTTP status and a stable machine-readable code (docs/api/errors.md). Services throw it;
/// <see cref="ApiProblemHandler"/> turns it into an RFC 7807 problem details response, like touchline-api.
/// The message is shown to the caller, so it never contains secrets or other people's data.
/// </summary>
public class ApiProblem(int status, string code, string title, string? detail = null, IReadOnlyList<string>? errors = null)
    : Exception(detail ?? title)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
    public string Title { get; } = title;
    public string? Detail { get; } = detail;
    public IReadOnlyList<string>? Errors { get; } = errors;

    public static ApiProblem BadRequest(string code, string detail, IReadOnlyList<string>? errors = null) =>
        new(StatusCodes.Status400BadRequest, code, "The request can't be accepted", detail, errors);

    public static ApiProblem Forbidden(string code, string detail) => new(StatusCodes.Status403Forbidden, code, "Forbidden", detail);

    public static ApiProblem NotFound(string code, string detail) => new(StatusCodes.Status404NotFound, code, "Not found", detail);

    public static ApiProblem Conflict(string code, string detail) => new(StatusCodes.Status409Conflict, code, "Conflict", detail);

    public static ApiProblem Unavailable(string code, string detail) => new(StatusCodes.Status503ServiceUnavailable, code, "Service unavailable", detail);
}

/// <summary>
/// Writes <see cref="ApiProblem"/> as problem details, and an unreachable database as 503 database_unavailable.
/// Anything else is left to the default handler (500, no internals in the body).
/// </summary>
public sealed class ApiProblemHandler(IProblemDetailsService problems, ILogger<ApiProblemHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext http, Exception exception, CancellationToken ct)
    {
        // Social routes and the hub only: the rest of the API keeps its own error handling unchanged.
        if (!SocialPaths.Matches(http.Request.Path)) return false;
        var problem = exception switch
        {
            ApiProblem p => p,
            NpgsqlException { IsTransient: true } or TimeoutException =>
                ApiProblem.Unavailable("database_unavailable", "The database can't be reached right now. Try again shortly."),
            _ => null,
        };
        if (problem is null) return false;
        if (problem.Status >= 500) logger.LogWarning(exception, "Request failed with {Code}", problem.Code);

        http.Response.StatusCode = problem.Status;
        var details = ToProblemDetails(problem);
        return await problems.TryWriteAsync(new ProblemDetailsContext { HttpContext = http, ProblemDetails = details, Exception = exception });
    }

    public static ProblemDetails ToProblemDetails(ApiProblem problem)
    {
        var details = new ProblemDetails { Status = problem.Status, Title = problem.Title, Detail = problem.Detail };
        details.Extensions["code"] = problem.Code;
        if (problem.Errors is { Count: > 0 } errors) details.Extensions["errors"] = errors;
        if (problem is ModerationProblem m)
        {
            // Language, link and mute refusals: the agreed fan-facing wording (Services/ModerationMessages.cs).
            details.Extensions["message"] = m.FanMessage;
            details.Extensions["strike"] = m.Strike;
            details.Extensions["mutedUntil"] = m.MutedUntilText;
        }
        return details;
    }
}
