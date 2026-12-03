using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Touchline.Api.Data;
using Touchline.Api.Models;

namespace Touchline.Api.Services;

public sealed record DeliveredAd(long CampaignId, long CreativeId, long PlacementId, string Placement,
    string Headline, string? Body, string ImageUrl, string AltText, string DestinationUrl);
internal sealed record AdCacheEntry(DeliveredAd Ad, DateTimeOffset? EndsAt);
public sealed record AdEventRequest(Guid EventId, long CampaignId, long CreativeId, Guid? ImpressionEventId = null);
public sealed record AdEventResult(bool Recorded, string EventType);
public sealed record CreateAdvertiserRequest(string BusinessName, string ContactEmail, string ProductDescription, string ProductUrl);
public sealed record CreateAdCampaignRequest(long AdvertiserId, string Name, string PricingModel = "combination",
    decimal? FixedAmount = null, decimal? CpmRate = null, decimal? CpcRate = null,
    decimal? BudgetAmount = null, DateTimeOffset? StartsAt = null,
    DateTimeOffset? EndsAt = null, int Priority = 0);
public sealed record CreateAdCreativeRequest(long PlacementId, string ImageUrl, string DestinationUrl,
    string Headline, string AltText, string? Body = null);
public sealed record ReviewAdCampaignRequest(string? Reason = null);

/// <summary>Ad inventory delivery, engagement capture and administrative campaign operations.</summary>
public sealed class AdService(TouchlineDbContext db, SchemaFeatures schema, IMemoryCache cache, TimeProvider time)
{
    private static readonly TimeSpan DeliveryCacheDuration = TimeSpan.FromSeconds(30);
    private const string CachePrefix = "ad-delivery:";

