using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace EntregasApi.Models;

public enum PaymentReportStatus
{
    Pending,
    Confirmed,
    Rejected
}

/// <summary>
/// Aviso de pago reportado por la clienta desde el enlace de su pedido (Transferencia, Depósito u OXXO).
/// No descuenta el saldo del pedido hasta que la vendedora revise sus cuentas y lo confirme de recibido.
/// </summary>
[Table("OrderPaymentReports")]
public class OrderPaymentReport : ITenantOwned
{
    [Key]
    public int Id { get; set; }

    /// <summary>Negocio (tenant) dueño de este aviso.</summary>
    public int BusinessId { get; set; }

    public int OrderId { get; set; }
    [ForeignKey(nameof(OrderId))]
    public Order Order { get; set; } = null!;

    [Column(TypeName = "decimal(10,2)")]
    public decimal Amount { get; set; }

    [Required, MaxLength(50)]
    public string Method { get; set; } = "Transferencia";

    [MaxLength(120)]
    public string? Reference { get; set; }

    [MaxLength(500)]
    public string? Notes { get; set; }

    [MaxLength(1000)]
    public string? ProofImageUrl { get; set; }

    public PaymentReportStatus Status { get; set; } = PaymentReportStatus.Pending;

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? ReviewedAt { get; set; }

    [MaxLength(150)]
    public string? ReviewedBy { get; set; }

    [MaxLength(500)]
    public string? RejectionReason { get; set; }

    /// <summary>Id del OrderPayment creado cuando la vendedora confirma de recibido.</summary>
    public int? ConfirmedPaymentId { get; set; }
}
