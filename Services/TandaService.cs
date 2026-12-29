using EntregasApi.Data;
using EntregasApi.DTOs;
using EntregasApi.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.EntityFrameworkCore;

namespace EntregasApi.Services;

public class TandaService : ITandaService
{
    private readonly AppDbContext _db;
    private readonly ICurrentBusiness? _currentBusiness;
    private readonly IConfiguration? _configuration;

    public TandaService(
        AppDbContext db,
        ICurrentBusiness? currentBusiness = null,
        IConfiguration? configuration = null)
    {
        _db = db;
        _currentBusiness = currentBusiness;
        _configuration = configuration;
    }

    private string FrontendUrl => PublicLinkUrlResolver.ResolveTenantBaseUrl(_currentBusiness?.Current, _configuration);

    public async Task<TandaDto> CreateTandaAsync(CreateTandaDto dto)
    {
        var product = await _db.TandaProducts.FirstOrDefaultAsync(p => p.Id == dto.ProductId && p.IsActive);
        if (product == null)
            throw new Exception("El producto especificado no existe o no está activo.");

        TandaTurnPlanner.ValidateCompleteAssignments(
            dto.TotalWeeks,
            dto.Participants.Select(p => p.AssignedTurn).ToList());

        var clientIds = dto.Participants
            .Select(p => p.CustomerId)
            .Distinct()
            .ToList();
        var clients = await _db.Clients
            .Where(c => clientIds.Contains(c.Id))
            .ToDictionaryAsync(c => c.Id);

        if (clientIds.Any(id => !clients.ContainsKey(id)))
            throw new InvalidOperationException("Una o más clientas seleccionadas ya no existen.");

        var strategy = _db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await _db.Database.BeginTransactionAsync();
        var tanda = new Tanda
        {
            Id = Guid.NewGuid(),
            ProductId = dto.ProductId,
            Product = product,
            Name = dto.Name,
            TotalWeeks = dto.TotalWeeks,
            WeeklyAmount = dto.WeeklyAmount,
            PenaltyAmount = dto.PenaltyAmount,
            StartDate = dto.StartDate,
            Status = "Active",
            AccessToken = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N")
        };

        foreach (var assignment in dto.Participants.OrderBy(p => p.AssignedTurn))
        {
            tanda.Participants.Add(new TandaParticipant
            {
                Id = Guid.NewGuid(),
                TandaId = tanda.Id,
                CustomerId = assignment.CustomerId,
                Client = clients[assignment.CustomerId],
                AssignedTurn = assignment.AssignedTurn,
                Status = "Active",
                Variant = string.IsNullOrWhiteSpace(assignment.Variant)
                    ? null
                    : assignment.Variant.Trim(),
                WeeklyAmount = assignment.WeeklyAmount
            });
        }

        _db.Tandas.Add(tanda);
        await _db.SaveChangesAsync();
        await transaction.CommitAsync();

        return MapToTandaDto(tanda);
        });
    }

    public async Task<TandaParticipantDto> AddParticipantAsync(AddParticipantDto dto)
    {
        var tanda = await _db.Tandas.FindAsync(dto.TandaId);
        if (tanda == null)
            throw new Exception("La tanda especificada no existe.");

        if (dto.AssignedTurn < 1 || dto.AssignedTurn > tanda.TotalWeeks)
            throw new Exception("El turno asignado está fuera de los límites de las semanas de la tanda.");

        var isTurnOccupied = await _db.TandaParticipants
            .AnyAsync(p => p.TandaId == dto.TandaId && p.AssignedTurn == dto.AssignedTurn);

        if (isTurnOccupied)
            throw new Exception($"El turno {dto.AssignedTurn} ya está ocupado en esta tanda.");

        int targetCustomerId = dto.CustomerId;
        if (targetCustomerId <= 0 && !string.IsNullOrWhiteSpace(dto.CustomerName))
        {
            var nameTrim = dto.CustomerName.Trim();
            var normName = TextNormalizer.NormalizeName(nameTrim);


            var client = await _db.Clients.FirstOrDefaultAsync(c => c.NormalizedName == normName);

            if (client == null)
            {
                client = new Client
                {
                    Name = nameTrim,
                    NormalizedName = normName,
                    Type = "Nueva",
                    CreatedAt = DateTime.UtcNow
                };
                _db.Clients.Add(client);
                await _db.SaveChangesAsync();
            }
            targetCustomerId = client.Id;
        }

        if (targetCustomerId <= 0)
            throw new Exception("Debes seleccionar una clienta válida o ingresar su nombre.");

        var participant = new TandaParticipant
        {
            TandaId = dto.TandaId,
            CustomerId = targetCustomerId,
            AssignedTurn = dto.AssignedTurn,
            Status = "Active",
            Variant = dto.Variant,
            WeeklyAmount = dto.WeeklyAmount
        };

        _db.TandaParticipants.Add(participant);
        await _db.SaveChangesAsync();

        return MapToParticipantDto(participant);
    }


    public async Task<TandaPaymentDto> RegisterPaymentAsync(RegisterPaymentDto dto)
    {
        // Eliminada la restricción de día de la semana para pagos (a petición de la administradora)

        if (dto.AmountPaid <= 0)
            throw new Exception("El monto abonado debe ser mayor a cero.");

        if (dto.PenaltyPaid < 0)
            throw new Exception("La penalización no puede ser negativa.");

        var participant = await _db.TandaParticipants
            .Include(existing => existing.Tanda)
            .FirstOrDefaultAsync(existing => existing.Id == dto.ParticipantId);
        if (participant == null)
            throw new Exception("Participante no encontrado.");

        if (participant.Tanda == null)
            throw new Exception("La tanda de este pago ya no existe.");

        if (dto.WeekNumber < 1 || dto.WeekNumber > participant.Tanda.TotalWeeks)
            throw new Exception($"La semana debe estar entre 1 y {participant.Tanda.TotalWeeks}.");

        // Sin este chequeo, un doble-tap en "Registrar pago" (plausible con
        // los cold-starts de Render de hasta 60s) crea dos TandaPayment
        // para la misma semana: no hay índice único en la tabla, y
        // `collectedAmount` los suma ambos sin dedup, inflando el total
        // cobrado sin forma de corregirlo desde la app (borrar quita solo
        // uno). El guard real de doble-tap vive en el front (`_run` en
        // seller_tandas_command_screen.dart); esto es el respaldo del lado
        // servidor.
        var alreadyPaid = await _db.TandaPayments.AnyAsync(p =>
            p.ParticipantId == dto.ParticipantId && p.WeekNumber == dto.WeekNumber);
        if (alreadyPaid)
            throw new Exception($"Ya hay un pago registrado para la semana {dto.WeekNumber} de esta participante.");

        var payment = new TandaPayment
        {
            ParticipantId = dto.ParticipantId,
            WeekNumber = dto.WeekNumber,
            AmountPaid = dto.AmountPaid,
            PenaltyPaid = dto.PenaltyPaid,
            PaymentDate = NormalizePaymentDate(dto.PaymentDate),
            IsVerified = dto.IsVerified,
            Notes = NormalizePaymentNotes(dto.Notes)
        };

        _db.TandaPayments.Add(payment);
        await _db.SaveChangesAsync();

        return MapToPaymentDto(payment);
    }

    public async Task<TandaPaymentDto> UpdatePaymentAsync(Guid paymentId, UpdateTandaPaymentDto dto)
    {
        if (dto.AmountPaid <= 0)
            throw new Exception("El monto abonado debe ser mayor a cero.");

        if (dto.PenaltyPaid < 0)
            throw new Exception("La penalización no puede ser negativa.");

        if (dto.PaymentDate == default)
            throw new Exception("La fecha del pago no es válida.");

        var payment = await _db.TandaPayments
            .Include(existing => existing.Participant)
                .ThenInclude(participant => participant!.Tanda)
            .FirstOrDefaultAsync(existing => existing.Id == paymentId);

        if (payment?.Participant == null)
            throw new Exception("El registro de pago no existe.");

        var tanda = payment.Participant.Tanda;
        if (tanda == null)
            throw new Exception("La tanda de este pago ya no existe.");

        if (dto.WeekNumber < 1 || dto.WeekNumber > tanda.TotalWeeks)
            throw new Exception($"La semana debe estar entre 1 y {tanda.TotalWeeks}.");

        var duplicate = await _db.TandaPayments.AnyAsync(existing =>
            existing.Id != paymentId &&
            existing.ParticipantId == payment.ParticipantId &&
            existing.WeekNumber == dto.WeekNumber);

        if (duplicate)
            throw new Exception($"Ya existe otro pago para la semana {dto.WeekNumber}.");

        payment.WeekNumber = dto.WeekNumber;
        payment.AmountPaid = dto.AmountPaid;
        payment.PenaltyPaid = dto.PenaltyPaid;
        payment.PaymentDate = NormalizePaymentDate(dto.PaymentDate);
        payment.IsVerified = dto.IsVerified;
        payment.Notes = NormalizePaymentNotes(dto.Notes);

        await _db.SaveChangesAsync();

        return MapToPaymentDto(payment);
    }

    public async Task<TandaParticipantDto?> GetSundayDeliveryAsync(Guid tandaId)
    {
        var tanda = await _db.Tandas.FindAsync(tandaId);
        if (tanda == null)
            throw new Exception("La tanda especificada no existe.");

        int currentWeek = TandaWeekCalculator.CalculateCurrentWeek(tanda.StartDate);

        if (currentWeek < 1 || currentWeek > tanda.TotalWeeks)
            return null;

        var participant = await _db.TandaParticipants
            .Include(p => p.Client)
            .FirstOrDefaultAsync(p => p.TandaId == tandaId && p.AssignedTurn == currentWeek);

        return participant != null ? MapToParticipantDto(participant) : null;
    }

    public async Task UpdateParticipantTurnAsync(Guid participantId, int newTurn)
    {
        var participant = await _db.TandaParticipants.FindAsync(participantId);
        if (participant == null) throw new Exception("Participante no encontrado");

        var tanda = await _db.Tandas.FindAsync(participant.TandaId);
        if (tanda == null) throw new Exception("Tanda no encontrada");

        if (newTurn < 1 || newTurn > tanda.TotalWeeks)
            throw new Exception($"El turno {newTurn} está fuera de los límites (1-{tanda.TotalWeeks})");

        // Validar si el turno ya está ocupado
        var existing = await _db.TandaParticipants
            .FirstOrDefaultAsync(p => p.TandaId == participant.TandaId && p.AssignedTurn == newTurn && p.Id != participantId);

        if (existing != null)
            throw new Exception($"El turno {newTurn} ya está ocupado por {existing.CustomerName ?? "otra persona"}");

        participant.AssignedTurn = newTurn;
        await _db.SaveChangesAsync();
    }

    public async Task UpdateParticipantVariantAsync(Guid participantId, string? variant)
    {
        var participant = await _db.TandaParticipants.FindAsync(participantId);
        if (participant == null) throw new Exception("Participante no encontrado");

        participant.Variant = variant;
        await _db.SaveChangesAsync();
    }

    public async Task ConfirmParticipantDeliveryAsync(Guid participantId)
    {
        var participant = await _db.TandaParticipants.FindAsync(participantId);
        if (participant == null) throw new Exception("Participante no encontrado");

        participant.IsDelivered = true;
        participant.DeliveryDate = DateTime.UtcNow;
        await _db.SaveChangesAsync();
    }

    public async Task RemoveParticipantAsync(Guid participantId)
    {
        var participant = await _db.TandaParticipants
            .Include(p => p.Payments)
            .FirstOrDefaultAsync(p => p.Id == participantId);

        if (participant == null) throw new Exception("Participante no encontrado");

        // Eliminar pagos asociados para mantener integridad
        if (participant.Payments.Any())
        {
            _db.TandaPayments.RemoveRange(participant.Payments);
        }

        _db.TandaParticipants.Remove(participant);
        await _db.SaveChangesAsync();
    }

    public async Task ProcessPenaltiesAsync(Guid tandaId)
    {
        var tanda = await _db.Tandas
            .Include(t => t.Participants)
                .ThenInclude(p => p.Payments)
            .FirstOrDefaultAsync(t => t.Id == tandaId);

        if (tanda == null) throw new Exception("La tanda especificada no existe.");

        int currentWeek = TandaWeekCalculator.CalculateCurrentWeek(tanda.StartDate);

        foreach (var participant in tanda.Participants.Where(p => p.Status == "Active"))
        {
            var expectedAmount = participant.WeeklyAmount ?? tanda.WeeklyAmount;
            var verifiedAmount = participant.Payments
                .Where(payment => payment.WeekNumber == currentWeek && payment.IsVerified)
                .Sum(payment => payment.AmountPaid);
            bool hasPaidCurrentWeek = verifiedAmount >= expectedAmount;
            
            if (!hasPaidCurrentWeek)
            {
                participant.Status = "Delinquent";
            }
        }

        await _db.SaveChangesAsync();
    }

    public async Task<List<TandaProductDto>> GetProductsAsync()
    {
        var products = await _db.TandaProducts
            .Where(p => p.IsActive)
            .OrderBy(p => p.Name)
            .ToListAsync();
            
        return products.Select(MapToProductDto).ToList();
    }

    public async Task<TandaProductDto> CreateProductAsync(string name, decimal basePrice, decimal? cashPrice = null)
    {
        var product = new TandaProduct
        {
            Id = Guid.NewGuid(),
            Name = name,
            BasePrice = basePrice,
            CashPrice = cashPrice,
            IsActive = true,
            CreatedAt = DateTime.UtcNow
        };

        _db.TandaProducts.Add(product);
        await _db.SaveChangesAsync();

        return MapToProductDto(product);
    }

    public async Task<TandaProductDto> UpdateProductPriceAsync(Guid productId, decimal? cashPrice, decimal? basePrice = null)
    {
        var product = await _db.TandaProducts.FirstOrDefaultAsync(p => p.Id == productId);
        if (product == null)
            throw new Exception("Artículo no encontrado en el catálogo de tandas.");

        if (cashPrice.HasValue && cashPrice.Value >= 0)
            product.CashPrice = cashPrice.Value;
        if (basePrice.HasValue && basePrice.Value >= 0)
            product.BasePrice = basePrice.Value;

        await _db.SaveChangesAsync();
        return MapToProductDto(product);
    }

    public async Task<List<TandaDto>> GetTandasAsync()
    {
        var tandas = await _db.Tandas
            .Include(t => t.Product)
            .OrderByDescending(t => t.CreatedAt)
            .ToListAsync();
            
        return tandas.Select(MapToTandaDto).ToList();
    }

    public async Task<TandaDto?> GetTandaByIdAsync(Guid id)
    {
        var tanda = await _db.Tandas
            .Include(t => t.Product)
            .Include(t => t.Participants)
                .ThenInclude(p => p.Client)
            .Include(t => t.Participants)
                .ThenInclude(p => p.Payments)
            .FirstOrDefaultAsync(t => t.Id == id);

        return tanda != null ? MapToTandaDto(tanda) : null;
    }

    public async Task<TandaViewDto?> GetTandaByTokenAsync(string token)
    {
        var tanda = await _db.Tandas
            .IgnoreQueryFilters()
            .Include(t => t.Product)
            .Include(t => t.Participants)
                .ThenInclude(p => p.Client)
            .Include(t => t.Participants)
                .ThenInclude(p => p.Payments)
            .FirstOrDefaultAsync(t => t.AccessToken == token);


        if (tanda == null) return null;

        int currentWeek = TandaWeekCalculator.CalculateCurrentWeek(tanda.StartDate);
        var mercadoPagoPublicKey = await _db.Businesses
            .AsNoTracking()
            .Where(b => b.Id == tanda.BusinessId &&
                        b.MercadoPagoAccessToken != null &&
                        b.MercadoPagoPublicKey != null)
            .Select(b => b.MercadoPagoPublicKey)
            .FirstOrDefaultAsync();

        var payoutAccounts = await _db.PayoutAccounts
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(account => account.BusinessId == tanda.BusinessId && account.IsActive)
            .OrderByDescending(account => account.IsDefault)
            .ThenByDescending(account => account.UpdatedAt)
            .ToListAsync();

        return new TandaViewDto
        {
            Id = tanda.Id,
            Name = tanda.Name,
            ProductName = tanda.Product?.Name ?? "Producto Tanda",
            TotalWeeks = tanda.TotalWeeks,
            WeeklyAmount = tanda.WeeklyAmount,
            StartDate = tanda.StartDate,
            CurrentWeek = currentWeek,
            MercadoPagoPublicKey = mercadoPagoPublicKey,
            PaymentAccounts = payoutAccounts.Select(PublicPayoutAccountMapper.ToDto).ToList(),
            Participants = tanda.Participants.Select(p => new TandaParticipantViewDto
            {
                Id = p.Id,
                Name = AnonymizeName(p.Client?.Name ?? "Participante"),
                AssignedTurn = p.AssignedTurn,
                HasPaidCurrentWeek = p.Payments
                    .Where(pay => pay.WeekNumber == currentWeek && pay.IsVerified)
                    .Sum(pay => pay.AmountPaid) >= (p.WeeklyAmount ?? tanda.WeeklyAmount),
                PaidWeeks = p.Payments
                    .Where(pay => pay.IsVerified)
                    .GroupBy(pay => pay.WeekNumber)
                    .Where(week => week.Sum(pay => pay.AmountPaid) >= (p.WeeklyAmount ?? tanda.WeeklyAmount))
                    .Select(week => week.Key)
                    .ToList(),
                IsWinnerThisWeek = p.AssignedTurn == currentWeek,
                IsDelivered = p.IsDelivered,
                Variant = p.Variant,
                WeeklyAmount = p.WeeklyAmount
            }).OrderBy(p => p.AssignedTurn).ToList()
        };
    }

    public async Task<TandaDto> UpdateTandaAsync(Guid id, UpdateTandaDto dto)
    {
        var tanda = await _db.Tandas.FindAsync(id);
        if (tanda == null) throw new Exception("Tanda no encontrada");

        var requestedStatus = dto.Status?.Trim();
        if (!string.IsNullOrWhiteSpace(requestedStatus) &&
            requestedStatus is not ("Draft" or "Active" or "Completed" or "Cancelled"))
        {
            throw new Exception("El estado de la tanda no es válido.");
        }

        tanda.Name = dto.Name;
        tanda.TotalWeeks = dto.TotalWeeks;
        tanda.WeeklyAmount = dto.WeeklyAmount;
        tanda.PenaltyAmount = dto.PenaltyAmount;
        tanda.StartDate = dto.StartDate;
        if (!string.IsNullOrWhiteSpace(requestedStatus))
            tanda.Status = requestedStatus;

        await _db.SaveChangesAsync();
        return MapToTandaDto(tanda);
    }

    // ── Mapeos ──
    private TandaDto MapToTandaDto(Tanda t) => new TandaDto
    {
        Id = t.Id,
        ProductId = t.ProductId,
        Name = t.Name,
        TotalWeeks = t.TotalWeeks,
        WeeklyAmount = t.WeeklyAmount,
        PenaltyAmount = t.PenaltyAmount,
        StartDate = t.StartDate,
        CurrentWeek = TandaWeekCalculator.CalculateCurrentWeek(t.StartDate),
        Status = t.Status,
        CreatedAt = t.CreatedAt,
        AccessToken = t.AccessToken,
        PublicLink = BuildPublicLink(t.AccessToken),
        Product = t.Product != null ? MapToProductDto(t.Product) : null,
        Participants = t.Participants?.Select(MapToParticipantDto).ToList()
    };

    private string? BuildPublicLink(string? accessToken) =>
        string.IsNullOrWhiteSpace(accessToken)
            ? null
            : $"{FrontendUrl}/tanda-view/{Uri.EscapeDataString(accessToken)}";

    private TandaParticipantDto MapToParticipantDto(TandaParticipant p) => new TandaParticipantDto
    {
        Id = p.Id,
        TandaId = p.TandaId,
        CustomerId = p.CustomerId,
        CustomerName = p.Client?.Name ?? p.CustomerName,
        AssignedTurn = p.AssignedTurn,
        IsDelivered = p.IsDelivered,
        DeliveryDate = p.DeliveryDate,
        Status = p.Status,
        Variant = p.Variant,
        WeeklyAmount = p.WeeklyAmount,
        Payments = p.Payments?.Select(MapToPaymentDto).ToList()
    };

    private TandaPaymentDto MapToPaymentDto(TandaPayment pay) => new TandaPaymentDto
    {
        Id = pay.Id,
        ParticipantId = pay.ParticipantId,
        WeekNumber = pay.WeekNumber,
        AmountPaid = pay.AmountPaid,
        PenaltyPaid = pay.PenaltyPaid,
        PaymentDate = pay.PaymentDate,
        IsVerified = pay.IsVerified,
        Notes = pay.Notes
    };

    private TandaProductDto MapToProductDto(TandaProduct pr) => new TandaProductDto
    {
        Id = pr.Id,
        Name = pr.Name,
        BasePrice = pr.BasePrice,
        CashPrice = pr.CashPrice,
        IsActive = pr.IsActive,
        CreatedAt = pr.CreatedAt
    };

    private static DateTime NormalizePaymentDate(DateTime? paymentDate)
    {
        if (!paymentDate.HasValue)
            return DateTime.UtcNow;

        return paymentDate.Value.Kind switch
        {
            DateTimeKind.Utc => paymentDate.Value,
            DateTimeKind.Local => paymentDate.Value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(paymentDate.Value, DateTimeKind.Utc)
        };
    }

    private static string? NormalizePaymentNotes(string? notes)
    {
        return string.IsNullOrWhiteSpace(notes) ? null : notes.Trim();
    }

    private string AnonymizeName(string fullName)
    {
        var parts = fullName.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return "Participante";
        if (parts.Length == 1) return parts[0];
        
        string firstName = parts[0];
        string lastInitial = parts[1].Substring(0, 1).ToUpper() + ".";
        return $"{firstName} {lastInitial}";
    }

    public async Task DeletePaymentAsync(Guid paymentId)
    {
        var payment = await _db.TandaPayments.FindAsync(paymentId);
        if (payment == null) throw new Exception("El registro de pago no existe.");

        _db.TandaPayments.Remove(payment);
        await _db.SaveChangesAsync();
    }

    public async Task ReorderParticipantsAsync(Guid tandaId, List<Guid> participantIdsInOrder)
    {
        var participants = await _db.TandaParticipants
            .Where(p => p.TandaId == tandaId)
            .ToListAsync();

        TandaTurnPlanner.ValidateExactOrder(
            participants.Select(p => p.Id).ToList(),
            participantIdsInOrder);

        var strategy = _db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await _db.Database.BeginTransactionAsync();
        foreach (var p in participants)
        {
            p.AssignedTurn += 1000;
        }
        await _db.SaveChangesAsync();

        // Ahora asignamos el orden final solicitado
        for (int i = 0; i < participantIdsInOrder.Count; i++)
        {
            var pId = participantIdsInOrder[i];
            var participant = participants.FirstOrDefault(p => p.Id == pId);
            if (participant != null)
            {
                participant.AssignedTurn = i + 1;
            }
        }

        await _db.SaveChangesAsync();
        await transaction.CommitAsync();
        });
    }

    public async Task<TandaWhatsAppReminderDto> GetWhatsAppReminderAsync(Guid participantId, int? weekNumber = null)
    {
        var participant = await _db.TandaParticipants
            .Include(p => p.Client)
            .Include(p => p.Payments)
            .Include(p => p.Tanda)
                .ThenInclude(t => t!.Product)
            .FirstOrDefaultAsync(p => p.Id == participantId);

        if (participant == null || participant.Tanda == null)
            throw new Exception("Participante o tanda no encontrada.");

        var tanda = participant.Tanda;
        int targetWeek = weekNumber ?? TandaWeekCalculator.CalculateCurrentWeek(tanda.StartDate);
        if (targetWeek < 1) targetWeek = 1;

        decimal amount = participant.WeeklyAmount ?? tanda.WeeklyAmount;
        bool hasPaid = participant.Payments
            .Where(payment => payment.WeekNumber == targetWeek && payment.IsVerified)
            .Sum(payment => payment.AmountPaid) >= amount;
        bool isWinner = participant.AssignedTurn == targetWeek;

        string clientName = participant.Client?.Name ?? participant.CustomerName ?? "Clienta";
        string phone = participant.Client?.Phone ?? string.Empty;
        string cleanPhone = new string(phone.Where(char.IsDigit).ToArray());
        if (!cleanPhone.StartsWith("52") && cleanPhone.Length == 10)
        {
            cleanPhone = "52" + cleanPhone;
        }

        string productName = tanda.Product?.Name ?? tanda.Name;
        string variantInfo = string.IsNullOrWhiteSpace(participant.Variant) ? "" : $" (Modelo/Variante: {participant.Variant})";

        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"Hola {clientName} 💕, te escribimos de tu tienda para recordarte tu Tanda de *{productName}*{variantInfo} 🎀.");
        sb.AppendLine($"📌 *Tu número de turno:* #{participant.AssignedTurn}");
        sb.AppendLine($"🗓 *Semana en curso:* #{targetWeek} de {tanda.TotalWeeks}");
        sb.AppendLine($"💵 *Abono semanal:* ${amount:N2} MXN");

        if (hasPaid)
        {
            sb.AppendLine("✅ *Estado:* Tu abono de esta semana ya está registrado. ¡Muchas gracias por tu puntualidad!");
        }
        else
        {
            sb.AppendLine("⏳ *Estado:* Pendiente de abono.");
            sb.AppendLine("Por favor reenvíanos foto de tu comprobante de transferencia al realizar tu pago 💖.");
        }

        if (isWinner)
        {
            sb.AppendLine("🎁 *¡FELICIDADES! Esta semana te corresponde la ENTREGA de tu tanda.* Nos coordinamos para tu punto de entrega 📦✨.");
        }

        if (!string.IsNullOrWhiteSpace(tanda.AccessToken))
        {
            sb.AppendLine();
            sb.AppendLine("🔗 *Consulta tu tanda en este enlace:*");
            sb.AppendLine(BuildPublicLink(tanda.AccessToken));
        }

        string messageText = sb.ToString();

        string encodedMessage = Uri.EscapeDataString(messageText);
        string waUrl = string.IsNullOrEmpty(cleanPhone)
            ? $"https://wa.me/?text={encodedMessage}"
            : $"https://wa.me/{cleanPhone}?text={encodedMessage}";

        return new TandaWhatsAppReminderDto
        {
            ParticipantId = participant.Id,
            CustomerName = clientName,
            Phone = phone,
            WeekNumber = targetWeek,
            WeeklyAmount = amount,
            TurnNumber = participant.AssignedTurn,
            HasPaidWeek = hasPaid,
            IsWinnerThisWeek = isWinner,
            MessageText = messageText,
            WhatsAppUrl = waUrl
        };
    }

    public async Task<TandaDto> DrawTurnsAsync(Guid tandaId)
    {
        var participants = await _db.TandaParticipants
            .Where(p => p.TandaId == tandaId)
            .ToListAsync();

        if (!participants.Any())
            throw new Exception("La tanda no tiene participantes para sortear.");

        var hasStartedOperations = await _db.TandaParticipants
            .AnyAsync(p =>
                p.TandaId == tandaId &&
                (p.Payments.Any() || p.IsDelivered || p.DeliveryDate != null));

        if (hasStartedOperations)
        {
            throw new InvalidOperationException(
                "No se pueden sortear los turnos porque la tanda ya tiene pagos registrados o entregas realizadas.");
        }

        var shuffledIds = participants
            .Select(p => p.Id)
            .OrderBy(_ => Guid.NewGuid())
            .ToList();

        await ReorderParticipantsAsync(tandaId, shuffledIds);

        var updatedTanda = await GetTandaByIdAsync(tandaId);
        return updatedTanda!;
    }
}


