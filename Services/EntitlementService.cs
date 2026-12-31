using EntregasApi.Models;
using EntregasApi.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace EntregasApi.Services;

public class EntitlementService : IEntitlementService
{
    private readonly AppDbContext _db;
    private readonly ICurrentBusiness _currentBusiness;
    private readonly TimeProvider _timeProvider;
    private readonly int _pastDueGraceDays;
    private readonly int _pastDueReadOnlyAfterHours;
    private readonly int _pastDueFullLockAfterHours;
    private SubscriptionSnapshot? _cachedSnapshot;
    private PlanDefinition? _cachedPlan;

    public EntitlementService(
        AppDbContext db,
        ICurrentBusiness currentBusiness,
        IConfiguration configuration,
        TimeProvider timeProvider)
    {
        _db = db;
        _currentBusiness = currentBusiness;
        _timeProvider = timeProvider;
        _pastDueGraceDays = Math.Clamp(
            configuration.GetValue<int?>("Subscriptions:PastDueGraceDays") ?? 3,
            0,
            30);
        _pastDueReadOnlyAfterHours = Math.Clamp(
            configuration.GetValue<int?>("Subscriptions:PastDueReadOnlyAfterHours") ?? 24,
            0,
            720);
        _pastDueFullLockAfterHours = Math.Max(
            _pastDueReadOnlyAfterHours,
            _pastDueGraceDays * 24);
    }

    public async Task<bool> HasFeatureAsync(
        Feature feature,
        CancellationToken cancellationToken = default)
    {
        var plan = await GetEffectivePlanAsync(cancellationToken);
        return plan.Features.Contains(feature);
    }

    public async Task<int> GetLimitAsync(
        LimitKey limitKey,
        CancellationToken cancellationToken = default)
    {
        var plan = await GetEffectivePlanAsync(cancellationToken);
        return plan.Limits.TryGetValue(limitKey, out var limit) ? limit : 0;
    }

    public async Task<string> EffectivePlanTierAsync(CancellationToken cancellationToken = default)
    {
        var snapshot = await GetSubscriptionSnapshotAsync(cancellationToken);
        return snapshot.EffectivePlanTier;
    }

    public async Task<SubscriptionSnapshot> GetSubscriptionSnapshotAsync(CancellationToken cancellationToken = default)
    {
        if (_cachedSnapshot is not null)
        {
            return _cachedSnapshot;
        }

        var business = await _currentBusiness.GetAsync(cancellationToken);
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var status = await RecalculateStatusIfNeededAsync(business, now, cancellationToken);
        var effectivePlanTier = ResolveEffectivePlanTier(business, status, now);
        var daysLeft = CalculateDaysLeft(status, business.TrialEndsAt, business.CurrentPeriodEndsAt, now);
        var accessLevel = ResolveAccessLevel(business, status, now);
        var nextRestrictionAt = ResolveNextRestrictionAt(business, status, accessLevel, now);
        int? hoursUntilNextRestriction = nextRestrictionAt is null
            ? null
            : Math.Max(0, (int)Math.Ceiling((nextRestrictionAt.Value - now).TotalHours));

        _cachedSnapshot = new SubscriptionSnapshot(
            effectivePlanTier,
            PlanCatalog.Normalize(business.PlanTier),
            status,
            business.TrialEndsAt,
            business.CurrentPeriodEndsAt,
            string.IsNullOrWhiteSpace(business.PendingPlanTier)
                ? null
                : PlanCatalog.Normalize(business.PendingPlanTier),
            business.PendingPlanEffectiveAt,
            string.Equals(accessLevel, SubscriptionAccessLevelNames.BillingOnly, StringComparison.Ordinal),
            daysLeft,
            _pastDueGraceDays,
            accessLevel,
            business.SubscriptionPeriodMonths,
            _pastDueReadOnlyAfterHours,
            _pastDueFullLockAfterHours,
            nextRestrictionAt,
            hoursUntilNextRestriction,
            !string.IsNullOrWhiteSpace(business.PreapprovalId) &&
            !string.Equals(business.PreapprovalStatus, "cancelled", StringComparison.OrdinalIgnoreCase));

        return _cachedSnapshot;
    }

