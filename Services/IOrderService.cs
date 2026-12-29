using EntregasApi.Models;

namespace EntregasApi.Services;

/// <summary>Resultado de <see cref="IOrderService.MergeOrdersAsync"/>. Error != null cuando Success es false.</summary>
public record OrderMergeResult(
    bool Success,
    string? Error,
    Order? MergedOrder,
    int ItemsMoved,
    bool ClientMerged = false,
    string? SavedAlias = null)
{
    public static OrderMergeResult Fail(string error) => new(false, error, null, 0);
    public static OrderMergeResult Ok(Order mergedOrder, int itemsMoved, bool clientMerged = false, string? savedAlias = null) =>
        new(true, null, mergedOrder, itemsMoved, clientMerged, savedAlias);
}

public interface IOrderService
{
    /// <summary>
    /// Recalculates and updates expiration dates for all Pending orders
    /// of the given client, based on their current Type (Nueva / Frecuente).
    /// </summary>
    Task SyncOrderExpirationsAsync(int clientId);

    /// <summary>
    /// Calculates the expiration date based on business rules.
    /// The link lives 2 days after the scheduled delivery (Tuesday 23:59 local
    /// when delivery is on Sunday).
    /// </summary>
    DateTime CalculateExpiration(string clientType, DateTime createdAt);

    /// <summary>
    /// Calculates both Expiration and Scheduled Delivery Date.
    /// If manualDate is provided: ExpiresAt = manualDate + 2 days.
    /// If not: ScheduledDeliveryDate = next Sunday (Nueva) or second Sunday
    /// (Frecuente/VIP), ExpiresAt = that Sunday + 2 days. If createdAt itself
    /// falls on a Sunday, it counts as already past and rolls to the following one.
    /// </summary>
    (DateTime ExpiresAt, DateTime ScheduledDeliveryDate) CalculateOrderDates(string clientType, DateTime createdAt, DateTime? manualDate = null);

    /// <summary>
    /// Fusiona <paramref name="sourceOrderId"/> DENTRO de <paramref name="targetOrderId"/>: mueve
    /// todos sus artículos, pagos y avisos de pago, recalcula totales del destino, y deja el pedido
    /// de origen como cascarón Cancelado (nunca se borra) apuntando a <see cref="Order.MergedIntoOrderId"/>.
    ///
    /// Soporta los 3 casos de negocio:
    /// 1. Dos pedidos de la MISMA clienta.
    /// 2. Dos pedidos de 2 clientas distintas que solo comparten pedido (mergeClients = false):
    ///    cada artículo movido conserva <see cref="OrderItem.OriginalClientName"/>.
    /// 3. Dos pedidos de 2 fichas de Client que son la MISMA persona (ej. cambió su nombre en Facebook,
    ///    mergeClients = true): además fusiona la ficha de clienta de origen dentro de la destino,
    ///    reasigna sus demás pedidos/puntos/alias/notificaciones, y guarda el otro nombre como alias
    ///    (permitiendo conservar el nombre más reciente si useSourceClientName = true).
    /// </summary>
    Task<OrderMergeResult> MergeOrdersAsync(
        int targetOrderId,
        int sourceOrderId,
        bool mergeClients = false,
        bool useSourceClientName = false);
}
