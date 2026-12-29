using EntregasApi.DTOs;
using EntregasApi.Models;
using EntregasApi.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace EntregasApi.Tests;

public class TandaParityServiceTests
{
    private sealed class FakeCloudinaryService : ICloudinaryService
    {
        public string? LastFolder { get; private set; }
        public Task<string> UploadAsync(Stream stream, string fileName, string folder)
        {
            LastFolder = folder;
            return Task.FromResult($"https://cdn.example.com/{folder}/{fileName}");
        }
    }

    private sealed class FakeOcrService(decimal? amount) : ITandaPaymentOcrService
    {
        public Task<TandaPaymentOcrResult> ExtractAsync(Stream image, CancellationToken cancellationToken = default) =>
            Task.FromResult(new TandaPaymentOcrResult(amount, DateTime.UtcNow, $"Importe ${amount}", 0.92m));
    }

    private sealed class FakeCurrentTenant : ICurrentTenant
    {
        public int ActiveBusinessId { get; private set; } = 1;
        public bool IsResolved { get; private set; }
        public void SetBusiness(int businessId)
        {
            ActiveBusinessId = businessId;
            IsResolved = true;
        }
    }

    [Fact]
    public async Task CreateTanda_SupportsUsdCurrencyMixedItemsAndKpiTotals()
    {
        using var ctx = TestDbContextFactory.Create();
        var client = new Client { BusinessId = 1, Name = "Ana López", NormalizedName = "ana lopez" };
        var product = new TandaProduct { Id = Guid.NewGuid(), BusinessId = 1, Name = "Set Cosméticos", BasePrice = 1000m, IsActive = true };
        ctx.Clients.Add(client);
        ctx.TandaProducts.Add(product);
        await ctx.SaveChangesAsync();

        var service = new TandaService(ctx);
        var created = await service.CreateTandaAsync(new CreateTandaDto
        {
            ProductId = product.Id,
            Name = "Tanda USD #1",
            TotalWeeks = 2,
            WeeklyAmount = 200m,
            StartDate = DateTime.UtcNow.Date,
            Currency = "usd",
            ItemCost = 20m,
            ExchangeRate = 19.5m,
            Participants =
            [
                new CreateTandaParticipantDto
                {
                    CustomerId = client.Id,
                    AssignedTurn = 1,
                    Items =
                    [
                        new CreateTandaParticipantItemDto { ProductId = product.Id, ProductName = "Labial", Quantity = 2, UnitPrice = 150m, WeeklyAmount = 75m, Variant = "Rosa" },
                        new CreateTandaParticipantItemDto { ProductName = "Bolsa", Quantity = 1, UnitPrice = 300m, WeeklyAmount = 150m }
                    ]
                },
                new CreateTandaParticipantDto
                {
                    CustomerId = client.Id,
                    AssignedTurn = 2
                }
            ]
        });

        Assert.Equal("USD", created.Currency);
        Assert.Equal(20m, created.ItemCost);
        Assert.Equal(19.5m, created.ExchangeRate);
        Assert.Equal(2, created.ParticipantCount);
        Assert.Equal(0, created.AvailablePlaces);
        // Participant 1 weekly = 2*75 + 1*150 = 300 (expected 600); Participant 2 weekly = 200 (expected 400)
        Assert.Equal(1000m, created.ExpectedAmount);
        Assert.Equal(1000m, created.BalanceDue);
        Assert.Equal(2, created.Participants![0].Items.Count);
        Assert.False(string.IsNullOrWhiteSpace(created.Participants[0].PublicAccessToken));
    }

