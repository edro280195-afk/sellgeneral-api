using EntregasApi.Data;
using EntregasApi.Models;
using Microsoft.EntityFrameworkCore;

namespace EntregasApi.Services;

public class OrderService : IOrderService
{
    private readonly AppDbContext _db;

    public OrderService(AppDbContext db)
    {
        _db = db;
    }

    /// <inheritdoc />
    public async Task SyncOrderExpirationsAsync(int clientId)
    {
        try
        {
            var client = await _db.Clients.FindAsync(clientId);
            if (client == null) return;

            var pendingOrders = await _db.Orders
                .Where(o => o.ClientId == clientId && o.Status == OrderStatus.Pending)
                .ToListAsync();

            if (!pendingOrders.Any()) return;

            foreach (var order in pendingOrders)
            {
                var dates = CalculateOrderDates(client.Type, order.CreatedAt, order.ScheduledDeliveryDate);
                order.ExpiresAt = dates.ExpiresAt;
                order.ScheduledDeliveryDate = dates.ScheduledDeliveryDate;
            }

            // No llamamos SaveChangesAsync aquí — el llamador decide cuándo guardar
            // para permitir agrupar con otras operaciones en la misma transacción.
        }
        catch (Exception ex)
        {
            // Log exception here in a real scenario
            Console.WriteLine($"Error syncing order expirations for client {clientId}: {ex.Message}");
        }
    }

    /// <inheritdoc />
    public (DateTime ExpiresAt, DateTime ScheduledDeliveryDate) CalculateOrderDates(string clientType, DateTime createdAt, DateTime? manualDate = null)
    {
        var mexicoZone = BackendExtensions.GetMexicoZone();

        if (manualDate.HasValue)
        {
            // Si hay fecha manual (asumimos que viene como Date local sin hora)
            DateTime localDelivery;
            if (manualDate.Value.Kind == DateTimeKind.Utc)
            {
                localDelivery = TimeZoneInfo.ConvertTimeFromUtc(manualDate.Value, mexicoZone).Date;
            }
            else
            {
                localDelivery = manualDate.Value.Date;
            }

            // El vencimiento es 2 días después de la entrega (martes 23:59 si
            // la entrega es domingo, pero aplica a cualquier día manual).
            var localExpiration = localDelivery.AddDays(2);

            return (
                TimeZoneInfo.ConvertTimeToUtc(localExpiration, mexicoZone),
                TimeZoneInfo.ConvertTimeToUtc(localDelivery, mexicoZone)
            );
        }
        else
        {
            // Regla de negocio:
            //   • Entrega programada: depende del tipo de clienta (Nueva = próximo
            //     domingo; Frecuente/VIP = segundo domingo).
            //   • Vigencia del enlace: 2 días después de la entrega (martes 23:59
            //     hora México cuando la entrega es domingo).
            var localDelivery = ComputeLocalDeliveryDate(clientType, createdAt);
            var localExpiration = localDelivery.AddDays(2);

            return (
                TimeZoneInfo.ConvertTimeToUtc(localExpiration, mexicoZone),
                TimeZoneInfo.ConvertTimeToUtc(localDelivery, mexicoZone)
            );
        }
    }

    /// <inheritdoc />
    public DateTime CalculateExpiration(string clientType, DateTime createdAt)
    {
        var mexicoZone = BackendExtensions.GetMexicoZone();

        // Enforce UTC kind to prevent ArgumentException from TimeZoneInfo.ConvertTimeFromUtc
        if (createdAt.Kind == DateTimeKind.Unspecified)
        {
            createdAt = DateTime.SpecifyKind(createdAt, DateTimeKind.Utc);
        }

        // Vigencia: la entrega depende del tipo de clienta (Nueva = próximo domingo;
        // Frecuente/VIP = segundo domingo) y el enlace expira 2 días después.
        var localDelivery = ComputeLocalDeliveryDate(clientType, createdAt);
        var localExpiration = localDelivery.AddDays(2);

        return TimeZoneInfo.ConvertTimeToUtc(localExpiration, mexicoZone);
    }

