using EntregasApi.Models;
using EntregasApi.Services;
using Xunit;

namespace EntregasApi.Tests;

public class OrderUtilitiesPolicyTests
{
    [Fact]
    public void OrderPackagePolicy_EnsureTotal_GeneratesOnlyMissingQrBags()
    {
        var order = new Order { Id = 42, BusinessId = 3 };
        var now = DateTime.UtcNow;

        var first = OrderPackagePolicy.EnsureTotal(order, 2, now);
        Assert.Equal(2, first.Created.Count);
        Assert.True(order.PackagesConfirmed);
        Assert.Equal(2, order.TotalPackages);
        Assert.All(first.Created, p =>
        {
            Assert.StartsWith("NN-ORD42-PKG", p.QrCodeValue);
            Assert.Equal(3, p.BusinessId);
        });

        foreach (var p in first.Created) order.Packages.Add(p);

        var second = OrderPackagePolicy.EnsureTotal(order, 3, now);
        Assert.Single(second.Created);
        Assert.Equal(3, second.Created[0].PackageNumber);
        Assert.Equal(3, order.TotalPackages);
    }

    [Fact]
    public void OrderPaymentPolicy_BlocksApprovedMpAndClosedCashSession()
    {
        Assert.Equal(123456789L, OrderPaymentPolicy.TryGetMercadoPagoId("MP#123456789 | accredited"));
        Assert.Equal(
            OrderPaymentPolicy.RemovalDecision.BlockCashSessionClosed,
            OrderPaymentPolicy.EvaluateRemoval(SessionStatus.Closed, null));
        Assert.Equal(
            OrderPaymentPolicy.RemovalDecision.BlockMercadoPagoApproved,
            OrderPaymentPolicy.EvaluateRemoval(null, "approved"));
        Assert.Equal(
            OrderPaymentPolicy.RemovalDecision.AllowButMayReturn,
            OrderPaymentPolicy.EvaluateRemoval(null, "in_process"));
        Assert.Equal(
            OrderPaymentPolicy.RemovalDecision.Allow,
            OrderPaymentPolicy.EvaluateRemoval(null, "rejected"));
    }

    [Fact]
    public void OrderReminderPolicy_ValidatesFutureTargetAndBuildsMessage()
    {
        var now = new DateTime(2026, 12, 29, 18, 0, 0, DateTimeKind.Utc);
        Assert.NotNull(OrderReminderPolicy.Validate(now.AddMinutes(-10), 15, null, now));
        Assert.Null(OrderReminderPolicy.Validate(now.AddHours(2), 30, "Entregar en oficina", now));

        var remindAt = OrderReminderPolicy.ComputeRemindAt(now.AddHours(2), 30);
        Assert.Equal(now.AddMinutes(90), remindAt);

        var (title, body) = OrderReminderPolicy.BuildMessage(
            "Ana Gómez", now.AddHours(2), "Tocar timbre", now, TimeZoneInfo.Utc);
        Assert.Contains("Ana Gómez", title);
        Assert.Contains("Tocar timbre", body);
    }
}
