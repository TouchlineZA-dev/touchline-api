using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Cors;
using Microsoft.AspNetCore.Mvc.ApplicationModels;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Npgsql;
using Touchline.Api.Social.Data;
using Touchline.Api.Social.Hubs;
using Touchline.Api.Social.Services;
using Touchline.Api.Social.Users;
using Touchline.Api.Social.Workers;
using Touchline.Api.Users;
using Touchline.Social.Core;

namespace Touchline.Api.Social;

/// <summary>Which requests belong to the social module: /api/v1/social/... and the SignalR hub under /hubs.</summary>
public static class SocialPaths
{
    public const string Routes = "/api/v1/social";
    public const string Hubs = SupabaseAuthSetup.HubPathPrefix;
    public const string LiveHub = "/hubs/live";

    public static bool Matches(PathString path) => path.StartsWithSegments(Routes) || path.StartsWithSegments(Hubs);
}

/// <summary>
/// The social module (threads, Calls, live rooms, moderation, language policy; docs/social/README.md), moved from
/// TouchlineZA-dev/social_interactive v0.2.0. It is OFF unless Social:Enabled is true. When off, the only thing that
/// runs is <see cref="AddSocialControllers"/>, which removes the social controllers, so the API has no social routes, no
/// /hubs/live, no social workers and no social database connection, and behaves exactly as without the module.
/// When on, the module uses its own connection (ConnectionStrings:Social, as social_api_user) and never the API's;
/// the API never uses the social one. It reuses the API's Supabase JWT authentication (Users/SupabaseAuthSetup.cs).
/// </summary>
public static class SocialModule
{
    public const string CorsPolicy = "social";

    /// <summary>
    /// Always called. Off: the social controllers are taken out of MVC, so their routes don't exist (404) and they're
    /// not in OpenAPI. On: social controllers get the social CORS policy.
    /// </summary>
    public static IMvcBuilder AddSocialControllers(this IMvcBuilder mvc, bool enabled)
    {
        if (!enabled)
        {
            return mvc.ConfigureApplicationPartManager(m => m.FeatureProviders.Add(new RemoveSocialControllers()));
        }
        mvc.Services.Configure<Microsoft.AspNetCore.Mvc.MvcOptions>(o => o.Conventions.Add(new SocialControllerConvention()));
        // Social enums are written snake_case ("match_result"), as social_interactive's contract has them. Only enums
        // from the social namespaces: every other enum keeps the API's JsonStringEnumConverter.
        mvc.Services.Configure<Microsoft.AspNetCore.Mvc.JsonOptions>(o => o.JsonSerializerOptions.Converters.Insert(0, new SocialEnumConverter()));
        return mvc;
    }