    public async Task EnsureWithinLimitAsync(
        LimitKey limitKey,
        int currentCount,
        CancellationToken cancellationToken = default)
    {
        var limit = await GetLimitAsync(limitKey, cancellationToken);
        if (currentCount >= limit)
        {
            throw new EntitlementLimitExceededException(
                limitKey,
                PlanCatalog.GetRequiredPlan(limitKey),
                limit);
        }
    }

    public async Task<IReadOnlyList<Feature>> GetEnabledFeaturesAsync(
        CancellationToken cancellationToken = default)
    {
        var plan = await GetEffectivePlanAsync(cancellationToken);
        return plan.Features
            .OrderBy(f => f.ToString(), StringComparer.Ordinal)
            .ToList();
    }

    private async Task<PlanDefinition> GetEffectivePlanAsync(CancellationToken cancellationToken)
    {
        if (_cachedPlan is not null)
        {
            return _cachedPlan;
        }

        var snapshot = await GetSubscriptionSnapshotAsync(cancellationToken);
        _cachedPlan = PlanCatalog.Get(snapshot.EffectivePlanTier);

        return _cachedPlan;
    }

    private async Task<SubscriptionStatus> RecalculateStatusIfNeededAsync(
        Business business,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var shouldStartPastDueFromTrial =
            business.SubscriptionStatus == SubscriptionStatus.Trialing &&
            business.TrialEndsAt is not null &&
            business.TrialEndsAt <= now;

        var shouldMarkPastDue =
            business.SubscriptionStatus == SubscriptionStatus.Active &&
            (business.CurrentPeriodEndsAt is null || business.CurrentPeriodEndsAt <= now);

        var shouldExpirePastDue =
            business.SubscriptionStatus == SubscriptionStatus.PastDue &&
            !IsWithinPastDueGrace(business.CurrentPeriodEndsAt, now);

        if (!shouldStartPastDueFromTrial && !shouldMarkPastDue && !shouldExpirePastDue)
        {
            return business.SubscriptionStatus;
        }

        var tracked = await _db.Businesses
            .FirstOrDefaultAsync(b => b.Id == business.Id, cancellationToken);

        if (tracked is not null)
        {
            if (shouldExpirePastDue)
            {
                tracked.SubscriptionStatus = SubscriptionStatus.Expired;
                await _db.SaveChangesAsync(cancellationToken);
                business.SubscriptionStatus = SubscriptionStatus.Expired;
                return SubscriptionStatus.Expired;
            }

            if (shouldStartPastDueFromTrial)
            {
                var trialEndsAt = tracked.TrialEndsAt ?? now;
                tracked.SubscriptionStatus = SubscriptionStatus.PastDue;
                tracked.CurrentPeriodEndsAt = trialEndsAt;
                tracked.TrialEndsAt = null;
                await _db.SaveChangesAsync(cancellationToken);

                // CurrentBusiness loads this entity with AsNoTracking. Keep its
                // request snapshot in sync with the persisted transition so the
                // first status check observes the same grace window as later calls.
                business.SubscriptionStatus = SubscriptionStatus.PastDue;
                business.CurrentPeriodEndsAt = trialEndsAt;
                business.TrialEndsAt = null;
                return SubscriptionStatus.PastDue;
            }

            if (shouldMarkPastDue && tracked.SubscriptionStatus == SubscriptionStatus.Active)
            {
                tracked.SubscriptionStatus = SubscriptionStatus.PastDue;
                tracked.CurrentPeriodEndsAt ??= now;
                await _db.SaveChangesAsync(cancellationToken);

                business.SubscriptionStatus = SubscriptionStatus.PastDue;
                business.CurrentPeriodEndsAt = tracked.CurrentPeriodEndsAt;
                return SubscriptionStatus.PastDue;
            }
        }

        return shouldStartPastDueFromTrial || shouldMarkPastDue
            ? SubscriptionStatus.PastDue
            : SubscriptionStatus.Expired;
    }

    private string ResolveEffectivePlanTier(
        Business business,
        SubscriptionStatus status,
        DateTime now)
    {
        return status switch
        {
            SubscriptionStatus.Trialing when business.TrialEndsAt is not null && business.TrialEndsAt > now
                => PlanTiers.Pro,

            SubscriptionStatus.Active
                => PlanCatalog.Normalize(business.PlanTier),

            SubscriptionStatus.PastDue when ResolveAccessLevel(business, status, now) != SubscriptionAccessLevelNames.BillingOnly
                => PlanCatalog.Normalize(business.PlanTier),

            SubscriptionStatus.Canceled when IsCanceledPeriodStillPaid(business, now)
                => PlanCatalog.Normalize(business.PlanTier),

            _ => PlanTiers.Locked
        };
    }

