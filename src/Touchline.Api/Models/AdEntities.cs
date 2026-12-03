namespace Touchline.Api.Models;

public sealed class Advertiser
{
    public long Id { get; set; }
    public int? OwnerUserId { get; set; }
    public string BusinessName { get; set; } = "";
    public string ContactEmail { get; set; } = "";
    public string ProductCategory { get; set; } = "soccer";
    public string ProductDescription { get; set; } = "";
    public string ProductUrl { get; set; } = "";
    public bool IsActive { get; set; } = true;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class AdPlacement
{
    public long Id { get; set; }
    public string PlacementKey { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public bool IsActive { get; set; } = true;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class AdCampaign
{
    public long Id { get; set; }
    public long AdvertiserId { get; set; }
    public string Name { get; set; } = "";
    public string Status { get; set; } = "draft";
    public string PricingModel { get; set; } = "fixed";
    public decimal? FixedAmount { get; set; }
    public decimal? CpmRate { get; set; }
    public decimal? CpcRate { get; set; }
    public decimal? BudgetAmount { get; set; }
    public DateTimeOffset? StartsAt { get; set; }
    public DateTimeOffset? EndsAt { get; set; }
    public int Priority { get; set; }
    public int? ReviewedBy { get; set; }
    public DateTimeOffset? ReviewedAt { get; set; }
    public string? ReviewNote { get; set; }
    public bool IsActive { get; set; } = true;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class AdCreative
{
    public long Id { get; set; }
    public long CampaignId { get; set; }
    public long PlacementId { get; set; }
    public string ImageUrl { get; set; } = "";
    public string DestinationUrl { get; set; } = "";
    public string Headline { get; set; } = "";
    public string? Body { get; set; }
    public string AltText { get; set; } = "";
    public bool IsActive { get; set; } = true;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class AdEvent
{
    public long Id { get; set; }
    public Guid EventId { get; set; }
    public string EventType { get; set; } = "";
    public long CampaignId { get; set; }
    public long CreativeId { get; set; }
    public long PlacementId { get; set; }
    public Guid? ImpressionEventId { get; set; }
    public DateTimeOffset OccurredAt { get; set; }
}