    /// <summary>Everything the module needs. Only called when Social:Enabled is true.</summary>
    public static IServiceCollection AddSocial(this IServiceCollection services, IConfiguration config, IHostEnvironment env, string[] allowedOrigins)
    {
        SocialStartupValidation.ThrowIfInvalid(config, env);

        services.Configure<SocialOptions>(config.GetSection(SocialOptions.SectionName));
        services.Configure<SocialRules>(config.GetSection(SocialRules.SectionName));
        services.AddExceptionHandler<ApiProblemHandler>();

        // Database: the social module's own connection, opened lazily on first use. It never falls back to
        // ConnectionStrings:Touchline. Supabase's transaction pooler hangs on DISCARD ALL (see Program.cs), so no reset.
        var connectionString = SocialStartupValidation.RequireConnectionString(config);
        var npgsql = new NpgsqlConnectionStringBuilder(connectionString) { NoResetOnClose = true };
        services.AddSingleton(_ => new SocialDataSource(NpgsqlDataSource.Create(npgsql.ConnectionString)));
        services.AddSingleton(sp => new Db(sp.GetRequiredService<SocialDataSource>().Source));
        services.AddSingleton<SchemaInfo>();

        // Integrity: signing keys, field encryption and the lookup HMAC key, from configuration only (docs/social/integrity.md).
        var integrityOptions = config.GetSection(IntegrityOptions.SectionName).Get<IntegrityOptions>() ?? new IntegrityOptions();
        services.AddSingleton(IntegrityKeys.Create(integrityOptions, env));
        services.AddSingleton<LedgerWriter>();
        services.AddSingleton<LedgerReader>();

        // Threads, posts and Calls.
        services.AddScoped<HealthService>();
        services.Configure<ModerationOptions>(config.GetSection(ModerationOptions.SectionName));
        services.AddSingleton<TermStore>();
        services.AddScoped<TextPolicy>();
        services.AddScoped<PostService>();
        services.AddScoped<ThreadService>();
        services.AddSingleton<CallReader>();
        services.AddScoped<CallService>();

        // Resolution, Call Score, leaderboard and the integrity verifier.
        services.Configure<ResolutionOptions>(config.GetSection(ResolutionOptions.SectionName));
        services.AddSingleton<IntegrityCounters>();
        services.Configure<IntegrityVerifierOptions>(config.GetSection(IntegrityVerifierOptions.SectionName));
        services.AddSingleton<IntegrityStatus>();
        services.AddSingleton<IHealthContributor>(sp => sp.GetRequiredService<IntegrityStatus>());
        services.AddScoped<IntegrityVerificationService>();
        services.AddHostedService<IntegrityVerifier>();
        services.AddScoped<CallResolutionService>();

        // Fan Zone (022): blocks, Match Insight and its prediction sources. A new source is one more IPredictionSource here.
        services.AddScoped<BlockService>();
        services.AddScoped<Services.Insight.FootballFacts>();
        services.AddScoped<Services.Insight.PickCounter>();
        services.AddScoped<Services.Insight.CallerTally>();
        services.AddScoped<Services.Insight.IPredictionSource, Services.Insight.FanPicksSource>();
        services.AddScoped<Services.Insight.IPredictionSource, Services.Insight.TopPredictorsSource>();
        services.AddScoped<Services.Insight.IPredictionSource, Services.Insight.StatsSource>();
        services.AddScoped<Services.Insight.InsightService>();
        // Half-time switch, awards and the stats panel (023).
        services.AddScoped<Services.Insight.MatchMoments>();
        services.AddScoped<Services.Insight.HalftimeService>();
        services.AddScoped<Services.Insight.AwardsService>();
        services.AddScoped<Services.Insight.MatchStatsService>();
        services.Configure<InsightOptions>(config.GetSection(InsightOptions.SectionName));
        services.AddHostedService<PickSnapshotWorker>();
        services.AddScoped<LeaderboardService>();
        services.AddHostedService<CallResolutionWorker>();

        // Moderation, reports, verification and checkpoints.
        services.AddScoped<ModerationService>();
        services.AddSingleton<RecordLoader>();
        services.AddScoped<VerificationService>();
        services.AddSingleton<VerificationGate>();
        services.Configure<CheckpointOptions>(config.GetSection(CheckpointOptions.SectionName));
        services.AddHostedService<CheckpointWorker>();
        services.AddSocialRateLimits(config);

        // Live rooms: SignalR hub, chat limits, and the feed pump that turns football.match_events into feed lines.
        // One instance only while social is on: SignalR groups live in memory until a backplane is added (docs/api/deployment.md).
        services.AddSignalR();
        services.AddSingleton<HubConnections>();
        services.Configure<HubSessionOptions>(config.GetSection(HubSessionOptions.SectionName));
        services.AddSingleton<HubSessionMonitor>();
        services.AddHostedService(sp => sp.GetRequiredService<HubSessionMonitor>());
        services.AddSingleton<ChatLimiter>();
        services.AddSingleton<LiveBroadcaster, HubBroadcaster>();
        services.AddScoped<RoomService>();
        services.Configure<LiveFeedOptions>(config.GetSection(LiveFeedOptions.SectionName));
        services.AddSingleton<LiveFeedService>();
        services.AddSingleton<LiveFeedStatus>();
        services.AddSingleton<IHealthContributor>(sp => sp.GetRequiredService<LiveFeedStatus>());
        services.AddHostedService<LiveFeedPump>();

        // Users: the API's Supabase authentication and CurrentUser, plus the social view of app.users.
        services.AddScoped<SocialUserService>();
        // SignalR's WebSocket and Server-Sent Events transports can't send an Authorization header, so the client sends
        // the token as ?access_token=. Accepted only for hub paths, and only when there is no header, so REST routes
        // never take a token from the URL.
        services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
        {
            options.Events ??= new JwtBearerEvents();
            var previous = options.Events.OnMessageReceived;
            options.Events.OnMessageReceived = context =>
            {
                if (SupabaseAuthSetup.IsHubTokenRequest(context.Request))
                {
                    context.Token = context.Request.Query["access_token"].ToString();
                }
                return previous(context);
            };
        });

        // Social routes and the hub use the same origins as the API, with credentials allowed for SignalR. The API's own
        // "frontend" policy is unchanged.
        services.AddCors(o => o.AddPolicy(CorsPolicy, p => p
            .WithOrigins(allowedOrigins)
            .AllowAnyHeader()
            .AllowAnyMethod()
            .AllowCredentials()));

