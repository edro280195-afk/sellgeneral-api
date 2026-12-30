using EntregasApi.DTOs;
using EntregasApi.Models;
using EntregasApi.Services;
using Xunit;

namespace EntregasApi.Tests;

public class RaffleTopBuyersRankingTests
{
    private sealed class StubCurrentBusiness : ICurrentBusiness
    {
        private readonly Business _biz = new() { Id = 1, Name = "Neni Store", Slug = "neni", DepotLat = 0, DepotLng = 0, GeocodingRegion = "MX" };
        public Business Current => _biz;
        public Task<Business> GetAsync(CancellationToken cancellationToken = default) => Task.FromResult(_biz);
    }

    [Fact]
    public async Task GetTopBuyersRanking_CountsDeliveredNetSubtotalExcludesMergedAndBlacklistAndCountsTandas()
    {
        using var ctx = TestDbContextFactory.Create();
        var ana = new Client { BusinessId = 1, Name = "Ana VIP", NormalizedName = "ana vip", Phone = "8671112222", Tag = ClientTag.Vip };
        var betty = new Client { BusinessId = 1, Name = "Betty Frecuente", NormalizedName = "betty frecuente", Phone = "8673334444", Tag = ClientTag.None };
        var blocked = new Client { BusinessId = 1, Name = "Bloqueada", NormalizedName = "bloqueada", Tag = ClientTag.Blacklist };
        ctx.Clients.AddRange(ana, betty, blocked);

        var prod = new TandaProduct { Id = Guid.NewGuid(), BusinessId = 1, Name = "Bolsa", BasePrice = 500m, IsActive = true };
        var tanda1 = new Tanda { Id = Guid.NewGuid(), BusinessId = 1, ProductId = prod.Id, Name = "T1", TotalWeeks = 5, WeeklyAmount = 100m, StartDate = new DateTime(2026, 2, 1), Status = "Active", AccessToken = Guid.NewGuid().ToString("N") };
        var tanda2 = new Tanda { Id = Guid.NewGuid(), BusinessId = 1, ProductId = prod.Id, Name = "T2", TotalWeeks = 5, WeeklyAmount = 100m, StartDate = new DateTime(2026, 3, 1), Status = "Completed", AccessToken = Guid.NewGuid().ToString("N") };
        var tandaCancel = new Tanda { Id = Guid.NewGuid(), BusinessId = 1, ProductId = prod.Id, Name = "TC", TotalWeeks = 5, WeeklyAmount = 100m, StartDate = new DateTime(2026, 4, 1), Status = "Cancelled", AccessToken = Guid.NewGuid().ToString("N") };
        ctx.TandaProducts.Add(prod);
        ctx.Tandas.AddRange(tanda1, tanda2, tandaCancel);
        await ctx.SaveChangesAsync();

        ctx.TandaParticipants.AddRange(
            new TandaParticipant { Id = Guid.NewGuid(), BusinessId = 1, TandaId = tanda1.Id, CustomerId = betty.Id, AssignedTurn = 1 },
            new TandaParticipant { Id = Guid.NewGuid(), BusinessId = 1, TandaId = tanda2.Id, CustomerId = betty.Id, AssignedTurn = 1 },
            new TandaParticipant { Id = Guid.NewGuid(), BusinessId = 1, TandaId = tandaCancel.Id, CustomerId = betty.Id, AssignedTurn = 1 });

        ctx.Orders.AddRange(
            // Ana: 1 delivered order in 2026: subtotal 1000 - discount 100 = 900 (shipping 80 ignored)
            new Order { BusinessId = 1, ClientId = ana.Id, Subtotal = 1000m, DiscountAmount = 100m, ShippingCost = 80m, Total = 980m, Status = OrderStatus.Delivered, CreatedAt = new DateTime(2026, 5, 10, 18, 0, 0, DateTimeKind.Utc), AccessToken = "o1" },
            // Ana: merged order must NOT double count
            new Order { BusinessId = 1, ClientId = ana.Id, Subtotal = 500m, DiscountAmount = 0m, ShippingCost = 60m, Total = 560m, Status = OrderStatus.Delivered, MergedIntoOrderId = 999, CreatedAt = new DateTime(2026, 5, 11, 18, 0, 0, DateTimeKind.Utc), AccessToken = "o2" },
            // Ana: 2025 order outside 2026 filter
            new Order { BusinessId = 1, ClientId = ana.Id, Subtotal = 2000m, DiscountAmount = 0m, ShippingCost = 60m, Total = 2060m, Status = OrderStatus.Delivered, CreatedAt = new DateTime(2025, 11, 1, 18, 0, 0, DateTimeKind.Utc), AccessToken = "o3" },
            // Betty: 2 delivered orders in 2026: 300 + 250 = 550
            new Order { BusinessId = 1, ClientId = betty.Id, Subtotal = 300m, DiscountAmount = 0m, ShippingCost = 60m, Total = 360m, Status = OrderStatus.Delivered, CreatedAt = new DateTime(2026, 6, 1, 18, 0, 0, DateTimeKind.Utc), AccessToken = "o4" },
            new Order { BusinessId = 1, ClientId = betty.Id, Subtotal = 250m, DiscountAmount = 0m, ShippingCost = 60m, Total = 310m, Status = OrderStatus.Delivered, CreatedAt = new DateTime(2026, 6, 2, 18, 0, 0, DateTimeKind.Utc), AccessToken = "o5" },
            // Blacklist order excluded
            new Order { BusinessId = 1, ClientId = blocked.Id, Subtotal = 5000m, DiscountAmount = 0m, ShippingCost = 60m, Total = 5060m, Status = OrderStatus.Delivered, CreatedAt = new DateTime(2026, 6, 3, 18, 0, 0, DateTimeKind.Utc), AccessToken = "o6" }
        );
        await ctx.SaveChangesAsync();

        var service = new RaffleService(ctx, new StubCurrentBusiness());

        // Sort by amount in 2026
        var byAmount = await service.GetTopBuyersRankingAsync(year: 2026, sortBy: "amount");
        Assert.Equal(2, byAmount.Buyers.Count);
        Assert.Equal("Ana VIP", byAmount.Buyers[0].Name);
        Assert.Equal(900m, byAmount.Buyers[0].TotalSpent);
        Assert.Equal(1, byAmount.Buyers[0].OrdersCount);
        Assert.Equal("Betty Frecuente", byAmount.Buyers[1].Name);
        Assert.Equal(550m, byAmount.Buyers[1].TotalSpent);
        Assert.Equal(2, byAmount.Buyers[1].OrdersCount);
        Assert.Equal(2, byAmount.Buyers[1].TandasCount); // Cancelled tanda ignored!

        // Sort by orders count -> Betty first!
        var byOrders = await service.GetTopBuyersRankingAsync(year: 2026, sortBy: "orders");
        Assert.Equal("Betty Frecuente", byOrders.Buyers[0].Name);

        // All-time includes 2025 order -> Ana has 2900
        var allTime = await service.GetTopBuyersRankingAsync(allTime: true);
        Assert.Equal(2900m, allTime.Buyers.Single(b => b.ClientId == ana.Id).TotalSpent);
    }
}
