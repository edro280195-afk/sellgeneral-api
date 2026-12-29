using EntregasApi.DTOs;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace EntregasApi.Models;

public class Order : ITenantOwned
{
    [Key]
    public int Id { get; set; }

    /// <summary>Folio visible dentro del negocio. A diferencia de Id, reinicia por vendedora.</summary>
    public int OrderNumber { get; set; }

    /// <summary>Negocio (tenant) dueno de este pedido.</summary>
    public int BusinessId { get; set; }

    [Required]
    public int ClientId { get; set; }
    [ForeignKey(nameof(ClientId))]
    public Client Client { get; set; } = null!;

    public int? DeliveryRouteId { get; set; }
    [ForeignKey(nameof(DeliveryRouteId))]
    public DeliveryRoute? DeliveryRoute { get; set; }

    /// <summary>Bolsa logística que reúne varios pedidos sin mezclar sus cuentas.</summary>
    public int? OrderConsolidationId { get; set; }
    public OrderConsolidation? OrderConsolidation { get; set; }
    public int? ConsolidationOwnerClientId { get; set; }
    [MaxLength(200)]
    public string? ConsolidationOwnerNameSnapshot { get; set; }

    public int? SalesPeriodId { get; set; }
    [ForeignKey(nameof(SalesPeriodId))]
    public virtual SalesPeriod? SalesPeriod { get; set; }

    [Column(TypeName = "decimal(10,2)")]
    public decimal Subtotal { get; set; }

    [Column(TypeName = "decimal(10,2)")]
    public decimal ShippingCost { get; set; } = 60m;

    [Column(TypeName = "decimal(10,2)")]
    public decimal Total { get; set; }

    [Column(TypeName = "decimal(10,2)")]
    public decimal DiscountAmount { get; set; } = 0m;

    [Required, MaxLength(64)]
    public string AccessToken { get; set; } = string.Empty;

    public DateTime ExpiresAt { get; set; }
    public OrderStatus Status { get; set; } = OrderStatus.Pending;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>Marca cuándo se le envió el enlace del pedido a la clienta. Null = aún no notificada.</summary>
    public DateTime? NotifiedAt { get; set; }
    public ICollection<OrderItem> Items { get; set; } = new List<OrderItem>();

    /// <summary>
    /// Historial de intentos de entrega. Un pedido puede acumular varios (uno por
    /// cada ruta a la que se asignó); el intento fallido conserva su motivo/fotos/firma
    /// ligado a su ruta original — ver ADR reintentos-de-entrega-con-historial.
    /// </summary>
    public ICollection<Delivery> Deliveries { get; set; } = new List<Delivery>();
    public OrderType OrderType { get; set; } = OrderType.Delivery;
    public DateTime? PostponedAt { get; set; }
    public string? PostponedNote { get; set; }
    public DateTime? ScheduledDeliveryDate { get; set; }

    // ── Nuevos campos ──
    public string? Tags { get; set; }
    public string? DeliveryTime { get; set; }
    public string? PickupDate { get; set; }
    public string? DeliveryInstructions { get; set; }

    public int? TotalPackages { get; set; }
    public bool PackagesConfirmed { get; set; }
    public DateTime? PackagesReminderSentAt { get; set; }
    public bool IsOpenDate { get; set; }
    public bool DeliveredWithoutPayment { get; set; }
    [MaxLength(500)]
    public string? UnpaidDeliveryReason { get; set; }
    public DateTime? DeliveredWithoutPaymentAt { get; set; }
    public bool IsFullyPacked { get; set; }
    public bool IsFullyLoaded { get; set; }

    public string? AlternativeAddress { get; set; }

    [Obsolete("Usar Payments collection")]
    [Column(TypeName = "decimal(10,2)")]
    public decimal AdvancePayment { get; set; } = 0m;

    [Obsolete("Usar Payments collection")]
    public string? PaymentMethod { get; set; }

    public ICollection<OrderPayment> Payments { get; set; } = new List<OrderPayment>();
    public ICollection<OrderPackage> Packages { get; set; } = new List<OrderPackage>();
    public ICollection<OrderPaymentReport> PaymentReports { get; set; } = new List<OrderPaymentReport>();

    /// <summary>
    /// Cuando este pedido se fusionó DENTRO de otro (ver OrdersController.MergeOrders),
    /// apunta al pedido "vigente" que se quedó con sus artículos y pagos. El pedido queda
    /// como cascarón Cancelado — nunca se borra, para no perder trazabilidad/auditoría.
    /// </summary>
    public int? MergedIntoOrderId { get; set; }
    [ForeignKey(nameof(MergedIntoOrderId))]
    public Order? MergedIntoOrder { get; set; }
    public DateTime? MergedAt { get; set; }

    [NotMapped]
    public decimal AmountPaid => (Payments?.Sum(p => p.Amount) ?? 0m) + AdvancePayment;

    [NotMapped]
    public decimal BalanceDue => Total - AmountPaid;
}

public class OrderItem : ITenantOwned
{
    [Key]
    public int Id { get; set; }

    /// <summary>Negocio (tenant) dueno de esta partida.</summary>
    public int BusinessId { get; set; }

    [Required]
    public int OrderId { get; set; }
    [ForeignKey(nameof(OrderId))]
    public Order Order { get; set; } = null!;

    [Required, MaxLength(300)]
    public string ProductName { get; set; } = string.Empty;

    public int? ProductId { get; set; }
    [ForeignKey(nameof(ProductId))]
    public Product? Product { get; set; }

    public int Quantity { get; set; } = 1;

    [Column(TypeName = "decimal(10,2)")]
    public decimal UnitPrice { get; set; }

    [Column(TypeName = "decimal(10,2)")]
    public decimal LineTotal { get; set; }

    /// <summary>Pedido del que se movió este artículo al fusionar pedidos (null = nunca se movió de su pedido original).</summary>
    public int? OriginalOrderId { get; set; }

    /// <summary>
    /// Clienta dueña original de este artículo cuando llegó de un pedido de OTRA clienta al
    /// fusionar (ej. lo que pidió la hija se agregó al pedido de la mamá). Null = el artículo
    /// nunca cambió de clienta. Se guarda también el nombre porque la Client podría borrarse.
    /// </summary>
    public int? OriginalClientId { get; set; }
    [MaxLength(200)]
    public string? OriginalClientName { get; set; }
}

public enum OrderStatus
{
    Pending = 0,
    InRoute = 1,
    Delivered = 2,
    NotDelivered = 3,
    Canceled = 4,
    Postponed = 5,
    Confirmed = 6,
    Shipped = 7
}

public enum OrderType
{
    Delivery = 0,
    PickUp = 1,
    POS_Tienda = 2
}
