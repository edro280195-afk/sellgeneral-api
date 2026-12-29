using System.Text.RegularExpressions;
using EntregasApi.Models;

namespace EntregasApi.Services;

/// <summary>
/// Reglas puras para eliminar un pago de un pedido de forma segura (sin descuadrar cajas
/// cerradas ni borrar cobros ya aprobados en Mercado Pago).
/// </summary>
public static class OrderPaymentPolicy
{
    private static readonly Regex MercadoPagoIdPattern = new(@"MP#(\d+)", RegexOptions.Compiled);

    public static long? TryGetMercadoPagoId(string? notes)
    {
        if (string.IsNullOrWhiteSpace(notes)) return null;
        var match = MercadoPagoIdPattern.Match(notes);
        return match.Success && long.TryParse(match.Groups[1].Value, out var id) ? id : null;
    }

    public static bool ShouldRevertCardPayment(string? mercadoPagoStatus) =>
        mercadoPagoStatus is "rejected" or "cancelled" or "refunded" or "charged_back";

    public enum RemovalDecision
    {
        Allow,
        AllowButMayReturn,
        BlockCashSessionClosed,
        BlockMercadoPagoApproved
    }

    public static RemovalDecision EvaluateRemoval(SessionStatus? cashSessionStatus, string? mercadoPagoStatus)
    {
        if (cashSessionStatus == SessionStatus.Closed)
            return RemovalDecision.BlockCashSessionClosed;

        return mercadoPagoStatus switch
        {
            "approved" or "in_mediation" => RemovalDecision.BlockMercadoPagoApproved,
            "in_process" or "pending" or "authorized" => RemovalDecision.AllowButMayReturn,
            _ => RemovalDecision.Allow
        };
    }

    public static string? BlockMessage(RemovalDecision decision) => decision switch
    {
        RemovalDecision.BlockCashSessionClosed =>
            "Este pago pertenece a un corte de caja ya cerrado. Quitarlo descuadraría la caja.",
        RemovalDecision.BlockMercadoPagoApproved =>
            "Mercado Pago tiene este pago como APROBADO: el dinero sí llegó. Para quitarlo del pedido, primero reembólsalo desde Mercado Pago.",
        _ => null
    };
}