    private string ResolveAccessLevel(Business business, SubscriptionStatus status, DateTime now)
    {
        return status switch
        {
            SubscriptionStatus.Active => SubscriptionAccessLevelNames.Full,
            SubscriptionStatus.Trialing when business.TrialEndsAt is not null && business.TrialEndsAt > now
                => SubscriptionAccessLevelNames.Full,
            SubscriptionStatus.PastDue => ResolvePastDueAccessLevel(business.CurrentPeriodEndsAt, now),
            SubscriptionStatus.Canceled when IsCanceledPeriodStillPaid(business, now)
                => SubscriptionAccessLevelNames.Full,
            _ => SubscriptionAccessLevelNames.BillingOnly
        };
    }

    private string ResolvePastDueAccessLevel(DateTime? failedAt, DateTime now)
    {
        if (failedAt is null)
        {
            return SubscriptionAccessLevelNames.BillingOnly;
        }

        var elapsedHours = Math.Max(0, (now - failedAt.Value).TotalHours);
        if (elapsedHours < _pastDueReadOnlyAfterHours)
        {
            return SubscriptionAccessLevelNames.Full;
        }

        if (elapsedHours < _pastDueFullLockAfterHours)
        {
            return SubscriptionAccessLevelNames.ReadOnly;
        }

        return SubscriptionAccessLevelNames.BillingOnly;
    }

    private DateTime? ResolveNextRestrictionAt(
        Business business,
        SubscriptionStatus status,
        string accessLevel,
        DateTime now)
    {
        if (status == SubscriptionStatus.PastDue && business.CurrentPeriodEndsAt is DateTime failedAt)
        {
            return accessLevel switch
            {
                SubscriptionAccessLevelNames.Full => failedAt.AddHours(_pastDueReadOnlyAfterHours),
                SubscriptionAccessLevelNames.ReadOnly => failedAt.AddHours(_pastDueFullLockAfterHours),
                _ => null
            };
        }

        if (status == SubscriptionStatus.Canceled && IsCanceledPeriodStillPaid(business, now))
        {
            return business.CancellationEffectiveAt ?? business.CurrentPeriodEndsAt;
        }

        return null;
    }

    private static bool IsCanceledPeriodStillPaid(Business business, DateTime now)
    {
        var paidUntil = business.CancellationEffectiveAt ?? business.CurrentPeriodEndsAt;
        return paidUntil is not null && paidUntil > now;
    }

    private int CalculateDaysLeft(
        SubscriptionStatus status,
        DateTime? trialEndsAt,
        DateTime? currentPeriodEndsAt,
        DateTime now)
    {
        var targetDate = status switch
        {
            SubscriptionStatus.Trialing => trialEndsAt,
            SubscriptionStatus.PastDue => currentPeriodEndsAt?.AddDays(_pastDueGraceDays),
            SubscriptionStatus.Active => currentPeriodEndsAt,
            _ => null
        };

        if (targetDate is null || targetDate <= now)
        {
            return 0;
        }

        return Math.Max(0, (int)Math.Ceiling((targetDate.Value - now).TotalDays));
    }

    private bool IsWithinPastDueGrace(DateTime? currentPeriodEndsAt, DateTime now)
    {
        return currentPeriodEndsAt is not null
               && currentPeriodEndsAt.Value.AddHours(_pastDueFullLockAfterHours) > now;
    }
}

public static class SubscriptionAccessLevelNames
{
    public const string Full = "Full";
    public const string ReadOnly = "ReadOnly";
    public const string BillingOnly = "BillingOnly";
}

public sealed class EntitlementLimitExceededException : InvalidOperationException
{
    public EntitlementLimitExceededException(LimitKey limitKey, string requiredPlan, int limit)
        : base($"El limite {limitKey} requiere plan {requiredPlan}.")
    {
        LimitKey = limitKey;
        RequiredPlan = requiredPlan;
        Limit = limit;
    }

    public LimitKey LimitKey { get; }
    public string RequiredPlan { get; }
    public int Limit { get; }
}