    public async Task<DeliveredAd?> DeliverAsync(string placement, CancellationToken ct)
    {
        var key = (placement ?? "").Trim().ToLowerInvariant();
        if (key.Length is < 2 or > 64 || key.Any(c => !(char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '_')))
            throw new RuleViolationException("placement", "Placement must be a lowercase placement key.");
        await RequireAvailableAsync(ct);
        var now = time.GetUtcNow();
        var cacheKey = CachePrefix + key;
        if (cache.TryGetValue(cacheKey, out AdCacheEntry? cached))
        {
            if (cached.EndsAt is null || cached.EndsAt > now) return cached.Ad;
            cache.Remove(cacheKey);
        }

        var row = await (
            from creative in db.Set<AdCreative>()
            join placementRow in db.Set<AdPlacement>() on creative.PlacementId equals placementRow.Id
            join campaign in db.Set<AdCampaign>() on creative.CampaignId equals campaign.Id
            join advertiser in db.Set<Advertiser>() on campaign.AdvertiserId equals advertiser.Id
            where placementRow.PlacementKey == key && placementRow.IsActive && creative.IsActive
                && campaign.IsActive && campaign.Status == "approved" && advertiser.IsActive
                && (campaign.StartsAt == null || campaign.StartsAt <= now)
                && (campaign.EndsAt == null || campaign.EndsAt > now)
            orderby campaign.Priority descending, campaign.Id
            select new
            {
                campaign.Id, CreativeId = creative.Id, PlacementId = placementRow.Id, Placement = placementRow.PlacementKey,
                creative.Headline, creative.Body, creative.ImageUrl, creative.AltText, creative.DestinationUrl, campaign.EndsAt,
            })
            .FirstOrDefaultAsync(ct);

        // Cache only successful inventory reads. An empty placement is rechecked quickly when an admin activates one.
        if (row is null) return null;
        var ad = new DeliveredAd(row.Id, row.CreativeId, row.PlacementId, row.Placement,
            row.Headline, row.Body, row.ImageUrl, row.AltText, row.DestinationUrl);
        var cacheOptions = new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = DeliveryCacheDuration };
        if (row.EndsAt is { } end) cacheOptions.AbsoluteExpiration = end;
        cache.Set(cacheKey, new AdCacheEntry(ad, row.EndsAt), cacheOptions);
        return ad;
    }

    public Task<AdEventResult> RecordImpressionAsync(string placement, AdEventRequest request, CancellationToken ct) =>
        RecordEventAsync("impression", placement, request, ct);

    public Task<AdEventResult> RecordClickAsync(string placement, AdEventRequest request, CancellationToken ct) =>
        RecordEventAsync("click", placement, request, ct);

    private async Task<AdEventResult> RecordEventAsync(string type, string placement, AdEventRequest request, CancellationToken ct)
    {
        await RequireAvailableAsync(ct);
        if (request.EventId == Guid.Empty) throw new RuleViolationException("event_id", "A non-empty eventId is required for idempotent tracking.");
        if (type == "impression" && request.ImpressionEventId is not null)
            throw new RuleViolationException("impression_event_id", "An impression must not reference another impression event.");
        if (type == "click" && request.ImpressionEventId is null)
            throw new RuleViolationException("impression_event_id", "A click must reference the impression event that was displayed.");
        var slot = await db.Set<AdPlacement>().Where(x => x.PlacementKey == placement && x.IsActive)
            .Select(x => (long?)x.Id).FirstOrDefaultAsync(ct);
        if (slot is null) throw new NotFoundException("The ad placement isn't available.");
        var existing = await db.Set<AdEvent>().AsNoTracking().FirstOrDefaultAsync(e => e.EventId == request.EventId, ct);
        if (existing is not null)
        {
            if (existing.EventType != type || existing.CampaignId != request.CampaignId || existing.CreativeId != request.CreativeId ||
                existing.PlacementId != slot || existing.ImpressionEventId != request.ImpressionEventId)
                throw new RuleViolationException("event_id_reused", "That eventId was already used for a different ad event.");
            return new AdEventResult(false, type);
        }

        var eligible = await (
            from creative in db.Set<AdCreative>()
            join campaign in db.Set<AdCampaign>() on creative.CampaignId equals campaign.Id
            join advertiser in db.Set<Advertiser>() on campaign.AdvertiserId equals advertiser.Id
            where creative.Id == request.CreativeId && creative.CampaignId == request.CampaignId
                && creative.PlacementId == slot && creative.IsActive && campaign.IsActive
                && campaign.Status == "approved" && advertiser.IsActive
            select new { creative.Id, CampaignId = campaign.Id, creative.PlacementId, campaign.StartsAt, campaign.EndsAt })
            .FirstOrDefaultAsync(ct);
        var now = time.GetUtcNow();
        if (eligible is null || eligible.StartsAt > now || eligible.EndsAt <= now)
            throw new NotFoundException("This advert is no longer eligible for tracking.");

        if (type == "click")
        {
            var impressionExists = await db.Set<AdEvent>().AnyAsync(e => e.EventId == request.ImpressionEventId
                && e.EventType == "impression" && e.CampaignId == eligible.CampaignId
                && e.CreativeId == eligible.Id && e.PlacementId == eligible.PlacementId, ct);
            if (!impressionExists) throw new RuleViolationException("impression_event_id", "The referenced impression was not recorded for this advert.");
        }

        var duplicate = await db.Set<AdEvent>().AnyAsync(e => e.EventId == request.EventId, ct);
        if (duplicate) return new AdEventResult(false, type);
        db.Set<AdEvent>().Add(new AdEvent
        {
            EventId = request.EventId, EventType = type, CampaignId = eligible.CampaignId,
            CreativeId = eligible.Id, PlacementId = eligible.PlacementId,
            ImpressionEventId = type == "click" ? request.ImpressionEventId : null, OccurredAt = now,
        });
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // A concurrent retry may win the unique event_id insert.
            if (await db.Set<AdEvent>().AnyAsync(e => e.EventId == request.EventId, ct)) return new AdEventResult(false, type);
            throw;
        }
        return new AdEventResult(true, type);
    }

    public async Task<IReadOnlyList<object>> AdvertisersAsync(CancellationToken ct)
    {
        await RequireAvailableAsync(ct);
        return await db.Set<Advertiser>().OrderBy(x => x.BusinessName)
            .Select(x => (object)new { x.Id, x.BusinessName, x.ContactEmail, x.ProductCategory, x.ProductDescription, x.ProductUrl, x.OwnerUserId, x.IsActive, x.CreatedAt, x.UpdatedAt })
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<object>> PlacementsAsync(CancellationToken ct)
    {
        await RequireAvailableAsync(ct);
        return await db.Set<AdPlacement>().Where(p => p.IsActive).OrderBy(p => p.Id)
            .Select(p => (object)new { p.Id, p.PlacementKey, p.DisplayName })
            .ToListAsync(ct);
    }

    public async Task DeactivateAdvertiserAsync(long id, CancellationToken ct)
    {
        await RequireAvailableAsync(ct);
        var advertiser = await db.Set<Advertiser>().AsTracking().FirstOrDefaultAsync(a => a.Id == id, ct)
            ?? throw new NotFoundException("Advertiser not found.");
        advertiser.IsActive = false;
        await db.SaveChangesAsync(ct);
        InvalidateCache();
    }

    public async Task<Advertiser> CreateAdvertiserAsync(CreateAdvertiserRequest request, CancellationToken ct)
    {
        await RequireAvailableAsync(ct);
        var name = (request.BusinessName ?? "").Trim();
        var email = (request.ContactEmail ?? "").Trim();
        var description = (request.ProductDescription ?? "").Trim();
        if (name.Length is < 1 or > 160 || email.Length is < 3 or > 320 || !email.Contains('@') ||
            description.Length is < 1 or > 1000 || !Uri.TryCreate(request.ProductUrl, UriKind.Absolute, out var productUrl) || productUrl.Scheme != Uri.UriSchemeHttps)
            throw new RuleViolationException("advertiser", "Provide a business name, contact email, soccer product description and HTTPS product URL.");
        var advertiser = new Advertiser { BusinessName = name, ContactEmail = email, ProductDescription = description, ProductUrl = productUrl.AbsoluteUri };
        db.Add(advertiser);
        await db.SaveChangesAsync(ct);
        return advertiser;
    }

    public async Task<IReadOnlyList<object>> CampaignsAsync(CancellationToken ct)
    {
        await RequireAvailableAsync(ct);
        return await (from c in db.Set<AdCampaign>()
            join a in db.Set<Advertiser>() on c.AdvertiserId equals a.Id
            orderby c.CreatedAt descending
            select (object)new { c.Id, c.AdvertiserId, advertiser = a.BusinessName, productCategory = a.ProductCategory,
                c.Name, c.Status, c.PricingModel, c.FixedAmount, c.CpmRate, c.CpcRate, c.BudgetAmount,
                c.StartsAt, c.EndsAt, c.Priority, c.IsActive, c.ReviewedBy, c.ReviewedAt, c.ReviewNote, c.CreatedAt, c.UpdatedAt })
            .ToListAsync(ct);
    }

    public async Task<AdCampaign> CreateCampaignAsync(CreateAdCampaignRequest request, CancellationToken ct)
    {
        await RequireAvailableAsync(ct);
        var model = ValidateCampaignRequest(request);
        if (!await db.Set<Advertiser>().AnyAsync(a => a.Id == request.AdvertiserId && a.IsActive, ct))
            throw new NotFoundException("Active advertiser not found.");
        var campaign = new AdCampaign
        {
            AdvertiserId = request.AdvertiserId, Name = request.Name.Trim(), PricingModel = model,
            FixedAmount = request.FixedAmount, CpmRate = request.CpmRate, CpcRate = request.CpcRate, BudgetAmount = request.BudgetAmount,
            StartsAt = request.StartsAt, EndsAt = request.EndsAt, Priority = request.Priority,
        };
        db.Add(campaign);
        await db.SaveChangesAsync(ct);
        return campaign;
    }

    public async Task<AdCampaign> UpdateCampaignAsync(long campaignId, CreateAdCampaignRequest request, CancellationToken ct)
    {
        await RequireAvailableAsync(ct);
        var campaign = await db.Set<AdCampaign>().AsTracking().FirstOrDefaultAsync(c => c.Id == campaignId, ct)
            ?? throw new NotFoundException("Campaign not found.");
        if (campaign.Status is not ("draft" or "rejected"))
            throw new RuleViolationException("campaign_status", "Only draft or rejected campaigns can be edited. Create a new draft for approved campaigns.");
        var model = ValidateCampaignRequest(request);
        if (!await db.Set<Advertiser>().AnyAsync(a => a.Id == request.AdvertiserId && a.IsActive, ct))
            throw new NotFoundException("Active advertiser not found.");
        campaign.AdvertiserId = request.AdvertiserId;
        campaign.Name = request.Name.Trim();
        campaign.PricingModel = model;
        campaign.FixedAmount = request.FixedAmount;
        campaign.CpmRate = request.CpmRate;
        campaign.CpcRate = request.CpcRate;
        campaign.BudgetAmount = request.BudgetAmount;
        campaign.StartsAt = request.StartsAt;
        campaign.EndsAt = request.EndsAt;
        campaign.Priority = request.Priority;
        campaign.Status = "draft";
        campaign.ReviewedBy = null;
        campaign.ReviewedAt = null;
        campaign.ReviewNote = null;
        await db.SaveChangesAsync(ct);
        InvalidateCache();
        return campaign;
    }

    private static string ValidateCampaignRequest(CreateAdCampaignRequest request)
    {
        var model = (request.PricingModel ?? "combination").Trim().ToLowerInvariant();
        var hasFixed = request.FixedAmount is >= 0;
        var hasCpm = request.CpmRate is >= 0;
        var hasCpc = request.CpcRate is >= 0;
        var pricingValid = model switch
        {
            "fixed" => hasFixed && !hasCpm && !hasCpc,
            "cpm" => hasCpm && !hasFixed && !hasCpc,
            "cpc" => hasCpc && !hasFixed && !hasCpm,
            "combination" => hasFixed || hasCpm || hasCpc,
            _ => false,
        };
        if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Trim().Length > 160 || !pricingValid ||
            request.Priority is < 0 or > 1000 || request.FixedAmount < 0 || request.CpmRate < 0 || request.CpcRate < 0 || request.BudgetAmount < 0 ||
            (request.StartsAt is not null && request.EndsAt is not null && request.EndsAt <= request.StartsAt))
            throw new RuleViolationException("campaign", "Campaign name, pricing, priority, or schedule is invalid.");
        return model;
    }

    public async Task<IReadOnlyList<AdCreative>> CreativesAsync(long campaignId, CancellationToken ct)
    {
        await RequireAvailableAsync(ct);
        if (!await db.Set<AdCampaign>().AnyAsync(c => c.Id == campaignId, ct))
            throw new NotFoundException("Campaign not found.");
        return await db.Set<AdCreative>().Where(c => c.CampaignId == campaignId).OrderBy(c => c.Id).ToListAsync(ct);
    }

    public async Task<AdCreative> CreateCreativeAsync(long campaignId, CreateAdCreativeRequest request, CancellationToken ct)
    {
        await RequireAvailableAsync(ct);
        if (!Uri.TryCreate(request.ImageUrl, UriKind.Absolute, out var image) || image.Scheme != Uri.UriSchemeHttps ||
            !Uri.TryCreate(request.DestinationUrl, UriKind.Absolute, out var destination) || destination.Scheme != Uri.UriSchemeHttps ||
            string.IsNullOrWhiteSpace(request.Headline) || request.Headline.Trim().Length > 160 ||
            string.IsNullOrWhiteSpace(request.AltText) || request.AltText.Trim().Length > 250 || (request.Body?.Length ?? 0) > 500)
            throw new RuleViolationException("creative", "Creative requires HTTPS image and destination URLs, a headline and alt text.");
        if (!await db.Set<AdCampaign>().AnyAsync(c => c.Id == campaignId && (c.Status == "draft" || c.Status == "pending"), ct))
            throw new RuleViolationException("campaign_status", "Creatives can only be added to draft or pending campaigns.");
        if (!await db.Set<AdPlacement>().AnyAsync(p => p.Id == request.PlacementId && p.IsActive, ct))
            throw new NotFoundException("Active placement not found.");
        var advertiser = await (from campaign in db.Set<AdCampaign>()
            join account in db.Set<Advertiser>() on campaign.AdvertiserId equals account.Id
            where campaign.Id == campaignId
            select account).FirstAsync(ct);
        if (!destination.IdnHost.Equals(new Uri(advertiser.ProductUrl).IdnHost, StringComparison.OrdinalIgnoreCase))
            throw new RuleViolationException("creative_destination", "The advert destination must use the advertiser's declared soccer product website.");
        var creative = new AdCreative { CampaignId = campaignId, PlacementId = request.PlacementId,
            ImageUrl = image.AbsoluteUri, DestinationUrl = destination.AbsoluteUri, Headline = request.Headline.Trim(),
            Body = string.IsNullOrWhiteSpace(request.Body) ? null : request.Body.Trim(), AltText = request.AltText.Trim() };
        db.Add(creative);
        await db.SaveChangesAsync(ct);
        return creative;
    }

    public async Task DeactivateCreativeAsync(long creativeId, CancellationToken ct)
    {
        await RequireAvailableAsync(ct);
        var creative = await db.Set<AdCreative>().AsTracking().FirstOrDefaultAsync(c => c.Id == creativeId, ct)
            ?? throw new NotFoundException("Creative not found.");
        creative.IsActive = false;
        await db.SaveChangesAsync(ct);
        InvalidateCache();
    }

    public async Task<AdCampaign> ReviewAsync(long campaignId, int adminUserId, string decision, string? note, CancellationToken ct)
    {
        await RequireAvailableAsync(ct);
        var campaign = await db.Set<AdCampaign>().AsTracking().FirstOrDefaultAsync(c => c.Id == campaignId, ct)
            ?? throw new NotFoundException("Campaign not found.");
        if (campaign.Status is not ("draft" or "pending"))
            throw new RuleViolationException("campaign_status", "Only draft or pending campaigns can be reviewed.");
        if (decision == "rejected" && string.IsNullOrWhiteSpace(note))
            throw new RuleViolationException("review_reason", "Add a reason when rejecting a campaign.");
        if (decision == "approved")
        {
            var hasCreative = await db.Set<AdCreative>().AnyAsync(x => x.CampaignId == campaignId && x.IsActive, ct);
            var advertiser = await db.Set<Advertiser>().FirstAsync(x => x.Id == campaign.AdvertiserId, ct);
            if (!hasCreative || !advertiser.IsActive || campaign.StartsAt is null || campaign.EndsAt is null ||
                campaign.BudgetAmount is null or <= 0 || advertiser.ProductCategory != "soccer")
                throw new RuleViolationException("campaign_incomplete", "Approval requires an active advertiser and creative, declared soccer product, a start and end time, and a positive budget.");
        }
        campaign.Status = decision;
        campaign.ReviewedBy = adminUserId;
        campaign.ReviewedAt = time.GetUtcNow();
        campaign.ReviewNote = string.IsNullOrWhiteSpace(note) ? null : note.Trim()[..Math.Min(note.Trim().Length, 1000)];
        await db.SaveChangesAsync(ct);
        InvalidateCache();
        return campaign;
    }

    public async Task<AdCampaign> SetCampaignStateAsync(long campaignId, string state, CancellationToken ct)
    {
        await RequireAvailableAsync(ct);
        var campaign = await db.Set<AdCampaign>().AsTracking().FirstOrDefaultAsync(c => c.Id == campaignId, ct)
            ?? throw new NotFoundException("Campaign not found.");
        if (state == "paused" && campaign.Status != "approved")
            throw new RuleViolationException("campaign_status", "Only approved campaigns can be paused.");
        if (state == "approved")
        {
            if (campaign.Status != "paused") throw new RuleViolationException("campaign_status", "Only paused campaigns can be resumed.");
            if (campaign.EndsAt <= time.GetUtcNow()) throw new RuleViolationException("campaign_schedule", "An expired campaign cannot be resumed.");
        }
        if (state is not ("paused" or "approved" or "completed"))
            throw new RuleViolationException("campaign_status", "Unsupported campaign state change.");
        campaign.Status = state;
        campaign.IsActive = state != "completed";
        await db.SaveChangesAsync(ct);
        InvalidateCache();
        return campaign;
    }

    public async Task<IReadOnlyList<object>> ReportsAsync(long? campaignId, CancellationToken ct)
    {
        await RequireAvailableAsync(ct);
        var rows = await db.Set<AdEvent>().Where(e => campaignId == null || e.CampaignId == campaignId)
            .GroupBy(e => new { e.CampaignId, e.EventType })
            .Select(g => new { g.Key.CampaignId, g.Key.EventType, Count = g.Count(), LastEventAt = g.Max(x => x.OccurredAt) })
            .ToListAsync(ct);
        var campaigns = await db.Set<AdCampaign>().Where(c => campaignId == null || c.Id == campaignId)
            .Select(c => new { c.Id, c.Name, c.PricingModel, c.FixedAmount, c.CpmRate, c.CpcRate, c.BudgetAmount })
            .ToListAsync(ct);
        return campaigns.Select(c =>
        {
            var campaignRows = rows.Where(e => e.CampaignId == c.Id).ToList();
            var impressions = campaignRows.Where(e => e.EventType == "impression").Sum(e => e.Count);
            var clicks = campaignRows.Where(e => e.EventType == "click").Sum(e => e.Count);
            var estimatedCharge = (c.FixedAmount ?? 0m) + (c.CpmRate ?? 0m) * impressions / 1000m + (c.CpcRate ?? 0m) * clicks;
            return (object)new
            {
                c.Id, c.Name, c.PricingModel, c.FixedAmount, c.CpmRate, c.CpcRate, c.BudgetAmount,
                impressions, clicks, estimatedCharge = decimal.Round(estimatedCharge, 2),
                lastEventAt = campaignRows.Select(e => (DateTimeOffset?)e.LastEventAt).Max(),
            };
        }).ToList();
    }

    private async Task RequireAvailableAsync(CancellationToken ct)
    {
        if (!await schema.HasTableAsync("app", "ad_campaigns", ct) ||
            !await schema.HasTableAsync("app", "ad_creatives", ct) ||
            !await schema.HasTableAsync("app", "ad_events", ct) ||
            !await schema.HasTableAsync("app", "ad_placements", ct) ||
            !await schema.HasTableAsync("app", "advertisers", ct))
            throw new CodedException(StatusCodes.Status503ServiceUnavailable, "ads_unavailable", "Advertising unavailable",
                "Apply docs/migrations/016_advertising_platform.sql (touchline-sync V052) before enabling ad features.");
    }

    public void InvalidateCache()
    {
        // Cache keys are the small, fixed set seeded by migration 016.
        foreach (var key in new[] { "news_feed", "live_games", "psl_table" }) cache.Remove(CachePrefix + key);
    }
}
