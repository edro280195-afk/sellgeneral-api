using System.ComponentModel.DataAnnotations;

namespace EntregasApi.DTOs;

public class CreateTandaDto
{
    [Required]
    public Guid ProductId { get; set; }

    [Required, MaxLength(255)]
    public string Name { get; set; } = string.Empty;

    [Required]
    public int TotalWeeks { get; set; }

    [Required]
    public decimal WeeklyAmount { get; set; }

    public decimal PenaltyAmount { get; set; } = 0;

    [Required]
    public DateTime StartDate { get; set; }

    [Required, MinLength(1)]
    public List<CreateTandaParticipantDto> Participants { get; set; } = new();
}

public class CreateTandaParticipantDto
{
    public int CustomerId { get; set; }
    public string? CustomerName { get; set; }

    [Required]
    public int AssignedTurn { get; set; }

    public string? Variant { get; set; }

    public decimal? WeeklyAmount { get; set; }
}

public class AddParticipantDto
{
    [Required]
    public Guid TandaId { get; set; }

    public int CustomerId { get; set; }
    public string? CustomerName { get; set; }

    [Required]
    public int AssignedTurn { get; set; }

    public string? Variant { get; set; }

    public decimal? WeeklyAmount { get; set; }
}

public class RegisterPaymentDto
{
    [Required]
    public Guid ParticipantId { get; set; }

    [Required]
    public int WeekNumber { get; set; }

    [Required]
    public decimal AmountPaid { get; set; }

    public decimal PenaltyPaid { get; set; } = 0;

    public DateTime? PaymentDate { get; set; }

    public bool IsVerified { get; set; } = true;

    public string? Notes { get; set; }
}

public class UpdateTandaPaymentDto
{
    [Required]
    public int WeekNumber { get; set; }

    [Range(0.01, double.MaxValue)]
    public decimal AmountPaid { get; set; }

    [Range(0, double.MaxValue)]
    public decimal PenaltyPaid { get; set; }

    [Required]
    public DateTime PaymentDate { get; set; }

    public bool IsVerified { get; set; }

    public string? Notes { get; set; }
}

public class CreateTandaProductDto
{
    [Required, MaxLength(255)]
    public string Name { get; set; } = string.Empty;

    public decimal BasePrice { get; set; } = 0;

    public decimal? CashPrice { get; set; }
}

public class UpdateTandaProductPriceDto
{
    public decimal? BasePrice { get; set; }
    public decimal? CashPrice { get; set; }
}

public class TandaViewDto
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string ProductName { get; set; } = string.Empty;
    public int TotalWeeks { get; set; }
    public decimal WeeklyAmount { get; set; }
    public DateTime StartDate { get; set; }
    public int CurrentWeek { get; set; }
    public string? MercadoPagoPublicKey { get; set; }
    public List<PublicPayoutAccountDto> PaymentAccounts { get; set; } = new();
    public List<TandaParticipantViewDto> Participants { get; set; } = new();
}

public class TandaParticipantViewDto
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public int AssignedTurn { get; set; }
    public bool HasPaidCurrentWeek { get; set; }
    public List<int> PaidWeeks { get; set; } = new();
    public bool IsWinnerThisWeek { get; set; }
    public bool IsDelivered { get; set; }
    public string? Variant { get; set; }
    public decimal? WeeklyAmount { get; set; }
}

public class UpdateTandaDto
{
    [Required, MaxLength(255)]
    public string Name { get; set; } = string.Empty;

    [Required]
    public int TotalWeeks { get; set; }

    [Required]
    public decimal WeeklyAmount { get; set; }

    public decimal PenaltyAmount { get; set; }

    [Required]
    public DateTime StartDate { get; set; }

    public string? Status { get; set; }
}

// ── DTOs de Respuesta (Admin) ──
public class TandaDto
{
    public Guid Id { get; set; }
    public Guid ProductId { get; set; }
    public string Name { get; set; } = string.Empty;
    public int TotalWeeks { get; set; }
    public decimal WeeklyAmount { get; set; }
    public decimal PenaltyAmount { get; set; }
    public DateTime StartDate { get; set; }
    public int CurrentWeek { get; set; }
    public string Status { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
    public string? AccessToken { get; set; }
    public string? PublicLink { get; set; }
    public TandaProductDto? Product { get; set; }
    public List<TandaParticipantDto>? Participants { get; set; }
}

public class TandaParticipantDto
{
    public Guid Id { get; set; }
    public Guid TandaId { get; set; }
    public int CustomerId { get; set; }
    public string? CustomerName { get; set; }
    public int AssignedTurn { get; set; }
    public decimal? WeeklyAmount { get; set; }
    public bool IsDelivered { get; set; }
    public DateTime? DeliveryDate { get; set; }
    public string Status { get; set; } = string.Empty;
    public string? Variant { get; set; }
    public List<TandaPaymentDto>? Payments { get; set; }
}

public class TandaPaymentDto
{
    public Guid Id { get; set; }
    public Guid ParticipantId { get; set; }
    public int WeekNumber { get; set; }
    public decimal AmountPaid { get; set; }
    public decimal PenaltyPaid { get; set; }
    public DateTime PaymentDate { get; set; }
    public bool IsVerified { get; set; }
    public string? Notes { get; set; }
}


public class TandaProductDto
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public decimal BasePrice { get; set; }
    public decimal? CashPrice { get; set; }
    public bool IsActive { get; set; }
    public DateTime CreatedAt { get; set; }
}

public class UpdateTurnDto
{
    public int NewTurn { get; set; }
}

public class UpdateParticipantVariantDto
{
    public string? Variant { get; set; }
}

public class ReorderParticipantsDto
{
    public List<Guid> ParticipantIds { get; set; } = new();
}

public class TandaWhatsAppReminderDto
{
    public Guid ParticipantId { get; set; }
    public string CustomerName { get; set; } = string.Empty;
    public string Phone { get; set; } = string.Empty;
    public int WeekNumber { get; set; }
    public decimal WeeklyAmount { get; set; }
    public int TurnNumber { get; set; }
    public bool HasPaidWeek { get; set; }
    public bool IsWinnerThisWeek { get; set; }
    public string MessageText { get; set; } = string.Empty;
    public string WhatsAppUrl { get; set; } = string.Empty;
}


