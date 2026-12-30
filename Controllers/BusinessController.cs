using System.Globalization;
using System.Text;
using EntregasApi.Data;
using EntregasApi.DTOs;
using EntregasApi.Models;
using EntregasApi.Services;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace EntregasApi.Controllers;

[ApiController]
[Route("api/business")]
public class BusinessController : ControllerBase
{
    private const double DefaultDepotLat = 27.4861;
    private const double DefaultDepotLng = -99.5069;
    private const string DefaultGeocodingRegion = "Nuevo Laredo, Tamaulipas, MX";

    private readonly AppDbContext _db;
    private readonly ICurrentAccount _currentAccount;
    private readonly ICurrentTenant _currentTenant;
    private readonly IEntitlementService _entitlements;
    private readonly IMercadoPagoSubscriptionService _mp;
    private readonly IConfiguration _configuration;
    private readonly TimeProvider _timeProvider;
    private readonly ISellerTrialPolicy _sellerTrialPolicy;
    private readonly ILogger<BusinessController> _logger;

    public BusinessController(
        AppDbContext db,
        ICurrentAccount currentAccount,
        ICurrentTenant currentTenant,
        IEntitlementService entitlements,
        IMercadoPagoSubscriptionService mp,
        IConfiguration configuration,
        TimeProvider timeProvider,
        ISellerTrialPolicy sellerTrialPolicy,
        ILogger<BusinessController> logger)
    {
        _db = db;
        _currentAccount = currentAccount;
        _currentTenant = currentTenant;
        _entitlements = entitlements;
        _mp = mp;
        _configuration = configuration;
        _timeProvider = timeProvider;
        _sellerTrialPolicy = sellerTrialPolicy;
        _logger = logger;
    }