        var behindProxy = config.GetSection(SocialOptions.SectionName).Get<SocialOptions>()?.BehindProxy ?? false;
        if (behindProxy)
        {
            services.Configure<ForwardedHeadersOptions>(o =>
            {
                o.ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor | Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedProto;
                // Railway's proxy address isn't fixed, so any immediate peer is trusted, but only ONE hop (the value the
                // proxy appended) is used: anything a client puts earlier in X-Forwarded-For is ignored.
                o.KnownIPNetworks.Clear();
                o.KnownProxies.Clear();
                o.ForwardLimit = 1;
            });
        }
        return services;
    }

    /// <summary>
    /// Social request handling that runs before CORS and authentication, for social paths only (only called when the
    /// module is on): forwarded headers when Social:BehindProxy, and the body-size check for chunked bodies.
    /// </summary>
    public static void UseSocialRequests(this WebApplication app, long maxBody)
    {
        var integrityKeys = app.Services.GetRequiredService<IntegrityKeys>();
        if (integrityKeys.IsEphemeral)
        {
            app.Logger.LogWarning("Social integrity: using throwaway keys generated at startup ({Environment} only). Signatures made now won't verify after a restart.",
                app.Environment.EnvironmentName);
        }
        app.Logger.LogInformation("Social module enabled. Integrity: active signing key {KeyId}", integrityKeys.Signing.ActiveKeyId);

        var behindProxy = app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<SocialOptions>>().Value.BehindProxy;
        app.UseWhen(c => SocialPaths.Matches(c.Request.Path), social =>
        {
            if (behindProxy) social.UseForwardedHeaders();
            social.Use((context, next) => LimitChunkedBodyAsync(context, next, maxBody));
        });
    }

    /// <summary>Maps the live hub. Only called when the module is on.</summary>
    public static void MapSocialHub(this WebApplication app) =>
        // A hub connection closes when its token expires (social review L1); the app reconnects with a fresh token.
        app.MapHub<LiveHub>(SocialPaths.LiveHub, o => o.CloseOnAuthenticationExpiration = true).RequireCors(CorsPolicy);

    /// <summary>
    /// A social POST/PUT/PATCH body sent without Content-Length (Transfer-Encoding: chunked) is read up to the limit
    /// first, so it can't slip past the size check (social review L2). Bodies with a Content-Length are already checked by
    /// the API's size middleware (Program.cs).
    /// </summary>
    private static async Task LimitChunkedBodyAsync(HttpContext context, Func<Task> next, long maxBody)
    {
        static Task TooLarge(HttpContext c)
        {
            c.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            return c.Response.WriteAsJsonAsync(new { title = "Request too large", status = 413, code = "request_too_large" });
        }

        if (context.Request.ContentLength is null && !context.Request.Path.StartsWithSegments(SocialPaths.Hubs)
            && (HttpMethods.IsPost(context.Request.Method) || HttpMethods.IsPut(context.Request.Method) || HttpMethods.IsPatch(context.Request.Method)))
        {
            var buffered = new MemoryStream();
            var chunk = new byte[8192];
            try
            {
                int read;
                while ((read = await context.Request.Body.ReadAsync(chunk, context.RequestAborted)) > 0)
                {
                    if (buffered.Length + read > maxBody)
                    {
                        await TooLarge(context);
                        return;
                    }
                    buffered.Write(chunk, 0, read);
                }
            }
            catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
            {
                await TooLarge(context);
                return;
            }
            buffered.Position = 0;
            context.Request.Body = buffered;
            context.Request.ContentLength = buffered.Length;
        }
        await next();
    }

    private static bool IsSocialController(Type type) =>
        type.Namespace?.StartsWith("Touchline.Api.Social", StringComparison.Ordinal) == true;

    /// <summary>Takes the social controllers out when the module is off.</summary>
    private sealed class RemoveSocialControllers : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        {
            foreach (var controller in feature.Controllers.Where(c => IsSocialController(c.AsType())).ToList())
            {
                feature.Controllers.Remove(controller);
            }
        }
    }

    /// <summary>Social controllers use the social CORS policy (credentials allowed).</summary>
    private sealed class SocialControllerConvention : IControllerModelConvention
    {
        public void Apply(ControllerModel controller)
        {
            if (!IsSocialController(controller.ControllerType)) return;
            foreach (var selector in controller.Selectors) selector.EndpointMetadata.Add(new EnableCorsAttribute(CorsPolicy));
            foreach (var action in controller.Actions)
            {
                foreach (var selector in action.Selectors) selector.EndpointMetadata.Add(new EnableCorsAttribute(CorsPolicy));
            }
        }
    }
}

/// <summary>The social module's own data source (ConnectionStrings:Social). Not registered when the module is off.</summary>
public sealed class SocialDataSource(NpgsqlDataSource source) : IAsyncDisposable, IDisposable
{
    public NpgsqlDataSource Source { get; } = source;

    public ValueTask DisposeAsync() => Source.DisposeAsync();

    public void Dispose() => Source.Dispose();
}

/// <summary>snake_case strings for enums declared in the social namespaces only.</summary>
public sealed class SocialEnumConverter : JsonConverterFactory
{
    private readonly JsonStringEnumConverter _inner = new(JsonNamingPolicy.SnakeCaseLower);

    // Nullable<TEnum> is unwrapped by System.Text.Json itself, which then asks for TEnum.
    public override bool CanConvert(Type typeToConvert) =>
        typeToConvert.IsEnum && (typeToConvert.Namespace?.StartsWith("Touchline.Social", StringComparison.Ordinal) == true
                                 || typeToConvert.Namespace?.StartsWith("Touchline.Api.Social", StringComparison.Ordinal) == true);

    public override JsonConverter? CreateConverter(Type typeToConvert, JsonSerializerOptions options) => _inner.CreateConverter(typeToConvert, options);
}
