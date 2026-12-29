using EntregasApi.Models;

namespace EntregasApi.Services;

/// <summary>
/// Regla única de bolsas por pedido. Las bolsas reales (OrderPackage, con su QR) son la fuente
/// de verdad y Order.TotalPackages es su reflejo para que el tablero, las etiquetas y el chofer
/// siempre coincidan.
/// </summary>
public static class OrderPackagePolicy
{
    public const int MaxPackagesPerOrder = 50;

    public static string? ValidateTotal(int? total) => total switch
    {
        < 0 => "El número de bolsas no puede ser negativo 🥺",
        > MaxPackagesPerOrder => TooManyMessage(),
        _ => null
    };

    public static string? ValidateAddition(int existing, int count) =>
        existing + count > MaxPackagesPerOrder ? TooManyMessage() : null;

    private static string TooManyMessage() =>
        $"Un pedido no puede llevar más de {MaxPackagesPerOrder} bolsas 🥺";

    public static PackageSyncResult AddPackages(
        Order order,
        int count,
        DateTime nowUtc,
        LabelMediaSize mediaSize = LabelMediaSize.Shipping4x6)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);

        var existing = order.Packages.Count;
        var created = BuildPackages(order, count, nowUtc, mediaSize);
        SyncCounters(order, existing + created.Count, createdAny: true);
        return new PackageSyncResult(created, existing + count, existing + created.Count);
    }

    public static PackageSyncResult EnsureTotal(
        Order order,
        int total,
        DateTime nowUtc,
        LabelMediaSize mediaSize = LabelMediaSize.Shipping4x6)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(total);

        var existing = order.Packages.Count;
        var missing = Math.Max(0, total - existing);
        var created = missing > 0 ? BuildPackages(order, missing, nowUtc, mediaSize) : new List<OrderPackage>();
        SyncCounters(order, existing + created.Count, createdAny: created.Count > 0);
        return new PackageSyncResult(created, total, existing + created.Count);
    }

    public static PackageSyncResult ApplyDeclaration(
        Order order,
        int? total,
        bool confirmed,
        DateTime nowUtc,
        LabelMediaSize mediaSize = LabelMediaSize.Shipping4x6)
    {
        var existing = order.Packages.Count;

        if (!confirmed && existing == 0)
        {
            order.TotalPackages = total;
            order.PackagesConfirmed = false;
            return new PackageSyncResult(Array.Empty<OrderPackage>(), total ?? 0, 0);
        }

        return EnsureTotal(order, total ?? existing, nowUtc, mediaSize);
    }

    private static List<OrderPackage> BuildPackages(
        Order order,
        int count,
        DateTime nowUtc,
        LabelMediaSize mediaSize)
    {
        if (order.Id <= 0)
            throw new InvalidOperationException("El pedido debe estar guardado antes de generar sus bolsas.");

        var nextNumber = order.Packages.Count > 0 ? order.Packages.Max(p => p.PackageNumber) + 1 : 1;
        var created = new List<OrderPackage>(count);

        for (var i = 0; i < count; i++)
        {
            var packageId = Guid.NewGuid();
            created.Add(new OrderPackage
            {
                Id = packageId,
                BusinessId = order.BusinessId,
                OrderId = order.Id,
                PackageNumber = nextNumber + i,
                QrCodeValue = $"NN-ORD{order.Id}-PKG{packageId.ToString()[..8].ToUpperInvariant()}",
                Status = PackageTrackingStatus.Packed,
                MediaSize = mediaSize,
                CreatedAt = nowUtc
            });
        }

        return created;
    }

    private static void SyncCounters(Order order, int actualTotal, bool createdAny)
    {
        order.TotalPackages = actualTotal;
        order.PackagesConfirmed = true;
        order.PackagesReminderSentAt = null;

        if (createdAny)
        {
            order.IsFullyPacked = true;
            order.IsFullyLoaded = false;
        }
    }
}

public sealed record PackageSyncResult(IReadOnlyList<OrderPackage> Created, int RequestedTotal, int ActualTotal)
{
    public bool KeptMoreThanRequested => ActualTotal > RequestedTotal;
}