    /// <summary>
    /// Fecha (sin hora, hora local de México) de la entrega programada según el tipo
    /// de clienta:
    ///   • Nueva:           el próximo domingo.
    ///   • Frecuente / VIP: el segundo domingo (próximo domingo + 7 días).
    /// </summary>
    private static DateTime ComputeLocalDeliveryDate(string? clientType, DateTime createdAtUtc)
    {
        var localDelivery = NextSunday(createdAtUtc);
        if (IsFrequentType(clientType)) localDelivery = localDelivery.AddDays(7);
        return localDelivery;
    }

    /// <summary>Frecuente y VIP comparten regla de entrega (segundo domingo).</summary>
    private static bool IsFrequentType(string? clientType)
    {
        if (string.IsNullOrWhiteSpace(clientType)) return false;
        return clientType.Trim().Equals("Frecuente", StringComparison.OrdinalIgnoreCase)
            || clientType.Trim().Equals("VIP", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Estados en los que un pedido ya "tocó" logística y no debe tocarse con una fusión.</summary>
    private static readonly OrderStatus[] NotMergeableStatuses =
    {
        OrderStatus.InRoute, OrderStatus.Delivered, OrderStatus.NotDelivered,
        OrderStatus.Canceled, OrderStatus.Shipped
    };

    /// <inheritdoc />
    public async Task<OrderMergeResult> MergeOrdersAsync(
        int targetOrderId,
        int sourceOrderId,
        bool mergeClients = false,
        bool useSourceClientName = false)
    {
        if (targetOrderId == sourceOrderId)
            return OrderMergeResult.Fail("Un pedido no se puede fusionar consigo mismo.");

        var target = await _db.Orders
            .Include(o => o.Items)
            .Include(o => o.Payments)
            .Include(o => o.Packages)
            .Include(o => o.PaymentReports)
            .Include(o => o.Client).ThenInclude(c => c.Aliases)
            .FirstOrDefaultAsync(o => o.Id == targetOrderId);
        if (target == null) return OrderMergeResult.Fail("El pedido destino no existe.");

        var source = await _db.Orders
            .Include(o => o.Items)
            .Include(o => o.Payments)
            .Include(o => o.Packages)
            .Include(o => o.PaymentReports)
            .Include(o => o.Client).ThenInclude(c => c.Aliases)
            .FirstOrDefaultAsync(o => o.Id == sourceOrderId);
        if (source == null) return OrderMergeResult.Fail("El pedido de origen no existe.");

        if (source.MergedIntoOrderId.HasValue)
            return OrderMergeResult.Fail($"El pedido #{source.Id} ya se había fusionado antes con el #{source.MergedIntoOrderId}.");
        if (target.MergedIntoOrderId.HasValue)
            return OrderMergeResult.Fail($"El pedido #{target.Id} ya no está vigente: se fusionó con el #{target.MergedIntoOrderId}. Usa ese en su lugar.");

        if (NotMergeableStatuses.Contains(source.Status))
            return OrderMergeResult.Fail($"El pedido #{source.Id} está '{source.Status}' y ya no se puede fusionar (solo pedidos Pendientes, Confirmados o Pospuestos).");
        if (NotMergeableStatuses.Contains(target.Status))
            return OrderMergeResult.Fail($"El pedido #{target.Id} está '{target.Status}' y no puede recibir una fusión (solo pedidos Pendientes, Confirmados o Pospuestos).");

        if (source.Packages.Any())
            return OrderMergeResult.Fail($"El pedido #{source.Id} ya tiene bolsas/QR generados; quítalas antes de fusionarlo para no perder el rastro de esos códigos.");

        if (source.OrderConsolidationId.HasValue || target.OrderConsolidationId.HasValue)
            return OrderMergeResult.Fail("Uno de los pedidos ya forma parte de una bolsa consolidada; quítalo de la bolsa antes de fusionarlo.");

        bool crossClient = source.ClientId != target.ClientId;
        bool shouldMergeClients = crossClient && mergeClients;
        int itemsMoved = source.Items.Count;
        decimal amountMoved = source.Subtotal;
        decimal paymentsMoved = source.Payments.Sum(p => p.Amount);
        string sourceOriginalClientName = source.Client?.Name ?? "";
        string targetOriginalClientName = target.Client?.Name ?? "";
        int sourceOriginalClientId = source.ClientId;

        foreach (var item in source.Items.ToList())
        {
            item.OrderId = target.Id;
            item.OriginalOrderId ??= source.Id;
            if (crossClient && !shouldMergeClients)
            {
                item.OriginalClientId ??= source.ClientId;
                item.OriginalClientName ??= source.Client?.Name;
            }
            target.Items.Add(item);
        }

        foreach (var payment in source.Payments.ToList())
        {
            payment.OrderId = target.Id;
            target.Payments.Add(payment);
        }

        foreach (var report in source.PaymentReports.ToList())
        {
            report.OrderId = target.Id;
            target.PaymentReports.Add(report);
        }

        // Si el pedido origen tenía campanita y el destino no, la trasladamos; si ambos tenían, borramos la del origen cancelado.
        var sourceReminder = await _db.OrderReminders.FirstOrDefaultAsync(r => r.OrderId == source.Id);
        if (sourceReminder != null)
        {
            var targetHasReminder = await _db.OrderReminders.AnyAsync(r => r.OrderId == target.Id);
            if (!targetHasReminder)
            {
                sourceReminder.OrderId = target.Id;
            }
            else
            {
                _db.OrderReminders.Remove(sourceReminder);
            }
        }

#pragma warning disable CS0618 // AdvancePayment es legacy pero aún puede traer saldo real en pedidos viejos
        if (source.AdvancePayment > 0)
        {
            paymentsMoved += source.AdvancePayment;
            target.AdvancePayment += source.AdvancePayment;
            source.AdvancePayment = 0;
        }
#pragma warning restore CS0618

        target.Subtotal = target.Items.Sum(i => i.LineTotal);
        target.Total = Math.Max(0, target.Subtotal + target.ShippingCost - target.DiscountAmount);

        source.Subtotal = 0;
        source.Total = 0;
        source.Status = OrderStatus.Canceled;
        source.MergedIntoOrderId = target.Id;
        source.MergedAt = DateTime.UtcNow;

        _db.OrderMergeAudits.Add(new OrderMergeAudit
        {
            SourceOrderId = source.Id,
            SourceClientId = sourceOriginalClientId,
            SourceClientName = sourceOriginalClientName,
            TargetOrderId = target.Id,
            TargetClientId = target.ClientId,
            TargetClientName = targetOriginalClientName,
            ItemsMoved = itemsMoved,
            AmountMoved = amountMoved,
            PaymentsMoved = paymentsMoved,
        });

        string? savedAlias = null;
        if (shouldMergeClients && source.Client != null && target.Client != null)
        {
            savedAlias = await MergeClientRecordsInsideOrderMergeAsync(
                source.Client,
                target.Client,
                useSourceClientName);
        }

        await _db.SaveChangesAsync();

        return OrderMergeResult.Ok(target, itemsMoved, shouldMergeClients, savedAlias);
    }

    /// <summary>
    /// Fusiona la ficha de clienta de origen dentro de la clienta destino cuando ambos pedidos
    /// pertenecen a la misma persona (ej. cambió de nombre en Facebook). Usa entidades rastreadas
    /// de EF para funcionar de forma idéntica en PostgreSQL y en pruebas InMemory.
    /// </summary>
    private async Task<string?> MergeClientRecordsInsideOrderMergeAsync(
        Client sourceClient,
        Client targetClient,
        bool useSourceClientName)
    {
        var sourceId = sourceClient.Id;
        var targetId = targetClient.Id;
        var sourceName = sourceClient.Name.Trim();
        var targetName = targetClient.Name.Trim();
        var sourceNormalizedName = TextNormalizer.NormalizeName(sourceName);
        var targetNormalizedName = TextNormalizer.NormalizeName(targetName);

        var preservedFields = ClientDataPolicy.PreserveMissingData(targetClient, sourceClient);

        // 1. Reasignar TODOS los pedidos del source (incluido el cascarón recién cancelado) al target
        var sourceOrders = await _db.Orders.Where(o => o.ClientId == sourceId).ToListAsync();
        foreach (var ord in sourceOrders)
        {
            ord.ClientId = targetId;
        }

        // 2. Reasignar transacciones de puntos y sumar saldos
        var loyaltyTx = await _db.LoyaltyTransactions.Where(t => t.ClientId == sourceId).ToListAsync();
        foreach (var tx in loyaltyTx)
        {
            tx.ClientId = targetId;
        }
        targetClient.CurrentPoints += sourceClient.CurrentPoints;
        targetClient.LifetimePoints += sourceClient.LifetimePoints;

        // 3. Reasignar notificaciones y suscripciones push
        var notifications = await _db.Notifications.Where(n => n.ClientId == sourceId).ToListAsync();
        foreach (var n in notifications)
        {
            n.ClientId = targetId;
        }

        var pushSubs = await _db.PushSubscriptions.Where(p => p.ClientId == sourceId).ToListAsync();
        foreach (var sub in pushSubs)
        {
            sub.ClientId = targetId;
        }

        // 4. Reasignar participaciones y entradas de sorteos (evitando duplicar índice único RaffleId+ClientId)
        var targetRaffleIds = (await _db.RaffleParticipants
            .Where(p => p.ClientId == targetId)
            .Select(p => p.RaffleId)
            .ToListAsync()).ToHashSet();

        var sourceRaffleParticipants = await _db.RaffleParticipants
            .Where(p => p.ClientId == sourceId)
            .ToListAsync();
        foreach (var rp in sourceRaffleParticipants)
        {
            if (targetRaffleIds.Contains(rp.RaffleId))
            {
                _db.RaffleParticipants.Remove(rp);
            }
            else
            {
                rp.ClientId = targetId;
                targetRaffleIds.Add(rp.RaffleId);
            }
        }

        var sourceRaffleEntries = await _db.RaffleEntries.Where(e => e.ClientId == sourceId).ToListAsync();
        foreach (var entry in sourceRaffleEntries)
        {
            entry.ClientId = targetId;
        }

        var sourceRaffleDraws = await _db.RaffleDraws.Where(d => d.WinnerId == sourceId).ToListAsync();
        foreach (var draw in sourceRaffleDraws)
        {
            draw.WinnerId = targetId;
        }

        var wonRaffles = await _db.Raffles.Where(r => r.WinnerId == sourceId).ToListAsync();
        foreach (var raffle in wonRaffles)
        {
            raffle.WinnerId = targetId;
        }

        // 5. Reasignar auditorías de claim de cuenta (respetando índice único AccountId+ClientId)
        var sourceClaims = await _db.ClientClaimAudits.Where(c => c.ClientId == sourceId).ToListAsync();
        if (sourceClaims.Count > 0)
        {
            var targetClaimAccounts = (await _db.ClientClaimAudits
                .Where(c => c.ClientId == targetId)
                .Select(c => c.AccountId)
                .ToListAsync()).ToHashSet();

            foreach (var claim in sourceClaims)
            {
                if (targetClaimAccounts.Contains(claim.AccountId))
                {
                    _db.ClientClaimAudits.Remove(claim);
                }
                else
                {
                    claim.ClientId = targetId;
                    targetClaimAccounts.Add(claim.AccountId);
                }
            }
        }

        // 6. Reasignar participantes de tanda (CustomerId) si aplica
        var sourceTandaParticipants = await _db.TandaParticipants.Where(tp => tp.CustomerId == sourceId).ToListAsync();
        foreach (var tp in sourceTandaParticipants)
        {
            tp.CustomerId = targetId;
        }

        // 7. Mover aliases existentes del source al target
        var aliasesMoved = sourceClient.Aliases.Count;
        var targetAliases = new HashSet<string>(targetClient.Aliases.Select(a => a.NormalizedAlias));
        foreach (var alias in sourceClient.Aliases.ToList())
        {
            if (!targetAliases.Contains(alias.NormalizedAlias))
            {
                alias.ClientId = targetId;
                targetAliases.Add(alias.NormalizedAlias);
            }
            else
            {
                _db.ClientAliases.Remove(alias);
            }
        }

        // 8. Elegir nombre principal y guardar el otro como alias para reconocimiento futuro
        string? aliasToAdd;
        string normalizedAliasToAdd;
        if (useSourceClientName && !string.IsNullOrWhiteSpace(sourceName) && sourceNormalizedName != targetNormalizedName)
        {
            // Liberar el nombre único en el registro que se va a borrar antes de asignarlo al destino.
            var tempName = $"__merged_{sourceClient.Id}_{Guid.NewGuid():N}";
            sourceClient.Name = tempName.Length <= 64 ? tempName : tempName[..64];
            targetClient.Name = sourceName;
            targetClient.NormalizedName = sourceNormalizedName;

            // Si el nuevo nombre principal ya existía como alias del destino, quitar ese alias redundante.
            var redundant = targetClient.Aliases.FirstOrDefault(a => a.NormalizedAlias == sourceNormalizedName);
            if (redundant != null)
            {
                _db.ClientAliases.Remove(redundant);
                targetAliases.Remove(sourceNormalizedName);
            }

            aliasToAdd = targetName;
            normalizedAliasToAdd = targetNormalizedName;
        }
        else
        {
            aliasToAdd = sourceName;
            normalizedAliasToAdd = sourceNormalizedName;
        }

        string? savedAlias = null;
        if (!string.IsNullOrWhiteSpace(aliasToAdd)
            && !string.IsNullOrWhiteSpace(normalizedAliasToAdd)
            && normalizedAliasToAdd != targetClient.NormalizedName
            && !targetAliases.Contains(normalizedAliasToAdd))
        {
            var globalCollision = await _db.ClientAliases.AnyAsync(a => a.NormalizedAlias == normalizedAliasToAdd);
            if (!globalCollision)
            {
                _db.ClientAliases.Add(new ClientAlias
                {
                    BusinessId = targetClient.BusinessId,
                    ClientId = targetId,
                    Alias = aliasToAdd,
                    NormalizedAlias = normalizedAliasToAdd,
                    CreatedAt = DateTime.UtcNow,
                    Source = ClientAliasSource.Merge,
                    TimesSeen = 1,
                });
                savedAlias = aliasToAdd;
            }
        }

        // 9. Eliminar la ficha duplicada y registrar ClientMergeAudit
        _db.Clients.Remove(sourceClient);

        var reasonParts = new List<string> { "Fusión de pedidos (misma persona / cambio de nombre)" };
        if (preservedFields.Count > 0)
        {
            reasonParts.Add($"datos preservados: {string.Join(", ", preservedFields)}");
        }
        if (savedAlias != null)
        {
            reasonParts.Add($"alias guardado: {savedAlias}");
        }

        _db.ClientMergeAudits.Add(new ClientMergeAudit
        {
            BusinessId = targetClient.BusinessId,
            SourceClientId = sourceId,
            SourceName = sourceName,
            TargetClientId = targetId,
            TargetName = targetClient.Name,
            Mode = ClientMergeMode.Manual,
            Reason = string.Join("; ", reasonParts),
            Confidence = 1.0,
            OrdersMoved = sourceOrders.Count,
            AliasesMoved = aliasesMoved + (savedAlias != null ? 1 : 0),
            MergedAt = DateTime.UtcNow,
        });

        return savedAlias;
    }

    /// <summary>
    /// Devuelve la fecha (sin hora) del PRÓXIMO domingo en hora local de México a
    /// partir de la fecha/hora UTC dada. Si la fecha de creación ya es domingo,
    /// cuenta como pasado y devuelve el domingo siguiente (la entrega nunca es "hoy").
    /// </summary>
    private static DateTime NextSunday(DateTime createdAtUtc)
    {
        var mexicoZone = BackendExtensions.GetMexicoZone();
        if (createdAtUtc.Kind == DateTimeKind.Unspecified)
        {
            createdAtUtc = DateTime.SpecifyKind(createdAtUtc, DateTimeKind.Utc);
        }
        var localCreated = TimeZoneInfo.ConvertTimeFromUtc(createdAtUtc, mexicoZone).Date;

        // DayOfWeek.Sunday = 0. Si hoy es domingo, (7-0)%7 = 0 → se fuerza a 7 para
        // caer en el domingo siguiente.
        int daysUntilSunday = (7 - (int)localCreated.DayOfWeek) % 7;
        if (daysUntilSunday == 0) daysUntilSunday = 7;
        return localCreated.AddDays(daysUntilSunday);
    }
}
