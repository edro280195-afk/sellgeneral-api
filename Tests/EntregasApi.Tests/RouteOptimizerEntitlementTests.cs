using EntregasApi.Models;
using EntregasApi.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace EntregasApi.Tests;

public class RouteOptimizerEntitlementTests
{
    [Fact]
    public async Task OptimizeAsync_WithoutTrafficFeature_UsesHeuristicFallback()
    {
        var optimizer = CreateOptimizer(hasTrafficFeature: false);

        var result = await optimizer.OptimizeAsync(CreateStops(), 27.4861, -99.5069);

        Assert.Equal("haversine+2opt", result.Source);
        Assert.Equal(2, result.OrderedStopIds.Count);
    }

    [Fact]
    public async Task OptimizeAsync_WithTrafficFeatureButNoGoogleKey_UsesEliteHeuristicFallback()
    {
        var optimizer = CreateOptimizer(hasTrafficFeature: true);

        var result = await optimizer.OptimizeAsync(CreateStops(), 27.4861, -99.5069);

        Assert.Equal("elite-haversine+2opt", result.Source);
        Assert.Equal(2, result.OrderedStopIds.Count);
    }

    [Fact]
    public async Task OptimizeWithRoadNetworkAsync_WithoutOrsKey_FallsBackToLocalWithMessage()
    {
        var optimizer = CreateOptimizer(hasTrafficFeature: false);

        var result = await optimizer.OptimizeWithRoadNetworkAsync(CreateStops(), 27.4861, -99.5069);

        Assert.Equal("haversine-fallback", result.Source);
        Assert.Equal(2, result.OrderedStopIds.Count);
        Assert.False(string.IsNullOrWhiteSpace(result.Message));
    }

    [Fact]
    public async Task OptimizeWithRoadNetworkAsync_WithValidOrsResponse_ReturnsOrsVroomRoute()
    {
        var orsJson = """
        {
          "code": 0,
          "unassigned": [],
          "routes": [
            {
              "distance": 4320,
              "duration": 610,
              "geometry": "}_se}A~|o}Q??",
              "steps": [
                { "type": "start" },
                { "type": "job", "id": 2 },
                { "type": "job", "id": 1 }
              ]
            }
          ]
        }
        """;

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenRouteService:ApiKey"] = "test-ors-key"
            })
            .Build();

        var handler = new StubHttpMessageHandler(orsJson);
        var optimizer = new RouteOptimizerService(
            new FakeEntitlementService(hasTrafficFeature: false),
            new StubHttpClientFactory(new HttpClient(handler)),
            config,
            NullLogger<RouteOptimizerService>.Instance);

        var result = await optimizer.OptimizeWithRoadNetworkAsync(CreateStops(), 27.4861, -99.5069);

        Assert.Equal("ors-vroom", result.Source);
        Assert.Equal(new[] { "order:2", "order:1" }, result.OrderedStopIds);
        Assert.Equal(4320, result.DistanceMeters);
        Assert.Equal(610, result.DurationSeconds);
        Assert.Equal("}_se}A~|o}Q??", result.PolylineEncoded);
    }

    private static RouteOptimizerService CreateOptimizer(bool hasTrafficFeature)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Google:RoutesApiKey"] = "dummy"
            })
            .Build();

        return new RouteOptimizerService(
            new FakeEntitlementService(hasTrafficFeature),
            new NoopHttpClientFactory(),
            config,
            NullLogger<RouteOptimizerService>.Instance);
    }

    private static List<RouteStop> CreateStops()
    {
        return new List<RouteStop>
        {
            new("order:1", 27.4900, -99.5000),
            new("order:2", 27.5100, -99.5200)
        };
    }

    private sealed class FakeEntitlementService : IEntitlementService
    {
        private readonly bool _hasTrafficFeature;

        public FakeEntitlementService(bool hasTrafficFeature)
        {
            _hasTrafficFeature = hasTrafficFeature;
        }

        public Task<bool> HasFeatureAsync(Feature feature, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(feature == Feature.TrafficRouteOptimization && _hasTrafficFeature);
        }

        public Task<int> GetLimitAsync(LimitKey limitKey, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(int.MaxValue);
        }

        public Task<string> EffectivePlanTierAsync(CancellationToken cancellationToken = default)
        {
            return Task.FromResult(_hasTrafficFeature ? PlanTiers.Elite : PlanTiers.Basico);
        }

        public Task<SubscriptionSnapshot> GetSubscriptionSnapshotAsync(CancellationToken cancellationToken = default)
        {
            var effectivePlan = _hasTrafficFeature ? PlanTiers.Elite : PlanTiers.Basico;
            return Task.FromResult(new SubscriptionSnapshot(
                effectivePlan,
                effectivePlan,
                SubscriptionStatus.Active,
                null,
                null,
                null,
                null,
                false,
                0,
                3));
        }

        public Task EnsureWithinLimitAsync(
            LimitKey limitKey,
            int currentCount,
            CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<Feature>> GetEnabledFeaturesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<Feature>>(_hasTrafficFeature
                ? new[] { Feature.TrafficRouteOptimization }
                : Array.Empty<Feature>());
    }

    private sealed class NoopHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            return new HttpClient();
        }
    }

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        private readonly HttpClient _client;
        public StubHttpClientFactory(HttpClient client) => _client = client;
        public HttpClient CreateClient(string name) => _client;
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly string _json;
        public StubHttpMessageHandler(string json) => _json = json;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(_json, System.Text.Encoding.UTF8, "application/json")
            };
            return Task.FromResult(response);
        }
    }
}
