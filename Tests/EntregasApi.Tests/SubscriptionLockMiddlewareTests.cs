using System.Security.Claims;
using EntregasApi.Models;
using EntregasApi.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace EntregasApi.Tests;

public class SubscriptionLockMiddlewareTests
{
    [Fact]
    public async Task LockedAuthenticatedBusinessEndpoint_ReturnsPaymentRequired()
    {
        var nextCalled = false;
        var middleware = new SubscriptionLockMiddleware(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        });
        var context = CreateContext(new AuthorizeAttribute());
        var tenant = new TestCurrentTenant(10);
        var entitlements = new FakeEntitlementService(isLocked: true);

        await middleware.InvokeAsync(context, tenant, entitlements);

        Assert.False(nextCalled);
        Assert.Equal(StatusCodes.Status402PaymentRequired, context.Response.StatusCode);
    }

    [Fact]
    public async Task ExplicitSubscriptionRecoveryEndpoint_AllowsNextMiddleware()
    {
        var nextCalled = false;
        var middleware = new SubscriptionLockMiddleware(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        });
        var context = CreateContext(new AuthorizeAttribute(), new AllowSubscriptionRecoveryAttribute());
        var tenant = new TestCurrentTenant(10);
        var entitlements = new FakeEntitlementService(isLocked: true);

        await middleware.InvokeAsync(context, tenant, entitlements);

        Assert.True(nextCalled);
    }

    [Fact]
    public async Task ReadOnlyBusinessEndpoint_AllowsReadsButRejectsWrites()
    {
        var readNextCalled = false;
        var readMiddleware = new SubscriptionLockMiddleware(_ =>
        {
            readNextCalled = true;
            return Task.CompletedTask;
        });
        var tenant = new TestCurrentTenant(10);
        var entitlements = new FakeEntitlementService(
            isLocked: false,
            accessLevel: SubscriptionAccessLevelNames.ReadOnly);
        var readContext = CreateContext("GET", "/api/orders", new AuthorizeAttribute());

        await readMiddleware.InvokeAsync(readContext, tenant, entitlements);

        Assert.True(readNextCalled);
        Assert.Equal(StatusCodes.Status200OK, readContext.Response.StatusCode);

        var writeNextCalled = false;
        var writeMiddleware = new SubscriptionLockMiddleware(_ =>
        {
            writeNextCalled = true;
            return Task.CompletedTask;
        });
        var writeContext = CreateContext("POST", "/api/orders", new AuthorizeAttribute());

        await writeMiddleware.InvokeAsync(writeContext, tenant, entitlements);

        Assert.False(writeNextCalled);
        Assert.Equal(StatusCodes.Status402PaymentRequired, writeContext.Response.StatusCode);
    }

    [Fact]
    public async Task LockedPublicOrderLink_ReturnsGone()
    {
        var nextCalled = false;
        var middleware = new SubscriptionLockMiddleware(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        });
        var context = CreateContext("GET", "/api/pedido/public-token", new AllowAnonymousAttribute());
        var tenant = new TestCurrentTenant(10);
        var entitlements = new FakeEntitlementService(isLocked: true);

        await middleware.InvokeAsync(context, tenant, entitlements);

        Assert.False(nextCalled);
        Assert.Equal(StatusCodes.Status410Gone, context.Response.StatusCode);
    }

    [Fact]
    public async Task PublicEndpoint_AllowsNextMiddleware()
    {
        var nextCalled = false;
        var middleware = new SubscriptionLockMiddleware(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        });
        var context = CreateContext(new AllowAnonymousAttribute());
        var tenant = new TestCurrentTenant(10, isResolved: false);
        var entitlements = new FakeEntitlementService(isLocked: true);

        await middleware.InvokeAsync(context, tenant, entitlements);

        Assert.True(nextCalled);
    }

    private static DefaultHttpContext CreateContext(params object[] metadata)
        => CreateContext("GET", "/api/test", metadata);

    private static DefaultHttpContext CreateContext(string method, string path, params object[] metadata)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Path = path;
        context.User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, "1")],
            authenticationType: "test"));
        context.Response.Body = new MemoryStream();
        context.SetEndpoint(new Endpoint(
            _ => Task.CompletedTask,
            new EndpointMetadataCollection(metadata),
            displayName: "test"));

        return context;
    }

    private sealed class TestCurrentTenant : ICurrentTenant
    {
        public TestCurrentTenant(int businessId, bool isResolved = true)
        {
            ActiveBusinessId = businessId;
            IsResolved = isResolved;
        }

        public int ActiveBusinessId { get; private set; }
        public bool IsResolved { get; }
        public void SetBusiness(int businessId) => ActiveBusinessId = businessId;
    }

    private sealed class FakeEntitlementService : IEntitlementService
    {
        private readonly bool _isLocked;
        private readonly string _accessLevel;

        public FakeEntitlementService(
            bool isLocked,
            string? accessLevel = null)
        {
            _isLocked = isLocked;
            _accessLevel = accessLevel ?? (isLocked
                ? SubscriptionAccessLevelNames.BillingOnly
                : SubscriptionAccessLevelNames.Full);
        }

        public Task<bool> HasFeatureAsync(Feature feature, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(!_isLocked);
        }

        public Task<int> GetLimitAsync(LimitKey limitKey, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(_isLocked ? 0 : int.MaxValue);
        }

        public Task<string> EffectivePlanTierAsync(CancellationToken cancellationToken = default)
        {
            return Task.FromResult(_isLocked ? PlanTiers.Locked : PlanTiers.Pro);
        }

        public Task<SubscriptionSnapshot> GetSubscriptionSnapshotAsync(CancellationToken cancellationToken = default)
        {
            var effectivePlan = _isLocked ? PlanTiers.Locked : PlanTiers.Pro;
            return Task.FromResult(new SubscriptionSnapshot(
                effectivePlan,
                PlanTiers.Pro,
                _isLocked ? SubscriptionStatus.Expired : SubscriptionStatus.Active,
                null,
                null,
                null,
                null,
                _isLocked,
                0,
                3,
                _accessLevel));
        }

        public Task EnsureWithinLimitAsync(
            LimitKey limitKey,
            int currentCount,
            CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<Feature>> GetEnabledFeaturesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<Feature>>(Array.Empty<Feature>());
    }
}
