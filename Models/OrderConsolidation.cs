using System.ComponentModel.DataAnnotations;

namespace EntregasApi.Models;

/// <summary>
/// Agrupa pedidos para una sola parada de entrega sin mover artículos, pagos ni saldos.
/// </summary>
public sealed class OrderConsolidation : ITenantOwned
{
    [Key]
    public int Id { get; set; }

    public int BusinessId { get; set; }

    public int PrimaryOrderId { get; set; }

    public int PrimaryClientId { get; set; }

    [Required, MaxLength(200)]
    public string PrimaryClientNameSnapshot { get; set; } = string.Empty;

    [Required, MaxLength(500)]
    public string PrimaryAddressSnapshot { get; set; } = string.Empty;

    public double? PrimaryLatitude { get; set; }

    public double? PrimaryLongitude { get; set; }

    [MaxLength(1000)]
    public string? DeliveryInstructionsSnapshot { get; set; }

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    public ICollection<Order> Orders { get; set; } = new List<Order>();
}
