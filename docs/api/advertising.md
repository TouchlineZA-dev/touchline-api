# Advertising API (v1)

Advertising runs inside touchline-api and stores campaign metadata in `app`. The matching schema migration is `docs/migrations/016_advertising_platform.sql` (touchline-sync Flyway V052). The migration must be applied before these routes are available; until then they return `503 ads_unavailable`.

## Product and account policy

- Touchline admins create advertiser records. There is no public advertiser registration or advertiser login in this API slice.
- Only soccer products are accepted. Advertisers provide a product description and HTTPS product URL, and an administrator must review the product and creative before approval. This is an editorial review; the API does not claim to automatically classify a product.
- Campaign pricing can be `fixed`, `cpm`, `cpc`, or `combination`. The request stores fixed amount, CPM rate and CPC rate independently. Reports estimate the charge as fixed amount + (CPM rate × impressions / 1,000) + (CPC rate × clicks). Currency and billable-event settlement still need a finance decision; this estimate is not an invoice.
- Campaign tools for a separate ad portal are delivered as admin-only endpoints. A portal UI is a separate frontend task.

## Public delivery and tracking

`GET /api/v1/ads/{placement}` returns one approved, active creative within its schedule, or `204 No Content`. Initial keys seeded by the migration are `news_feed`, `live_games`, and `psl_table`. The response includes campaign/creative/placement IDs, text, image URL, destination URL, and the placement key.

After the creative meets the app's visibility rule, the client creates a UUID and sends:

```json
POST /api/v1/ads/news_feed/impressions
{ "eventId": "client-generated-uuid", "campaignId": 10, "creativeId": 24 }
```

Clicks use a new event UUID and reference the impression UUID:

```json
POST /api/v1/ads/news_feed/clicks
{ "eventId": "new-client-generated-uuid", "campaignId": 10, "creativeId": 24,
  "impressionEventId": "client-generated-uuid" }
```

Event IDs are unique and retries are idempotent. Clicks must refer to a stored impression for that same creative and placement. Events do not store a user ID, IP address, or user agent. Public routes use the existing anonymous rate limit.

## Admin endpoints

All routes below require a Supabase-authenticated Touchline admin and use `AdminAuditFilter`.

| Method | Route | Purpose |
|---|---|---|
| GET, POST | `/api/v1/admin/ads/advertisers` | List or create advertiser with soccer-product details |
| GET | `/api/v1/admin/ads/placements` | List active ad placements and their IDs |
| POST | `/api/v1/admin/ads/advertisers/{id}/deactivate` | Deactivate an advertiser without deleting records |
| GET, POST | `/api/v1/admin/ads/campaigns` | List or create campaign with schedule, budget and pricing terms |
| PUT | `/api/v1/admin/ads/campaigns/{id}` | Edit a draft/rejected campaign and return it to draft status |
| GET | `/api/v1/admin/ads/campaigns/{id}/creatives` | List campaign creatives |
| POST | `/api/v1/admin/ads/campaigns/{id}/creatives` | Add a placement creative |
| POST | `/api/v1/admin/ads/campaigns/{id}/approve` | Approve after checking product, creative, schedule and budget |
| POST | `/api/v1/admin/ads/campaigns/{id}/reject` | Reject with a required reason (included in the admin audit record) |
| POST | `/api/v1/admin/ads/campaigns/{id}/pause` | Pause an approved campaign |
| POST | `/api/v1/admin/ads/campaigns/{id}/resume` | Resume an unexpired paused campaign |
| POST | `/api/v1/admin/ads/campaigns/{id}/complete` | Mark a campaign completed |
| POST | `/api/v1/admin/ads/creatives/{id}/deactivate` | Deactivate a creative without deleting records |
| GET | `/api/v1/admin/ads/reports?campaignId={id}` | Aggregate impression/click counts |

## Creative storage

Creative image URLs must use HTTPS. The current API stores the URL and does not upload files. For production, configure a private Supabase Storage bucket and issue narrowly scoped signed upload URLs from the admin portal/API; do not make the service-role key available to clients. Before go-live, decide whether delivered creative URLs are public CDN links or time-limited signed URLs and how replacements invalidate cached ads.

## Current boundaries

This first API slice does not issue invoices, charge cards, settle payments, expose self-service advertisers, or implement an admin portal UI. Campaign budgets and rates are recorded; reports show event totals and an estimated charge using fixed amount + CPM impressions + CPC clicks. This estimate is not an invoice and the budget is not yet a hard delivery cap. Add financial settlement only after finance confirms billable-event rules and exception handling.