    [Fact]
    public async Task UploadAndApprovePaymentProof_IsolatesTenantSetsOcrAndRegistersPayment()
    {
        using var ctx = TestDbContextFactory.Create();
        var business = new Business { Id = 1, Name = "Neni Store", Slug = "neni-store", BrandPrimaryColor = "#FF5FA2", DepotLat = 0, DepotLng = 0, GeocodingRegion = "MX" };
        var client = new Client { BusinessId = 1, Name = "María Ruiz", NormalizedName = "maria ruiz" };
        var product = new TandaProduct { Id = Guid.NewGuid(), BusinessId = 1, Name = "Bolso", BasePrice = 500m, IsActive = true };
        ctx.Businesses.Add(business);
        ctx.Clients.Add(client);
        ctx.TandaProducts.Add(product);
        await ctx.SaveChangesAsync();

        var cloudinary = new FakeCloudinaryService();
        var ocr = new FakeOcrService(100m);
        var tenant = new FakeCurrentTenant();
        var service = new TandaService(ctx, cloudinary: cloudinary, paymentOcr: ocr, currentTenant: tenant);

        var tanda = await service.CreateTandaAsync(new CreateTandaDto
        {
            ProductId = product.Id,
            Name = "Tanda Bolsos",
            TotalWeeks = 1,
            WeeklyAmount = 100m,
            StartDate = DateTime.UtcNow.Date,
            Participants = [new CreateTandaParticipantDto { CustomerId = client.Id, AssignedTurn = 1 }]
        });

        var personalToken = tanda.Participants![0].PublicAccessToken!;
        var pngBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D };
        await using var stream = new MemoryStream(pngBytes);

        var upload = await service.UploadPaymentProofAsync(personalToken, 1, 100m, stream, "ticket.png", "image/png");
        Assert.Equal("Pending", upload.Proof.Status);
        Assert.Equal(100m, upload.Proof.OcrAmount);
        Assert.Equal(1, upload.BusinessId);
        Assert.True(tenant.IsResolved);
        Assert.Equal("tanda-proofs", cloudinary.LastFolder);

        // Vista pública por token personal devuelve CurrentParticipant + comprobante pendiente
        var publicView = await service.GetTandaByTokenAsync(personalToken);
        Assert.NotNull(publicView?.CurrentParticipant);
        Assert.Single(publicView!.CurrentParticipant!.PaymentProofs);
        Assert.Equal("Neni Store", publicView.BusinessName);

        // Admin aprueba comprobante -> registra TandaPayment verificado
        var reviewed = await service.ReviewPaymentProofAsync(
            upload.Proof.Id,
            new ReviewTandaPaymentProofDto { Approve = true },
            "admin@nenis.app");
        Assert.Equal("Approved", reviewed.Status);

        var refreshed = await service.GetTandaByIdAsync(tanda.Id);
        Assert.Equal(100m, refreshed!.CollectedAmount);
        Assert.Equal(0m, refreshed.BalanceDue);
        Assert.Equal(100m, refreshed.ProgressPercentage);
    }

    [Fact]
    public async Task UpdatePlacesAsync_SupportsMovingParticipantsAcrossEmptySlots()
    {
        using var ctx = TestDbContextFactory.Create();
        var client = new Client { BusinessId = 1, Name = "Sofía", NormalizedName = "sofia" };
        var product = new TandaProduct { Id = Guid.NewGuid(), BusinessId = 1, Name = "Perfume", BasePrice = 800m, IsActive = true };
        ctx.Clients.Add(client);
        ctx.TandaProducts.Add(product);
        var tanda = new Tanda
        {
            Id = Guid.NewGuid(),
            BusinessId = 1,
            ProductId = product.Id,
            Name = "Tanda Con Huecos",
            TotalWeeks = 4,
            WeeklyAmount = 200m,
            StartDate = DateTime.UtcNow.Date,
            Status = "Active",
            AccessToken = Guid.NewGuid().ToString("N")
        };
        var p1 = new TandaParticipant { Id = Guid.NewGuid(), BusinessId = 1, TandaId = tanda.Id, CustomerId = client.Id, AssignedTurn = 1 };
        var p2 = new TandaParticipant { Id = Guid.NewGuid(), BusinessId = 1, TandaId = tanda.Id, CustomerId = client.Id, AssignedTurn = 2 };
        ctx.Tandas.Add(tanda);
        ctx.TandaParticipants.AddRange(p1, p2);
        await ctx.SaveChangesAsync();

        var service = new TandaService(ctx);
        await service.UpdatePlacesAsync(tanda.Id,
        [
            new TandaPlaceAssignmentDto { ParticipantId = p1.Id, AssignedTurn = 3 },
            new TandaPlaceAssignmentDto { ParticipantId = p2.Id, AssignedTurn = 4 }
        ]);

        var updated = await ctx.TandaParticipants.Where(p => p.TandaId == tanda.Id).ToListAsync();
        Assert.Equal(3, updated.Single(p => p.Id == p1.Id).AssignedTurn);
        Assert.Equal(4, updated.Single(p => p.Id == p2.Id).AssignedTurn);
    }
}