    [HttpPost]
    [SkipTenantResolution]
    [Authorize(
        Policy = AuthorizationPolicies.AuthenticatedAccount,
        AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
    public Task<ActionResult<BusinessOnboardingResponse>> CreateBusiness(
        [FromBody] CreateBusinessRequest request,
        CancellationToken cancellationToken) =>
        CreateBusinessAsync(
            request,
            requireVerifiedPhone: true,
            enforceDeviceReuse: true,
            cancellationToken: cancellationToken);

    [HttpPost("web")]
    [SkipTenantResolution]
    [Authorize(
        Policy = AuthorizationPolicies.AuthenticatedAccount,
        AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
    public Task<ActionResult<BusinessOnboardingResponse>> CreateWebBusiness(
        [FromBody] CreateBusinessRequest request,
        CancellationToken cancellationToken) =>
        CreateBusinessAsync(
            request,
            requireVerifiedPhone: false,
            enforceDeviceReuse: false,
            cancellationToken: cancellationToken);

    private async Task<ActionResult<BusinessOnboardingResponse>> CreateBusinessAsync(
        CreateBusinessRequest request,
        bool requireVerifiedPhone,
        bool enforceDeviceReuse,
        CancellationToken cancellationToken)
    {
        if (_currentAccount.AccountId is not int accountId)
        {
            return Unauthorized(new { message = "La cuenta no esta autenticada." });
        }

        var name = request.Name?.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            return BadRequest(new { message = "El nombre del negocio es obligatorio." });
        }

        if (name.Length > 150)
        {
            return BadRequest(new { message = "El nombre del negocio no puede exceder 150 caracteres." });
        }

        var baseSlug = Slugify(string.IsNullOrWhiteSpace(request.Slug) ? name : request.Slug!);
        if (string.IsNullOrWhiteSpace(baseSlug))
        {
            return BadRequest(new { message = "El slug del negocio no es valido." });
        }

        var depotLat = request.DepotLat ?? _configuration.GetValue<double?>("Cami:RouteCenterLat") ?? DefaultDepotLat;
        var depotLng = request.DepotLng ?? _configuration.GetValue<double?>("Cami:RouteCenterLng") ?? DefaultDepotLng;
        if (depotLat is < -90 or > 90 || depotLng is < -180 or > 180)
        {
            return BadRequest(new { message = "Las coordenadas del negocio no son validas." });
        }

        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var account = await _db.Accounts
            .FirstOrDefaultAsync(candidate => candidate.Id == accountId, cancellationToken);
        if (account is null)
        {
            return Unauthorized(new { message = "La cuenta no esta autenticada." });
        }

        if (requireVerifiedPhone &&
            (string.IsNullOrWhiteSpace(account.Phone) || account.PhoneVerifiedAt is null))
        {
            return BadRequest(new
            {
                error = "phone_verification_required",
                message = "Confirma tu telefono por WhatsApp antes de crear un negocio."
            });
        }

        var deviceId = Request.Headers[SellerTrialPolicy.DeviceHeaderName].FirstOrDefault();
        var trialDecision = await _sellerTrialPolicy.EvaluateAsync(
            account,
            deviceId,
            cancellationToken,
            requireVerifiedPhone: requireVerifiedPhone,
            enforceDeviceReuse: enforceDeviceReuse);
        if (!trialDecision.Granted)
        {
            _logger.LogWarning(
                "Seller trial was not granted for account {AccountId}; restriction reason: {RestrictionReason}",
                accountId,
                trialDecision.RestrictionReason);
        }
        var slug = await GenerateUniqueSlugAsync(baseSlug, cancellationToken);
        var business = new Business
        {
            Name = name,
            Slug = slug,
            City = NormalizeOptional(request.City, 120),
            FrontendUrl = NormalizeOptional(request.FrontendUrl, 300),
            DepotLat = depotLat,
            DepotLng = depotLng,
            GeocodingRegion = NormalizeOptional(request.GeocodingRegion, 120) ?? DefaultGeocodingRegion,
            GeminiBusinessName = name,
            PlanTier = PlanTiers.Pro,
            SubscriptionStatus = trialDecision.Granted
                ? SubscriptionStatus.Trialing
                : SubscriptionStatus.Expired,
            TrialEndsAt = trialDecision.Granted ? now.AddDays(14) : null,
            CurrentPeriodEndsAt = null,
            IsActive = true,
            CreatedAt = now
        };

        var membership = new Membership
        {
            AccountId = accountId,
            Business = business,
            Role = MembershipRole.Owner,
            CreatedAt = now
        };

        _db.Businesses.Add(business);
        _db.Memberships.Add(membership);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (
            SellerTrialPolicy.IsConcurrentDeviceConflict(exception))
        {
            SellerTrialPolicy.ApplyConcurrentDeviceRestriction(account);
            business.SubscriptionStatus = SubscriptionStatus.Expired;
            business.TrialEndsAt = null;
            await _db.SaveChangesAsync(cancellationToken);
        }

        _currentTenant.SetBusiness(business.Id);
        var state = await BuildCurrentStateDtoAsync(cancellationToken);
        var response = new BusinessOnboardingResponse(
            business.Id,
            business.Name,
            business.Slug,
            MembershipRole.Owner.ToString(),
            state);

        return Created($"/api/business/{business.Id}", response);
    }

    [HttpGet("account-status")]
    [HttpGet("subscription/status")]
    [AllowSubscriptionRecovery]
    [Authorize(Policy = AuthorizationPolicies.Admin)]
    public async Task<ActionResult<SubscriptionAccountStateDto>> GetAccountStatus(
        CancellationToken cancellationToken)
    {
        return Ok(await BuildCurrentStateDtoAsync(cancellationToken));
    }

    [HttpGet("web/account-status")]
    [AllowSubscriptionRecovery]
    [Authorize(Policy = AuthorizationPolicies.Admin)]
    public async Task<ActionResult<SubscriptionAccountStateDto>> GetWebAccountStatus(
        CancellationToken cancellationToken)
    {
        await RecoverWebTrialDeniedByDeviceConflictAsync(cancellationToken);
        return Ok(await BuildCurrentStateDtoAsync(cancellationToken));
    }

    [HttpPut("subscription/plan")]
    [HttpPost("subscription/plan")]
    [Authorize(Policy = AuthorizationPolicies.Owner)]
    public async Task<ActionResult<SubscriptionAccountStateDto>> ChangePlan(
        [FromBody] ChangePlanRequest request,
        CancellationToken cancellationToken)
    {
        if (!PlanCatalog.TryNormalizeSelectablePlan(request.PlanTier, out var targetPlanTier))
        {
            return BadRequest(new
            {
                message = "Plan invalido. Usa Básico, Pro o Elite."
            });
        }

        var business = await _db.Businesses
            .FirstOrDefaultAsync(b => b.Id == _currentTenant.ActiveBusinessId, cancellationToken);

        if (business is null)
        {
            return NotFound(new { message = "Negocio no encontrado." });
        }

        var now = _timeProvider.GetUtcNow().UtcDateTime;
        if (business.SubscriptionStatus is not (SubscriptionStatus.Active or SubscriptionStatus.Trialing) ||
            string.IsNullOrWhiteSpace(business.PreapprovalId) ||
            string.Equals(business.PreapprovalStatus, "cancelled", StringComparison.OrdinalIgnoreCase) ||
            business.SubscriptionStatus == SubscriptionStatus.Active &&
            (business.CurrentPeriodEndsAt is null || business.CurrentPeriodEndsAt <= now) ||
            business.SubscriptionStatus == SubscriptionStatus.Trialing &&
            (business.TrialEndsAt is null || business.TrialEndsAt <= now))
        {
            return Conflict(new
            {
                error = "subscription_payment_required",
                message = "Actualiza el pago de tu suscripción antes de cambiar de plan."
            });
        }

        var periodicity = business.SubscriptionPeriodMonths switch
        {
            3 => SubscriptionPeriodicity.Quarterly,
            12 => SubscriptionPeriodicity.Annual,
            _ => SubscriptionPeriodicity.Monthly
        };

        MercadoPagoPreapproval updatedPreapproval;
        try
        {
            updatedPreapproval = await _mp.UpdatePreapprovalAsync(
                business.PreapprovalId,
                targetPlanTier,
                periodicity,
                cancellationToken);
        }
        catch (MercadoPagoSubscriptionException ex)
        {
            _logger.LogWarning(ex, "No se pudo cambiar el plan de la suscripcion del negocio {BusinessId}", business.Id);
            return StatusCode(StatusCodes.Status502BadGateway, new
            {
                error = "subscription_provider_error",
                message = "Mercado Pago no pudo actualizar la suscripción. Intenta de nuevo."
            });
        }

        var currentRank = PlanCatalog.GetRank(business.PlanTier);
        var targetRank = PlanCatalog.GetRank(targetPlanTier);
        var isDowngradeWithFuturePeriod =
            targetRank < currentRank &&
            business.CurrentPeriodEndsAt is not null &&
            business.CurrentPeriodEndsAt > now;

        if (isDowngradeWithFuturePeriod)
        {
            business.PendingPlanTier = targetPlanTier;
            business.PendingPlanEffectiveAt = business.CurrentPeriodEndsAt;
        }
        else
        {
            business.PlanTier = targetPlanTier;
            business.PendingPlanTier = null;
            business.PendingPlanEffectiveAt = null;
        }

        business.PreapprovalStatus = updatedPreapproval.Status;
        await _db.SaveChangesAsync(cancellationToken);
        return Ok(await BuildCurrentStateDtoAsync(cancellationToken));
    }

    private async Task<SubscriptionAccountStateDto> BuildCurrentStateDtoAsync(
        CancellationToken cancellationToken)
    {
        var snapshot = await _entitlements.GetSubscriptionSnapshotAsync(cancellationToken);
        return new SubscriptionAccountStateDto(
            snapshot.EffectivePlanTier,
            snapshot.PlanTier,
            snapshot.SubscriptionStatus.ToString(),
            snapshot.TrialEndsAt,
            snapshot.CurrentPeriodEndsAt,
            snapshot.PendingPlanTier,
            snapshot.PendingPlanEffectiveAt,
            snapshot.IsLocked,
            snapshot.DaysLeft,
            snapshot.PastDueGraceDays,
            snapshot.AccessLevel,
            snapshot.SubscriptionPeriodMonths,
            snapshot.PastDueReadOnlyAfterHours,
            snapshot.PastDueFullLockAfterHours,
            snapshot.NextRestrictionAt,
            snapshot.HoursUntilNextRestriction,
            snapshot.HasRecoverablePreapproval);
    }

    private async Task RecoverWebTrialDeniedByDeviceConflictAsync(
        CancellationToken cancellationToken)
    {
        if (_currentAccount.AccountId is not int accountId)
        {
            return;
        }

        var account = await _db.Accounts
            .FirstOrDefaultAsync(candidate => candidate.Id == accountId, cancellationToken);
        if (account is null || account.SellerTrialGrantedAtUtc is not null)
        {
            return;
        }

        var business = await _db.Businesses
            .FirstOrDefaultAsync(
                candidate => candidate.Id == _currentTenant.ActiveBusinessId,
                cancellationToken);
        _logger.LogInformation(
            "Checking web trial recovery for account {AccountId}: restriction={RestrictionReason}, evaluatedAt={EvaluatedAt}, businessId={BusinessId}, status={BusinessStatus}, trialEndsAt={TrialEndsAt}, currentPeriodEndsAt={CurrentPeriodEndsAt}, hasPreapproval={HasPreapproval}, createdAt={CreatedAt}",
            accountId,
            account.SellerTrialRestrictionReason,
            account.SellerTrialEvaluatedAtUtc,
            business?.Id,
            business?.SubscriptionStatus,
            business?.TrialEndsAt,
            business?.CurrentPeriodEndsAt,
            !string.IsNullOrWhiteSpace(business?.PreapprovalId),
            business?.CreatedAt);

        if (account.SellerTrialRestrictionReason != "trial_review_required" ||
            account.SellerTrialEvaluatedAtUtc is not DateTime evaluatedAt)
        {
            return;
        }

        if (business is null ||
            business.SubscriptionStatus != SubscriptionStatus.Expired ||
            business.TrialEndsAt is not null ||
            business.CurrentPeriodEndsAt is not null ||
            business.PreapprovalId is not null)
        {
            return;
        }

        var evaluationWindowStart = evaluatedAt.AddMinutes(-1);
        var evaluationWindowEnd = evaluatedAt.AddMinutes(5);
        if (business.CreatedAt < evaluationWindowStart || business.CreatedAt > evaluationWindowEnd)
        {
            return;
        }

        var now = _timeProvider.GetUtcNow().UtcDateTime;
        account.SellerTrialGrantedAtUtc = now;
        account.SellerTrialDeviceHash = null;
        account.SellerTrialRestrictionReason = null;
        business.PlanTier = PlanTiers.Pro;
        business.SubscriptionStatus = SubscriptionStatus.Trialing;
        business.TrialEndsAt = now.AddDays(14);
        business.CurrentPeriodEndsAt = null;
        business.IsActive = true;

        await _db.SaveChangesAsync(cancellationToken);
        _logger.LogInformation(
            "Recovered the web trial for account {AccountId} and business {BusinessId} after a device-based restriction",
            accountId,
            business.Id);
    }

    private async Task<string> GenerateUniqueSlugAsync(
        string baseSlug,
        CancellationToken cancellationToken)
    {
        baseSlug = baseSlug.Length > 50 ? baseSlug[..50].Trim('-') : baseSlug;
        var slug = baseSlug;
        var suffix = 2;

        while (await _db.Businesses.AnyAsync(b => b.Slug == slug, cancellationToken))
        {
            var suffixText = $"-{suffix++}";
            var maxBaseLength = Math.Max(1, 60 - suffixText.Length);
            var trimmedBase = baseSlug.Length > maxBaseLength
                ? baseSlug[..maxBaseLength].Trim('-')
                : baseSlug;
            slug = $"{trimmedBase}{suffixText}";
        }

        return slug;
    }

    private static string? NormalizeOptional(string? value, int maxLength)
    {
        var normalized = value?.Trim();
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return null;
        }

        return normalized.Length <= maxLength
            ? normalized
            : normalized[..maxLength];
    }

    private static string Slugify(string value)
    {
        var normalized = value.Normalize(NormalizationForm.FormD);
        var slug = new StringBuilder(normalized.Length);
        var lastWasSeparator = false;

        foreach (var rawChar in normalized)
        {
            var category = CharUnicodeInfo.GetUnicodeCategory(rawChar);
            if (category == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            var c = char.ToLowerInvariant(rawChar);
            if (c <= 127 && char.IsLetterOrDigit(c))
            {
                slug.Append(c);
                lastWasSeparator = false;
                continue;
            }

            if (char.IsWhiteSpace(c) || c is '-' or '_')
            {
                if (!lastWasSeparator && slug.Length > 0)
                {
                    slug.Append('-');
                    lastWasSeparator = true;
                }
            }
        }

        return slug.ToString().Trim('-');
    }
}
