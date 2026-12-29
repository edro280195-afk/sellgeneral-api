using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace EntregasApi.Models;

/// <summary>
/// "Campanita" de un pedido: recordatorio privado de la vendedora. Sirve para clientas que
/// piden entrega a cierta hora o con alguna condición y no se quiere que se olvide.
/// Es independiente de <see cref="Order.ScheduledDeliveryDate"/> y no altera el vencimiento
/// del enlace de la clienta. Un pedido tiene a lo mucho una campanita (índice único por OrderId).
/// </summary>
[Table("OrderReminders")]
public class OrderReminder : ITenantOwned
{
    [Key]
    public int Id { get; set; }

    /// <summary>Negocio (tenant) dueño de este recordatorio.</summary>
    public int BusinessId { get; set; }

    [Required]
    public int OrderId { get; set; }

    [ForeignKey(nameof(OrderId))]
    public Order Order { get; set; } = null!;

    /// <summary>Hora que pidió la clienta (UTC).</summary>
    public DateTime TargetAt { get; set; }

    /// <summary>Minutos de anticipación con los que debe sonar el aviso (0 = a la hora exacta).</summary>
    public int LeadMinutes { get; set; }

    /// <summary>Cuándo debe sonar (UTC) = TargetAt - LeadMinutes. Se guarda para indexarlo.</summary>
    public DateTime RemindAt { get; set; }

    /// <summary>Nota libre de la vendedora (ej. "en su trabajo, otra dirección").</summary>
    [MaxLength(500)]
    public string? Note { get; set; }

    /// <summary>Cuándo se procesó el aviso. Null = aún pendiente de sonar.</summary>
    public DateTime? SentAt { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
