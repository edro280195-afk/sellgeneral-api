using EntregasApi.Data;
using EntregasApi.DTOs;
using EntregasApi.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace EntregasApi.Services;

public class TandaService : ITandaService
{
    private static readonly HashSet<string> ValidTandaStatuses =
        new(StringComparer.OrdinalIgnoreCase) { "Draft", "Active", "Completed", "Cancelled" };

    private static readonly HashSet<string> ValidParticipantStatuses =
        new(StringComparer.OrdinalIgnoreCase) { "Active", "Delinquent", "Completed" };

    private readonly AppDbContext _db;
    private readonly ICurrentBusiness? _currentBusiness;
    private readonly IConfiguration? _configuration;
    private readonly ICloudinaryService? _cloudinary;
    private readonly ITandaPaymentOcrService? _paymentOcr;
    private readonly ICurrentTenant? _currentTenant;

    public TandaService(
        AppDbContext db,
        ICurrentBusiness? currentBusiness = null,
        IConfiguration? configuration = null,
        ICloudinaryService? cloudinary = null,
        ITandaPaymentOcrService? paymentOcr = null,
        ICurrentTenant? currentTenant = null)
    {
        _db = db;
        _currentBusiness = currentBusiness;
        _configuration = configuration;
        _cloudinary = cloudinary;
        _paymentOcr = paymentOcr;
        _currentTenant = currentTenant;
    }

    private string FrontendUrl => PublicLinkUrlResolver.ResolveTenantBaseUrl(_currentBusiness?.Current, _configuration);

    private async Task<T> ExecuteInTransactionAsync<T>(Func<Task<T>> action, CancellationToken cancellationToken)
    {
        if (!_db.Database.IsRelational())
            return await action();

        var strategy = _db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken);
            var result = await action();
            await transaction.CommitAsync(cancellationToken);
            return result;
        });
    }

    private async Task ExecuteInTransactionAsync(Func<Task> action, CancellationToken cancellationToken)
    {
        await ExecuteInTransactionAsync(async () =>
        {
            await action();
            return true;
        }, cancellationToken);
    }

    public async Task<TandaDto> CreateTandaAsync(
        CreateTandaDto dto,
        CancellationToken cancellationToken = default)
    {
        ValidateTandaValues(dto.Name, dto.TotalWeeks, dto.WeeklyAmount, dto.PenaltyAmount);

        var product = await _db.TandaProducts
            .FirstOrDefaultAsync(p => p.Id == dto.ProductId && p.IsActive, cancellationToken);
        if (product is null)
            throw new InvalidOperationException("El producto especificado no existe o no está activo.");

        TandaTurnPlanner.ValidateCompleteAssignments(
            dto.TotalWeeks,
            dto.Participants.Select(p => p.AssignedTurn).ToList());

        if (dto.Participants.Any(p => p.WeeklyAmount is <= 0))
            throw new InvalidOperationException("El abono personalizado debe ser mayor a cero.");

        var clientIds = dto.Participants
            .Where(p => p.CustomerId > 0)
            .Select(p => p.CustomerId)
            .Distinct()
            .ToList();
        var clients = await _db.Clients
            .Where(c => clientIds.Contains(c.Id))
            .ToDictionaryAsync(c => c.Id, cancellationToken);

        if (clientIds.Any(id => !clients.ContainsKey(id)))
            throw new InvalidOperationException("Una o más clientas seleccionadas ya no existen.");

        var itemProductIds = dto.Participants
            .SelectMany(p => p.Items ?? [])
            .Where(i => i.ProductId.HasValue)
            .Select(i => i.ProductId!.Value)
            .Distinct()
            .ToList();
        var itemProducts = itemProductIds.Count > 0
            ? await _db.TandaProducts
                .Where(p => itemProductIds.Contains(p.Id))
                .ToDictionaryAsync(p => p.Id, cancellationToken)
            : new Dictionary<Guid, TandaProduct>();

        return await ExecuteInTransactionAsync(async () =>
        {
            var tanda = new Tanda
            {
                Id = Guid.NewGuid(),
                ProductId = dto.ProductId,
                Product = product,
                Name = dto.Name.Trim(),
                TotalWeeks = dto.TotalWeeks,
                WeeklyAmount = dto.WeeklyAmount,
                PenaltyAmount = dto.PenaltyAmount,
                StartDate = dto.StartDate.Date,
                Currency = string.IsNullOrWhiteSpace(dto.Currency) ? "MXN" : dto.Currency.Trim().ToUpperInvariant(),
                ItemCost = dto.ItemCost,
                ExchangeRate = dto.ExchangeRate,
                Status = "Active",
                AccessToken = GenerateAccessToken()
            };

            foreach (var assignment in dto.Participants.OrderBy(p => p.AssignedTurn))
            {
                var client = await ResolveOrCreateClientAsync(assignment.CustomerId, assignment.CustomerName, clients, cancellationToken);

                var participant = new TandaParticipant
                {
                    Id = Guid.NewGuid(),
                    TandaId = tanda.Id,
                    PublicAccessToken = GenerateAccessToken(),
                    CustomerId = client.Id,
                    Client = client,
                    AssignedTurn = assignment.AssignedTurn,
                    Status = "Active",
                    Variant = CleanOptionalText(assignment.Variant),
                    WeeklyAmount = assignment.WeeklyAmount,
                    Currency = string.IsNullOrWhiteSpace(assignment.Currency) ? null : assignment.Currency.Trim().ToUpperInvariant(),
                    ItemCost = assignment.ItemCost,
                    ExchangeRate = assignment.ExchangeRate,
                    Items = BuildParticipantItems(
                        assignment.Items,
                        product,
                        assignment.Variant,
                        assignment.WeeklyAmount ?? dto.WeeklyAmount,
                        itemProducts)
                };

                foreach (var item in participant.Items)
                    item.ParticipantId = participant.Id;

                tanda.Participants.Add(participant);
            }

            _db.Tandas.Add(tanda);
            await _db.SaveChangesAsync(cancellationToken);

            return MapToTandaDto(tanda);
        }, cancellationToken);
    }

    public async Task<TandaParticipantDto> AddParticipantAsync(
        AddParticipantDto dto,
        CancellationToken cancellationToken = default)
    {
        var tanda = await _db.Tandas
            .Include(t => t.Participants)
            .FirstOrDefaultAsync(t => t.Id == dto.TandaId, cancellationToken)
            ?? throw new InvalidOperationException("La tanda especificada no existe.");

        ValidateTurn(dto.AssignedTurn, tanda.TotalWeeks);
        if (dto.WeeklyAmount is <= 0)
            throw new InvalidOperationException("El abono personalizado debe ser mayor a cero.");
        if (tanda.Participants.Count >= tanda.TotalWeeks)
            throw new InvalidOperationException("La tanda ya tiene ocupados todos sus lugares.");
        if (tanda.Participants.Any(p => p.AssignedTurn == dto.AssignedTurn))
            throw new InvalidOperationException($"El lugar {dto.AssignedTurn} ya está ocupado.");

        var client = await ResolveOrCreateClientAsync(dto.CustomerId, dto.CustomerName, null, cancellationToken);
        var fallbackProduct = await _db.TandaProducts.FirstOrDefaultAsync(p => p.Id == tanda.ProductId, cancellationToken);

        var participant = new TandaParticipant
        {
            Id = Guid.NewGuid(),
            TandaId = dto.TandaId,
            PublicAccessToken = GenerateAccessToken(),
            Tanda = tanda,
            CustomerId = client.Id,
            Client = client,
            AssignedTurn = dto.AssignedTurn,
            Status = "Active",
            Variant = CleanOptionalText(dto.Variant),
            WeeklyAmount = dto.WeeklyAmount,
            Currency = string.IsNullOrWhiteSpace(dto.Currency) ? null : dto.Currency.Trim().ToUpperInvariant(),
            ItemCost = dto.ItemCost,
            ExchangeRate = dto.ExchangeRate,
            Items = BuildParticipantItems(
                dto.Items,
                fallbackProduct,
                dto.Variant,
                dto.WeeklyAmount ?? tanda.WeeklyAmount)
        };

        foreach (var item in participant.Items)
            item.ParticipantId = participant.Id;

        _db.TandaParticipants.Add(participant);
        await _db.SaveChangesAsync(cancellationToken);
        return MapToParticipantDto(participant, tanda);
    }

    public async Task<TandaParticipantDto> UpdateParticipantAsync(
        Guid participantId,
        UpdateTandaParticipantDto dto,
        CancellationToken cancellationToken = default)
    {
        var participant = await _db.TandaParticipants
            .Include(p => p.Client)
            .Include(p => p.Payments)
            .Include(p => p.Items)
            .Include(p => p.Tanda)
            .FirstOrDefaultAsync(p => p.Id == participantId, cancellationToken)
            ?? throw new InvalidOperationException("Participante no encontrado.");

        var tanda = participant.Tanda
            ?? throw new InvalidOperationException("La tanda del participante no existe.");
        ValidateTurn(dto.AssignedTurn, tanda.TotalWeeks);
        if (dto.WeeklyAmount is <= 0)
            throw new InvalidOperationException("El abono personalizado debe ser mayor a cero.");
        if (!ValidParticipantStatuses.Contains(dto.Status))
            throw new InvalidOperationException("El estado del participante no es válido.");

        var client = await _db.Clients.FindAsync([dto.CustomerId], cancellationToken)
            ?? throw new InvalidOperationException("La clienta seleccionada ya no existe.");

        return await ExecuteInTransactionAsync(async () =>
        {
            if (dto.AssignedTurn != participant.AssignedTurn)
                await MoveParticipantToTurnAsync(participant, dto.AssignedTurn, cancellationToken);

            participant.CustomerId = dto.CustomerId;
            participant.Client = client;
            participant.Variant = CleanOptionalText(dto.Variant);
            participant.WeeklyAmount = dto.WeeklyAmount;
            participant.Currency = string.IsNullOrWhiteSpace(dto.Currency) ? null : dto.Currency.Trim().ToUpperInvariant();
            participant.ItemCost = dto.ItemCost;
            participant.ExchangeRate = dto.ExchangeRate;
            participant.Status = NormalizeParticipantStatus(dto.Status);
            participant.IsDelivered = dto.IsDelivered;
            participant.DeliveryDate = dto.IsDelivered
                ? (dto.DeliveryDate ?? DateTime.UtcNow).Date
                : null;

            await _db.SaveChangesAsync(cancellationToken);
            return MapToParticipantDto(participant, tanda);
        }, cancellationToken);
    }

    public async Task<TandaPaymentDto> RegisterPaymentAsync(
        RegisterPaymentDto dto,
        CancellationToken cancellationToken = default)
    {
        var participant = await _db.TandaParticipants
            .Include(p => p.Tanda)
            .FirstOrDefaultAsync(p => p.Id == dto.ParticipantId, cancellationToken)
            ?? throw new InvalidOperationException("Participante no encontrado.");

        ValidatePayment(dto.WeekNumber, dto.AmountPaid, dto.PenaltyPaid, participant.Tanda);

        var payment = new TandaPayment
        {
            Id = Guid.NewGuid(),
            BusinessId = participant.BusinessId,
            ParticipantId = dto.ParticipantId,
            WeekNumber = dto.WeekNumber,
            AmountPaid = dto.AmountPaid,
            PenaltyPaid = dto.PenaltyPaid,
            PaymentDate = EnsureUtc(dto.PaymentDate ?? DateTime.UtcNow),
            IsVerified = dto.IsVerified,
            Notes = CleanOptionalText(dto.Notes)
        };

        _db.TandaPayments.Add(payment);
        await _db.SaveChangesAsync(cancellationToken);
        return MapToPaymentDto(payment);
    }

    public async Task<TandaPaymentDto> VerifyPaymentAsync(
        Guid paymentId,
        VerifyTandaPaymentDto dto,
        CancellationToken cancellationToken = default)
    {
        var payment = await _db.TandaPayments.FindAsync([paymentId], cancellationToken)
            ?? throw new InvalidOperationException("El registro de pago no existe.");

        if (dto.AmountPaid.HasValue)
        {
            if (dto.AmountPaid.Value < 0)
                throw new InvalidOperationException("El monto no puede ser negativo.");
            payment.AmountPaid = dto.AmountPaid.Value;
        }

        payment.IsVerified = dto.IsVerified;
        if (dto.DepositDate.HasValue)
            payment.DepositDate = EnsureUtc(dto.DepositDate.Value);
        if (dto.Notes is not null)
            payment.Notes = CleanOptionalText(dto.Notes);

        await _db.SaveChangesAsync(cancellationToken);
        return MapToPaymentDto(payment);
    }

    public async Task<TandaPaymentDto> UpdatePaymentAsync(
        Guid paymentId,
        UpdateTandaPaymentDto dto,
        CancellationToken cancellationToken = default)
    {
        var payment = await _db.TandaPayments
            .Include(p => p.Participant)
                .ThenInclude(p => p!.Tanda)
            .FirstOrDefaultAsync(p => p.Id == paymentId, cancellationToken)
            ?? throw new InvalidOperationException("El registro de pago no existe.");

        ValidatePayment(dto.WeekNumber, dto.AmountPaid, dto.PenaltyPaid, payment.Participant?.Tanda);
        payment.WeekNumber = dto.WeekNumber;
        payment.AmountPaid = dto.AmountPaid;
        payment.PenaltyPaid = dto.PenaltyPaid;
        payment.PaymentDate = EnsureUtc(dto.PaymentDate);
        payment.IsVerified = dto.IsVerified;
        payment.Notes = CleanOptionalText(dto.Notes);

        await _db.SaveChangesAsync(cancellationToken);
        return MapToPaymentDto(payment);
    }

    public async Task<TandaParticipantDto?> GetSundayDeliveryAsync(
        Guid tandaId,
        CancellationToken cancellationToken = default)
    {
        var tanda = await _db.Tandas.FindAsync([tandaId], cancellationToken)
            ?? throw new InvalidOperationException("La tanda especificada no existe.");

        var currentWeek = TandaWeekCalculator.CalculateCurrentWeek(tanda.StartDate);
        if (currentWeek < 1 || currentWeek > tanda.TotalWeeks)
            return null;

        var participant = await _db.TandaParticipants
            .AsNoTracking()
            .Include(p => p.Client)
            .Include(p => p.Payments)
            .Include(p => p.Items)
            .FirstOrDefaultAsync(
                p => p.TandaId == tandaId && p.AssignedTurn == currentWeek,
                cancellationToken);

        return participant is null ? null : MapToParticipantDto(participant, tanda);
    }

    public async Task UpdateParticipantTurnAsync(
        Guid participantId,
        int newTurn,
        CancellationToken cancellationToken = default)
    {
        var participant = await _db.TandaParticipants
            .Include(p => p.Tanda)
            .FirstOrDefaultAsync(p => p.Id == participantId, cancellationToken)
            ?? throw new InvalidOperationException("Participante no encontrado.");

        ValidateTurn(newTurn, participant.Tanda?.TotalWeeks ?? 0);
        if (participant.AssignedTurn == newTurn)
            return;

        await ExecuteInTransactionAsync(
            () => MoveParticipantToTurnAsync(participant, newTurn, cancellationToken),
            cancellationToken);
    }

    public async Task UpdateParticipantVariantAsync(
        Guid participantId,
        string? variant,
        CancellationToken cancellationToken = default)
    {
        var participant = await _db.TandaParticipants.FindAsync([participantId], cancellationToken)
            ?? throw new InvalidOperationException("Participante no encontrado.");
        participant.Variant = CleanOptionalText(variant);
        await _db.SaveChangesAsync(cancellationToken);
    }

    public async Task ReplaceParticipantItemsAsync(
        Guid participantId,
        ReplaceTandaParticipantItemsDto dto,
        CancellationToken cancellationToken = default)
    {
        var participant = await _db.TandaParticipants
            .Include(p => p.Items)
            .Include(p => p.Tanda)
            .FirstOrDefaultAsync(p => p.Id == participantId, cancellationToken)
            ?? throw new InvalidOperationException("Participante no encontrado.");

        var productIds = dto.Items
            .Where(item => item.ProductId.HasValue)
            .Select(item => item.ProductId!.Value)
            .Distinct()
            .ToList();
        var products = await _db.TandaProducts
            .Where(product => productIds.Contains(product.Id))
            .ToDictionaryAsync(product => product.Id, cancellationToken);

        ValidateParticipantItems(dto.Items);
        if (products.Count != productIds.Count)
            throw new InvalidOperationException("Uno o más productos de los artículos ya no existen.");

        _db.TandaParticipantItems.RemoveRange(participant.Items);
        participant.Items = BuildParticipantItems(
            dto.Items,
            products.Values.FirstOrDefault(),
            participant.Variant,
            participant.Tanda?.WeeklyAmount ?? 0,
            products);
        participant.WeeklyAmount = null;

        foreach (var item in participant.Items)
        {
            item.ParticipantId = participant.Id;
            item.BusinessId = participant.BusinessId;
        }

        await _db.SaveChangesAsync(cancellationToken);
    }

    public async Task ConfirmParticipantDeliveryAsync(
        Guid participantId,
        CancellationToken cancellationToken = default)
    {
        var participant = await _db.TandaParticipants.FindAsync([participantId], cancellationToken)
            ?? throw new InvalidOperationException("Participante no encontrado.");
        participant.IsDelivered = true;
        participant.DeliveryDate = DateTime.UtcNow.Date;
        participant.Status = "Completed";
        await _db.SaveChangesAsync(cancellationToken);
    }

    public async Task RemoveParticipantAsync(
        Guid participantId,
        CancellationToken cancellationToken = default)
    {
        var participant = await _db.TandaParticipants
            .Include(p => p.Payments)
            .FirstOrDefaultAsync(p => p.Id == participantId, cancellationToken)
            ?? throw new InvalidOperationException("Participante no encontrado.");

        if (participant.Payments.Count > 0)
            _db.TandaPayments.RemoveRange(participant.Payments);
        _db.TandaParticipants.Remove(participant);
        await _db.SaveChangesAsync(cancellationToken);
    }

    public async Task ProcessPenaltiesAsync(
        Guid tandaId,
        CancellationToken cancellationToken = default)
    {
        var tanda = await _db.Tandas
            .Include(t => t.Participants)
                .ThenInclude(p => p.Payments)
            .Include(t => t.Participants)
                .ThenInclude(p => p.Items)
            .FirstOrDefaultAsync(t => t.Id == tandaId, cancellationToken)
            ?? throw new InvalidOperationException("La tanda especificada no existe.");

        var currentWeek = TandaWeekCalculator.CalculateCurrentWeek(tanda.StartDate);
        if (currentWeek < 1 || currentWeek > tanda.TotalWeeks)
            return;

        foreach (var participant in tanda.Participants.Where(p => !p.IsDelivered))
        {
            var weeklyAmount = CalculateParticipantWeeklyAmount(participant, tanda);
            var amountPaid = participant.Payments
                .Where(p => p.WeekNumber == currentWeek && p.IsVerified)
                .Sum(p => p.AmountPaid);
            participant.Status = amountPaid >= weeklyAmount ? "Active" : "Delinquent";
        }

        await _db.SaveChangesAsync(cancellationToken);
    }

    public async Task<List<TandaProductDto>> GetProductsAsync(
        CancellationToken cancellationToken = default)
    {
        var products = await _db.TandaProducts
            .AsNoTracking()
            .Where(p => p.IsActive)
            .OrderBy(p => p.Name)
            .ToListAsync(cancellationToken);
        return products.Select(MapToProductDto).ToList();
    }

    public async Task<TandaProductDto> CreateProductAsync(
        string name,
        decimal basePrice,
        decimal? cashPrice = null,
        CancellationToken cancellationToken = default)
    {
        var cleanName = name.Trim();
        if (string.IsNullOrWhiteSpace(cleanName))
            throw new InvalidOperationException("El producto necesita un nombre.");
        if (basePrice < 0)
            throw new InvalidOperationException("El precio base no puede ser negativo.");

        var existing = await _db.TandaProducts
            .FirstOrDefaultAsync(p => p.Name.ToLower() == cleanName.ToLower(), cancellationToken);
        if (existing is not null)
        {
            if (!existing.IsActive)
            {
                existing.IsActive = true;
                await _db.SaveChangesAsync(cancellationToken);
            }
            return MapToProductDto(existing);
        }

        var product = new TandaProduct
        {
            Id = Guid.NewGuid(),
            Name = cleanName,
            BasePrice = basePrice,
            CashPrice = cashPrice,
            IsActive = true,
            CreatedAt = DateTime.UtcNow
        };
        _db.TandaProducts.Add(product);
        await _db.SaveChangesAsync(cancellationToken);
        return MapToProductDto(product);
    }

    public async Task<TandaProductDto> UpdateProductPriceAsync(
        Guid productId,
        decimal? cashPrice,
        decimal? basePrice = null,
        CancellationToken cancellationToken = default)
    {
        var product = await _db.TandaProducts.FindAsync([productId], cancellationToken)
            ?? throw new InvalidOperationException("El producto no existe.");

        if (cashPrice.HasValue)
        {
            if (cashPrice.Value < 0) throw new InvalidOperationException("El precio de contado no puede ser negativo.");
            product.CashPrice = cashPrice.Value;
        }
        if (basePrice.HasValue)
        {
            if (basePrice.Value < 0) throw new InvalidOperationException("El precio base no puede ser negativo.");
            product.BasePrice = basePrice.Value;
        }

        await _db.SaveChangesAsync(cancellationToken);
        return MapToProductDto(product);
    }

    public async Task<List<TandaDto>> GetTandasAsync(
        CancellationToken cancellationToken = default)
    {
        var tandas = await _db.Tandas
            .AsNoTracking()
            .Include(t => t.Product)
            .Include(t => t.Participants).ThenInclude(p => p.Client)
            .Include(t => t.Participants).ThenInclude(p => p.Payments)
            .Include(t => t.Participants).ThenInclude(p => p.Items)
            .AsSplitQuery()
            .OrderByDescending(t => t.CreatedAt)
            .ToListAsync(cancellationToken);
        return tandas.Select(MapToTandaDto).ToList();
    }

    public async Task<TandaDto?> GetTandaByIdAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        var tanda = await _db.Tandas
            .AsNoTracking()
            .Include(t => t.Product)
            .Include(t => t.Participants).ThenInclude(p => p.Client)
            .Include(t => t.Participants).ThenInclude(p => p.Payments)
            .Include(t => t.Participants).ThenInclude(p => p.Items)
            .AsSplitQuery()
            .FirstOrDefaultAsync(t => t.Id == id, cancellationToken);
        return tanda is null ? null : MapToTandaDto(tanda);
    }

    public async Task<TandaViewDto?> GetTandaByTokenAsync(
        string token,
        CancellationToken cancellationToken = default)
    {
        var tanda = await _db.Tandas
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Include(t => t.Product)
            .Include(t => t.Participants).ThenInclude(p => p.Client)
            .Include(t => t.Participants).ThenInclude(p => p.Payments)
            .Include(t => t.Participants).ThenInclude(p => p.Items)
            .AsSplitQuery()
            .FirstOrDefaultAsync(t => t.AccessToken == token, cancellationToken);

        TandaParticipant? currentParticipant = null;

        if (tanda is null)
        {
            currentParticipant = await _db.TandaParticipants
                .IgnoreQueryFilters()
                .AsNoTracking()
                .Include(p => p.Client)
                .Include(p => p.Payments)
                .Include(p => p.PaymentProofs)
                .Include(p => p.Items)
                .FirstOrDefaultAsync(p => p.PublicAccessToken == token, cancellationToken);

            if (currentParticipant is null)
                return null;

            tanda = await _db.Tandas
                .IgnoreQueryFilters()
                .AsNoTracking()
                .Include(t => t.Product)
                .Include(t => t.Participants).ThenInclude(p => p.Client)
                .Include(t => t.Participants).ThenInclude(p => p.Payments)
                .Include(t => t.Participants).ThenInclude(p => p.Items)
                .AsSplitQuery()
                .FirstOrDefaultAsync(t => t.Id == currentParticipant.TandaId, cancellationToken);

            if (tanda is null)
                return null;
        }

        var currentWeek = TandaWeekCalculator.CalculateCurrentWeek(tanda.StartDate);
        var business = await _db.Businesses
            .AsNoTracking()
            .Where(b => b.Id == tanda.BusinessId)
            .Select(b => new
            {
                b.Name,
                b.LogoUrl,
                b.BrandPrimaryColor,
                MercadoPagoPublicKey = b.MercadoPagoAccessToken != null && b.MercadoPagoPublicKey != null
                    ? b.MercadoPagoPublicKey
                    : null
            })
            .FirstOrDefaultAsync(cancellationToken);

        var payoutAccounts = await _db.PayoutAccounts
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(account => account.BusinessId == tanda.BusinessId && account.IsActive)
            .OrderByDescending(account => account.IsDefault)
            .ThenByDescending(account => account.UpdatedAt)
            .ToListAsync(cancellationToken);

        return new TandaViewDto
        {
            Id = tanda.Id,
            Name = tanda.Name,
            ProductName = tanda.Product?.Name ?? "Producto Tanda",
            TotalWeeks = tanda.TotalWeeks,
            WeeklyAmount = tanda.WeeklyAmount,
            StartDate = tanda.StartDate,
            CurrentWeek = currentWeek,
            BusinessName = business?.Name,
            BusinessLogoUrl = business?.LogoUrl,
            BusinessColor = business?.BrandPrimaryColor,
            MercadoPagoPublicKey = business?.MercadoPagoPublicKey,
            PaymentAccounts = payoutAccounts.Select(PublicPayoutAccountMapper.ToDto).ToList(),
            Participants = tanda.Participants
                .Select(p =>
                {
                    var weekly = CalculateParticipantWeeklyAmount(p, tanda);
                    return new TandaParticipantViewDto
                    {
                        Id = p.Id,
                        Name = AnonymizeName(p.Client?.Name ?? "Participante"),
                        AssignedTurn = p.AssignedTurn,
                        HasPaidCurrentWeek = p.Payments
                            .Where(pay => pay.WeekNumber == currentWeek && pay.IsVerified)
                            .Sum(pay => pay.AmountPaid) >= weekly,
                        PaidWeeks = p.Payments
                            .Where(pay => pay.IsVerified)
                            .GroupBy(pay => pay.WeekNumber)
                            .Where(group => group.Sum(pay => pay.AmountPaid) >= weekly)
                            .Select(group => group.Key)
                            .OrderBy(week => week)
                            .ToList(),
                        IsWinnerThisWeek = p.AssignedTurn == currentWeek,
                        IsDelivered = p.IsDelivered,
                        Variant = p.Variant,
                        WeeklyAmount = weekly,
                        Items = p.Items.Select(MapToItemDto).ToList()
                    };
                })
                .OrderBy(p => p.AssignedTurn)
                .ToList(),
            CurrentParticipant = currentParticipant is null
                ? null
                : MapToPublicParticipant(currentParticipant, tanda, currentWeek)
        };
    }

    public async Task<List<TandaPaymentProofAdminDto>> GetPaymentProofsAsync(
        Guid tandaId,
        string? status = null,
        CancellationToken cancellationToken = default)
    {
        var query = _db.TandaPaymentProofs
            .AsNoTracking()
            .Include(proof => proof.Participant).ThenInclude(participant => participant!.Client)
            .Include(proof => proof.Tanda)
            .Where(proof => proof.TandaId == tandaId);

        if (!string.IsNullOrWhiteSpace(status))
            query = query.Where(proof => proof.Status == status.Trim());

        var proofs = await query
            .OrderByDescending(proof => proof.SubmittedAt)
            .ToListAsync(cancellationToken);
        return proofs.Select(MapToAdminProofDto).ToList();
    }

    public async Task<TandaPaymentProofAdminDto> ReviewPaymentProofAsync(
        Guid proofId,
        ReviewTandaPaymentProofDto dto,
        string reviewer,
        CancellationToken cancellationToken = default)
    {
        var proof = await _db.TandaPaymentProofs
            .Include(item => item.Participant).ThenInclude(participant => participant!.Client)
            .Include(item => item.Participant).ThenInclude(participant => participant!.Items)
            .Include(item => item.Tanda)
            .FirstOrDefaultAsync(item => item.Id == proofId, cancellationToken)
            ?? throw new InvalidOperationException("El comprobante no existe.");

        if (!string.Equals(proof.Status, "Pending", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Este comprobante ya fue revisado.");

        if (!dto.Approve && string.IsNullOrWhiteSpace(dto.RejectionReason))
            throw new InvalidOperationException("Indica el motivo del rechazo.");

        return await ExecuteInTransactionAsync(async () =>
        {
            proof.ReviewedAt = DateTime.UtcNow;
            proof.ReviewedBy = CleanOptionalText(reviewer) ?? "Admin";

            if (dto.Approve)
            {
                var participant = proof.Participant
                    ?? throw new InvalidOperationException("La participante del comprobante no existe.");
                var tanda = proof.Tanda
                    ?? throw new InvalidOperationException("La tanda del comprobante no existe.");
                var weeklyAmount = CalculateParticipantWeeklyAmount(participant, tanda);
                var paidAmount = await _db.TandaPayments
                    .Where(payment => payment.ParticipantId == proof.ParticipantId
                        && payment.WeekNumber == proof.WeekNumber
                        && payment.IsVerified)
                    .SumAsync(payment => payment.AmountPaid, cancellationToken);

                if (paidAmount >= weeklyAmount)
                    throw new InvalidOperationException("La semana ya está liquidada; no se puede registrar este comprobante.");
                if (paidAmount + proof.AmountClaimed > weeklyAmount + tanda.PenaltyAmount)
                    throw new InvalidOperationException("El comprobante excede el saldo pendiente de la semana.");

                var payment = new TandaPayment
                {
                    Id = Guid.NewGuid(),
                    BusinessId = tanda.BusinessId,
                    ParticipantId = proof.ParticipantId,
                    WeekNumber = proof.WeekNumber,
                    AmountPaid = proof.AmountClaimed,
                    PaymentDate = proof.DepositDate ?? proof.SubmittedAt,
                    DepositDate = proof.DepositDate,
                    OcrAmount = proof.OcrAmount,
                    ProofUrl = proof.FileUrl,
                    OcrText = proof.OcrText,
                    OcrConfidence = proof.OcrConfidence,
                    PaymentMethod = "Transferencia/Depósito",
                    IsVerified = true,
                    Notes = $"Comprobante #{proof.Id:N}"
                };
                _db.TandaPayments.Add(payment);
                proof.RegisteredPaymentId = payment.Id;
                proof.Status = "Approved";
                proof.RejectionReason = null;
            }
            else
            {
                proof.Status = "Rejected";
                proof.RejectionReason = dto.RejectionReason!.Trim();
            }

            await _db.SaveChangesAsync(cancellationToken);
            return MapToAdminProofDto(proof);
        }, cancellationToken);
    }

    public async Task<TandaPaymentProofUploadResultDto> UploadPaymentProofAsync(
        string participantToken,
        int weekNumber,
        decimal amountClaimed,
        Stream fileStream,
        string fileName,
        string contentType,
        CancellationToken cancellationToken = default)
    {
        if (_cloudinary is null)
            throw new InvalidOperationException("El servicio de almacenamiento no está configurado.");

        var participant = await _db.TandaParticipants
            .IgnoreQueryFilters()
            .Include(p => p.Client)
            .Include(p => p.Tanda)
            .Include(p => p.PaymentProofs)
            .Include(p => p.Items)
            .FirstOrDefaultAsync(p => p.PublicAccessToken == participantToken, cancellationToken)
            ?? throw new InvalidOperationException("El enlace personal no es válido.");
        var tanda = participant.Tanda
            ?? throw new InvalidOperationException("La tanda no existe.");

        ValidateTurn(weekNumber, tanda.TotalWeeks);
        var weeklyAmount = CalculateParticipantWeeklyAmount(participant, tanda);

        if (participant.PaymentProofs.Any(proof => proof.WeekNumber == weekNumber && proof.Status == "Pending"))
            throw new InvalidOperationException("Ya existe un comprobante en revisión para esta semana.");

        var paidAmount = await _db.TandaPayments
            .IgnoreQueryFilters()
            .Where(payment => payment.ParticipantId == participant.Id
                && payment.WeekNumber == weekNumber
                && payment.IsVerified)
            .SumAsync(payment => payment.AmountPaid, cancellationToken);
        if (paidAmount >= weeklyAmount)
            throw new InvalidOperationException("Esta semana ya aparece como pagada.");

        await using var imageBuffer = new MemoryStream();
        await fileStream.CopyToAsync(imageBuffer, cancellationToken);
        imageBuffer.Position = 0;

        var detectedFileType = await DetectImageTypeAsync(imageBuffer, cancellationToken);
        if (detectedFileType is null || !IsAllowedImage(contentType, detectedFileType))
            throw new InvalidOperationException("El comprobante debe ser una imagen JPG, PNG o WEBP válida.");

        imageBuffer.Position = 0;
        TandaPaymentOcrResult ocrResult = _paymentOcr is not null
            ? await _paymentOcr.ExtractAsync(imageBuffer, cancellationToken)
            : new TandaPaymentOcrResult(null, null, string.Empty, null);

        if (ocrResult.Amount is > 0 && ocrResult.Amount <= weeklyAmount + tanda.PenaltyAmount)
            amountClaimed = ocrResult.Amount.Value;
        if (amountClaimed <= 0)
            amountClaimed = weeklyAmount;
        if (amountClaimed > weeklyAmount + tanda.PenaltyAmount)
            throw new InvalidOperationException("El monto del comprobante no es válido.");

        // Fijamos el tenant antes de subir a Cloudinary/storage para aislar la carpeta {slug}/tanda-proofs.
        _currentTenant?.SetBusiness(tanda.BusinessId);

        imageBuffer.Position = 0;
        var generatedFileName = $"comprobante_{participant.Id:N}_{Guid.NewGuid():N}.{detectedFileType}";
        string fileUrl;
        try
        {
            fileUrl = await _cloudinary.UploadAsync(imageBuffer, generatedFileName, "tanda-proofs");
        }
        catch
        {
            throw new InvalidOperationException("No se pudo guardar el comprobante. Intenta nuevamente.");
        }

        var proof = new TandaPaymentProof
        {
            Id = Guid.NewGuid(),
            BusinessId = tanda.BusinessId,
            ParticipantId = participant.Id,
            TandaId = tanda.Id,
            WeekNumber = weekNumber,
            AmountClaimed = amountClaimed,
            OcrAmount = ocrResult.Amount,
            DepositDate = ocrResult.DepositDate,
            OcrText = ocrResult.Text,
            OcrConfidence = ocrResult.Confidence,
            FileUrl = fileUrl,
            FileType = detectedFileType,
            Status = "Pending",
            SubmittedAt = DateTime.UtcNow
        };
        _db.TandaPaymentProofs.Add(proof);
        await _db.SaveChangesAsync(cancellationToken);

        return new TandaPaymentProofUploadResultDto
        {
            Proof = MapToPublicProofDto(proof),
            TandaId = tanda.Id,
            BusinessId = tanda.BusinessId,
            ParticipantName = participant.Client?.Name ?? "Participante",
            Message = "Comprobante recibido. Quedará en revisión antes de aplicar el pago."
        };
    }

    public async Task<TandaDto> UpdateTandaAsync(
        Guid id,
        UpdateTandaDto dto,
        CancellationToken cancellationToken = default)
    {
        ValidateTandaValues(dto.Name, dto.TotalWeeks, dto.WeeklyAmount, dto.PenaltyAmount);
        var tanda = await _db.Tandas
            .Include(t => t.Product)
            .Include(t => t.Participants).ThenInclude(p => p.Client)
            .Include(t => t.Participants).ThenInclude(p => p.Payments)
            .Include(t => t.Participants).ThenInclude(p => p.Items)
            .AsSplitQuery()
            .FirstOrDefaultAsync(t => t.Id == id, cancellationToken)
            ?? throw new InvalidOperationException("Tanda no encontrada.");

        if (dto.TotalWeeks < tanda.Participants.Count)
            throw new InvalidOperationException($"La tanda tiene {tanda.Participants.Count} participantes; no puede tener menos lugares.");

        TandaProduct? product = null;
        if (dto.ProductId.HasValue && dto.ProductId.Value != tanda.ProductId)
        {
            product = await _db.TandaProducts.FirstOrDefaultAsync(
                p => p.Id == dto.ProductId.Value && p.IsActive,
                cancellationToken)
                ?? throw new InvalidOperationException("El producto seleccionado no existe o está inactivo.");
        }
        if (!string.IsNullOrWhiteSpace(dto.Status) && !ValidTandaStatuses.Contains(dto.Status))
            throw new InvalidOperationException("El estado de la tanda no es válido.");

        return await ExecuteInTransactionAsync(async () =>
        {
            if (dto.TotalWeeks < tanda.TotalWeeks)
                await RelocateOverflowParticipantsAsync(tanda, dto.TotalWeeks, cancellationToken);

            tanda.Name = dto.Name.Trim();
            tanda.TotalWeeks = dto.TotalWeeks;
            tanda.WeeklyAmount = dto.WeeklyAmount;
            tanda.PenaltyAmount = dto.PenaltyAmount;
            tanda.StartDate = dto.StartDate.Date;
            if (!string.IsNullOrWhiteSpace(dto.Currency))
                tanda.Currency = dto.Currency.Trim().ToUpperInvariant();
            tanda.ItemCost = dto.ItemCost;
            tanda.ExchangeRate = dto.ExchangeRate;
            if (product is not null)
            {
                tanda.ProductId = product.Id;
                tanda.Product = product;
            }
            if (!string.IsNullOrWhiteSpace(dto.Status))
                tanda.Status = NormalizeTandaStatus(dto.Status);

            await _db.SaveChangesAsync(cancellationToken);
            return MapToTandaDto(tanda);
        }, cancellationToken);
    }

    public async Task UpdatePlacesAsync(
        Guid tandaId,
        IReadOnlyCollection<TandaPlaceAssignmentDto> assignments,
        CancellationToken cancellationToken = default)
    {
        var tanda = await _db.Tandas.Include(t => t.Participants)
            .FirstOrDefaultAsync(t => t.Id == tandaId, cancellationToken)
            ?? throw new InvalidOperationException("Tanda no encontrada.");

        var plannedAssignments = assignments
            .Select(a => new TandaTurnPlanner.TandaPlaceAssignment(a.ParticipantId, a.AssignedTurn))
            .ToList();
        TandaTurnPlanner.ValidatePlaceAssignments(
            tanda.TotalWeeks,
            tanda.Participants.Select(p => p.Id).ToList(),
            plannedAssignments);

        await ExecuteInTransactionAsync(async () =>
        {
            foreach (var participant in tanda.Participants)
                participant.AssignedTurn += 1000;
            await _db.SaveChangesAsync(cancellationToken);

            var turnsByParticipant = assignments.ToDictionary(a => a.ParticipantId, a => a.AssignedTurn);
            foreach (var participant in tanda.Participants)
                participant.AssignedTurn = turnsByParticipant[participant.Id];
            await _db.SaveChangesAsync(cancellationToken);
        }, cancellationToken);
    }

    public async Task DeletePaymentAsync(Guid paymentId, CancellationToken cancellationToken = default)
    {
        var payment = await _db.TandaPayments.FindAsync([paymentId], cancellationToken)
            ?? throw new InvalidOperationException("El registro de pago no existe.");
        _db.TandaPayments.Remove(payment);
        await _db.SaveChangesAsync(cancellationToken);
    }

    public async Task ReorderParticipantsAsync(
        Guid tandaId,
        List<Guid> participantIdsInOrder,
        CancellationToken cancellationToken = default)
    {
        var assignments = participantIdsInOrder.Select((participantId, index) => new TandaPlaceAssignmentDto
        {
            ParticipantId = participantId,
            AssignedTurn = index + 1
        }).ToList();
        await UpdatePlacesAsync(tandaId, assignments, cancellationToken);
    }

    public async Task<TandaWhatsAppReminderDto> GetWhatsAppReminderAsync(
        Guid participantId,
        int? weekNumber = null,
        CancellationToken cancellationToken = default)
    {
        var participant = await _db.TandaParticipants
            .Include(p => p.Client)
            .Include(p => p.Payments)
            .Include(p => p.Items)
            .Include(p => p.Tanda)
                .ThenInclude(t => t!.Product)
            .FirstOrDefaultAsync(p => p.Id == participantId, cancellationToken);

        if (participant == null || participant.Tanda == null)
            throw new InvalidOperationException("Participante o tanda no encontrada.");

        var tanda = participant.Tanda;
        int targetWeek = weekNumber ?? TandaWeekCalculator.CalculateCurrentWeek(tanda.StartDate);
        if (targetWeek < 1) targetWeek = 1;

        decimal amount = CalculateParticipantWeeklyAmount(participant, tanda);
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

        string storeName = _currentBusiness?.Current?.Name ?? "tu tienda";
        string productName = tanda.Product?.Name ?? tanda.Name;
        string variantInfo = string.IsNullOrWhiteSpace(participant.Variant) ? "" : $" (Modelo/Variante: {participant.Variant})";

        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"Hola {clientName} 💕, te escribimos de *{storeName}* para recordarte tu Tanda de *{productName}*{variantInfo} 🎀.");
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
            sb.AppendLine("Cuando realices tu transferencia, entra a tu enlace personal y sube la foto de tu comprobante para aplicarlo rapidísimo 📸💖.");
        }

        if (isWinner)
        {
            sb.AppendLine("🎁 *¡FELICIDADES! Esta semana te corresponde la ENTREGA de tu tanda.* Nos coordinamos para tu entrega 📦✨.");
        }

        var tokenToShare = !string.IsNullOrWhiteSpace(participant.PublicAccessToken)
            ? participant.PublicAccessToken
            : tanda.AccessToken;
        if (!string.IsNullOrWhiteSpace(tokenToShare))
        {
            sb.AppendLine();
            sb.AppendLine("🔗 *Consulta tu tanda y sube tu comprobante aquí:*");
            sb.AppendLine(BuildPublicLink(tokenToShare));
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

    public async Task<TandaDto> DrawTurnsAsync(Guid tandaId, CancellationToken cancellationToken = default)
    {
        var participants = await _db.TandaParticipants
            .Where(p => p.TandaId == tandaId)
            .ToListAsync(cancellationToken);

        if (!participants.Any())
            throw new InvalidOperationException("La tanda no tiene participantes para sortear.");

        var hasStartedOperations = await _db.TandaParticipants
            .AnyAsync(p =>
                p.TandaId == tandaId &&
                (p.Payments.Any() || p.IsDelivered || p.DeliveryDate != null),
                cancellationToken);

        if (hasStartedOperations)
        {
            throw new InvalidOperationException(
                "No se pueden sortear los turnos porque la tanda ya tiene pagos registrados o entregas realizadas.");
        }

        var shuffledIds = participants
            .Select(p => p.Id)
            .OrderBy(_ => Guid.NewGuid())
            .ToList();

        await ReorderParticipantsAsync(tandaId, shuffledIds, cancellationToken);

        var updatedTanda = await GetTandaByIdAsync(tandaId, cancellationToken);
        return updatedTanda!;
    }

    private async Task<Client> ResolveOrCreateClientAsync(
        int customerId,
        string? customerName,
        IDictionary<int, Client>? preloadedClients,
        CancellationToken cancellationToken)
    {
        if (customerId > 0)
        {
            if (preloadedClients is not null && preloadedClients.TryGetValue(customerId, out var cached))
                return cached;

            var existing = await _db.Clients.FindAsync([customerId], cancellationToken);
            if (existing is not null)
                return existing;

            throw new InvalidOperationException("La clienta seleccionada ya no existe.");
        }

        if (!string.IsNullOrWhiteSpace(customerName))
        {
            var nameTrim = customerName.Trim();
            var normName = TextNormalizer.NormalizeName(nameTrim);
            var client = await _db.Clients.FirstOrDefaultAsync(c => c.NormalizedName == normName, cancellationToken);
            if (client is null)
            {
                client = new Client
                {
                    Name = nameTrim,
                    NormalizedName = normName,
                    Type = "Nueva",
                    CreatedAt = DateTime.UtcNow
                };
                _db.Clients.Add(client);
                await _db.SaveChangesAsync(cancellationToken);
            }
            return client;
        }

        throw new InvalidOperationException("Debes seleccionar una clienta válida o ingresar su nombre.");
    }

    private async Task MoveParticipantToTurnAsync(TandaParticipant participant, int newTurn, CancellationToken cancellationToken)
    {
        var previousTurn = participant.AssignedTurn;
        var occupant = await _db.TandaParticipants.FirstOrDefaultAsync(
            p => p.TandaId == participant.TandaId && p.AssignedTurn == newTurn && p.Id != participant.Id,
            cancellationToken);

        participant.AssignedTurn += 1000;
        await _db.SaveChangesAsync(cancellationToken);
        if (occupant is not null)
        {
            occupant.AssignedTurn = previousTurn;
            await _db.SaveChangesAsync(cancellationToken);
        }
        participant.AssignedTurn = newTurn;
        await _db.SaveChangesAsync(cancellationToken);
    }

    private async Task RelocateOverflowParticipantsAsync(Tanda tanda, int newTotalWeeks, CancellationToken cancellationToken)
    {
        var participantsToMove = tanda.Participants.Where(p => p.AssignedTurn > newTotalWeeks)
            .OrderBy(p => p.AssignedTurn).ToList();
        if (participantsToMove.Count == 0)
            return;

        var occupiedTurns = tanda.Participants.Where(p => p.AssignedTurn <= newTotalWeeks)
            .Select(p => p.AssignedTurn).ToHashSet();
        var availableTurns = Enumerable.Range(1, newTotalWeeks)
            .Where(turn => !occupiedTurns.Contains(turn)).ToList();

        foreach (var participant in participantsToMove)
            participant.AssignedTurn += 1000;
        await _db.SaveChangesAsync(cancellationToken);
        for (var index = 0; index < participantsToMove.Count; index++)
            participantsToMove[index].AssignedTurn = availableTurns[index];
        await _db.SaveChangesAsync(cancellationToken);
    }

    public static decimal CalculateParticipantWeeklyAmount(TandaParticipant participant, Tanda tanda)
    {
        if (participant.WeeklyAmount is > 0)
            return participant.WeeklyAmount.Value;

        var itemAmount = participant.Items?
            .Where(item => item.WeeklyAmount is > 0)
            .Sum(item => item.WeeklyAmount!.Value * Math.Max(1, item.Quantity)) ?? 0;

        return itemAmount > 0 ? itemAmount : tanda.WeeklyAmount;
    }

    private static TandaParticipantItemDto MapToItemDto(TandaParticipantItem item) => new()
    {
        Id = item.Id,
        ParticipantId = item.ParticipantId,
        ProductId = item.ProductId,
        ProductName = item.ProductName,
        Quantity = item.Quantity,
        UnitPrice = item.UnitPrice,
        WeeklyAmount = item.WeeklyAmount,
        LineTotal = item.LineTotal,
        Variant = item.Variant
    };

    private static void ValidateParticipantItems(IEnumerable<CreateTandaParticipantItemDto> items)
    {
        var materialized = items.ToList();
        if (materialized.Count == 0)
            throw new InvalidOperationException("La participante debe tener al menos un artículo.");
        if (materialized.Any(item => string.IsNullOrWhiteSpace(item.ProductName)))
            throw new InvalidOperationException("Cada artículo necesita un nombre.");
        if (materialized.Any(item => item.Quantity < 1 || item.UnitPrice < 0 || item.WeeklyAmount < 0))
            throw new InvalidOperationException("La cantidad y los cobros de los artículos no pueden ser negativos.");
    }

    private static List<TandaParticipantItem> BuildParticipantItems(
        IEnumerable<CreateTandaParticipantItemDto>? requestedItems,
        TandaProduct? fallbackProduct,
        string? fallbackVariant,
        decimal fallbackWeeklyAmount,
        IReadOnlyDictionary<Guid, TandaProduct>? products = null)
    {
        var items = requestedItems?.ToList() ?? [];
        if (items.Count == 0)
        {
            items.Add(new CreateTandaParticipantItemDto
            {
                ProductId = fallbackProduct?.Id,
                ProductName = fallbackProduct?.Name ?? "Artículo de tanda",
                Quantity = 1,
                UnitPrice = fallbackProduct?.BasePrice ?? 0,
                WeeklyAmount = fallbackWeeklyAmount,
                Variant = fallbackVariant
            });
        }

        ValidateParticipantItems(items);
        return items.Select(item => new TandaParticipantItem
        {
            Id = Guid.NewGuid(),
            ProductId = item.ProductId,
            Product = item.ProductId.HasValue && products is not null && products.TryGetValue(item.ProductId.Value, out var product)
                ? product
                : fallbackProduct,
            ProductName = item.ProductName.Trim(),
            Quantity = item.Quantity,
            UnitPrice = item.UnitPrice,
            WeeklyAmount = item.WeeklyAmount,
            Variant = CleanOptionalText(item.Variant)
        }).ToList();
    }

    private TandaDto MapToTandaDto(Tanda tanda)
    {
        var participants = tanda.Participants?.OrderBy(p => p.AssignedTurn).ToList() ?? [];
        var expectedAmount = participants.Sum(p => CalculateParticipantWeeklyAmount(p, tanda) * tanda.TotalWeeks);
        var collectedAmount = participants.Sum(p => p.Payments.Where(payment => payment.IsVerified).Sum(payment => payment.AmountPaid));
        var paidInstallments = participants.Sum(p => CountPaidInstallments(p, tanda));
        var totalInstallments = participants.Count * tanda.TotalWeeks;

        return new TandaDto
        {
            Id = tanda.Id,
            ProductId = tanda.ProductId,
            Name = tanda.Name,
            TotalWeeks = tanda.TotalWeeks,
            WeeklyAmount = tanda.WeeklyAmount,
            PenaltyAmount = tanda.PenaltyAmount,
            StartDate = tanda.StartDate,
            Currency = tanda.Currency ?? "MXN",
            ItemCost = tanda.ItemCost,
            ExchangeRate = tanda.ExchangeRate,
            Status = tanda.Status,
            CreatedAt = tanda.CreatedAt,
            AccessToken = tanda.AccessToken,
            PublicLink = BuildPublicLink(tanda.AccessToken),
            CurrentWeek = TandaWeekCalculator.CalculateCurrentWeek(tanda.StartDate),
            ParticipantCount = participants.Count,
            AvailablePlaces = Math.Max(0, tanda.TotalWeeks - participants.Count),
            PaidInstallments = paidInstallments,
            TotalInstallments = totalInstallments,
            ExpectedAmount = expectedAmount,
            CollectedAmount = collectedAmount,
            BalanceDue = Math.Max(0, expectedAmount - collectedAmount),
            ProgressPercentage = expectedAmount <= 0 ? 0 : Math.Round(Math.Min(100, collectedAmount / expectedAmount * 100), 1),
            Product = tanda.Product is null ? null : MapToProductDto(tanda.Product),
            Participants = participants.Select(p => MapToParticipantDto(p, tanda)).ToList()
        };
    }

    private string? BuildPublicLink(string? accessToken) =>
        string.IsNullOrWhiteSpace(accessToken)
            ? null
            : $"{FrontendUrl}/tanda-view/{Uri.EscapeDataString(accessToken)}";

    private TandaParticipantDto MapToParticipantDto(TandaParticipant participant, Tanda tanda)
    {
        var weeklyAmount = CalculateParticipantWeeklyAmount(participant, tanda);
        var expectedAmount = weeklyAmount * tanda.TotalWeeks;
        var collectedAmount = participant.Payments.Where(payment => payment.IsVerified).Sum(payment => payment.AmountPaid);
        return new TandaParticipantDto
        {
            Id = participant.Id,
            TandaId = participant.TandaId,
            CustomerId = participant.CustomerId,
            CustomerName = participant.Client?.Name ?? participant.CustomerName,
            PublicAccessToken = participant.PublicAccessToken,
            ParticipantPublicLink = BuildPublicLink(participant.PublicAccessToken),
            AssignedTurn = participant.AssignedTurn,
            Currency = participant.Currency,
            ItemCost = participant.ItemCost,
            ExchangeRate = participant.ExchangeRate,
            IsDelivered = participant.IsDelivered,
            DeliveryDate = participant.DeliveryDate,
            Status = participant.Status,
            Variant = participant.Variant,
            WeeklyAmount = participant.WeeklyAmount,
            ExpectedAmount = expectedAmount,
            CollectedAmount = collectedAmount,
            BalanceDue = Math.Max(0, expectedAmount - collectedAmount),
            PaidInstallments = CountPaidInstallments(participant, tanda),
            Payments = participant.Payments.OrderByDescending(p => p.PaymentDate).Select(MapToPaymentDto).ToList(),
            Items = participant.Items.Select(MapToItemDto).ToList()
        };
    }

    private static TandaParticipantPublicViewDto MapToPublicParticipant(
        TandaParticipant participant,
        Tanda tanda,
        int currentWeek)
    {
        var weeklyAmount = CalculateParticipantWeeklyAmount(participant, tanda);
        var collectedAmount = participant.Payments
            .Where(payment => payment.IsVerified)
            .Sum(payment => payment.AmountPaid);

        return new TandaParticipantPublicViewDto
        {
            Id = participant.Id,
            Name = participant.Client?.Name ?? "Participante",
            AssignedTurn = participant.AssignedTurn,
            CurrentWeek = currentWeek,
            TotalWeeks = tanda.TotalWeeks,
            WeeklyAmount = weeklyAmount,
            ExpectedAmount = weeklyAmount * tanda.TotalWeeks,
            CollectedAmount = collectedAmount,
            BalanceDue = Math.Max(0, weeklyAmount * tanda.TotalWeeks - collectedAmount),
            HasPaidCurrentWeek = participant.Payments
                .Where(payment => payment.WeekNumber == currentWeek && payment.IsVerified)
                .Sum(payment => payment.AmountPaid) >= weeklyAmount,
            PaidWeeks = participant.Payments
                .Where(payment => payment.IsVerified)
                .GroupBy(payment => payment.WeekNumber)
                .Where(group => group.Sum(payment => payment.AmountPaid) >= weeklyAmount)
                .Select(group => group.Key)
                .OrderBy(week => week)
                .ToList(),
            Items = participant.Items.Select(MapToItemDto).ToList(),
            PaymentProofs = participant.PaymentProofs
                .OrderByDescending(proof => proof.SubmittedAt)
                .Select(MapToPublicProofDto)
                .ToList()
        };
    }

    private static TandaPaymentProofPublicDto MapToPublicProofDto(TandaPaymentProof proof) => new()
    {
        Id = proof.Id,
        WeekNumber = proof.WeekNumber,
        AmountClaimed = proof.AmountClaimed,
        OcrAmount = proof.OcrAmount,
        DepositDate = proof.DepositDate,
        OcrConfidence = proof.OcrConfidence,
        Status = proof.Status,
        SubmittedAt = proof.SubmittedAt,
        ReviewedAt = proof.ReviewedAt,
        RejectionReason = proof.RejectionReason
    };

    private static TandaPaymentProofAdminDto MapToAdminProofDto(TandaPaymentProof proof) => new()
    {
        Id = proof.Id,
        ParticipantId = proof.ParticipantId,
        TandaId = proof.TandaId,
        ParticipantName = proof.Participant?.Client?.Name ?? "Participante",
        TandaName = proof.Tanda?.Name ?? "Tanda",
        WeekNumber = proof.WeekNumber,
        AmountClaimed = proof.AmountClaimed,
        OcrAmount = proof.OcrAmount,
        DepositDate = proof.DepositDate,
        OcrText = proof.OcrText,
        OcrConfidence = proof.OcrConfidence,
        FileUrl = proof.FileUrl,
        FileType = proof.FileType,
        Status = proof.Status,
        SubmittedAt = proof.SubmittedAt,
        ReviewedAt = proof.ReviewedAt,
        ReviewedBy = proof.ReviewedBy,
        RejectionReason = proof.RejectionReason
    };

    private static int CountPaidInstallments(TandaParticipant participant, Tanda tanda)
    {
        var weeklyAmount = CalculateParticipantWeeklyAmount(participant, tanda);
        return participant.Payments.Where(payment => payment.IsVerified)
            .GroupBy(payment => payment.WeekNumber)
            .Count(group => group.Sum(payment => payment.AmountPaid) >= weeklyAmount);
    }

    private static TandaPaymentDto MapToPaymentDto(TandaPayment payment) => new()
    {
        Id = payment.Id,
        ParticipantId = payment.ParticipantId,
        WeekNumber = payment.WeekNumber,
        AmountPaid = payment.AmountPaid,
        PenaltyPaid = payment.PenaltyPaid,
        PaymentDate = payment.PaymentDate,
        DepositDate = payment.DepositDate,
        OcrAmount = payment.OcrAmount,
        ProofUrl = payment.ProofUrl,
        OcrText = payment.OcrText,
        OcrConfidence = payment.OcrConfidence,
        PaymentMethod = payment.PaymentMethod,
        IsVerified = payment.IsVerified,
        Notes = payment.Notes
    };

    private static TandaProductDto MapToProductDto(TandaProduct product) => new()
    {
        Id = product.Id,
        Name = product.Name,
        BasePrice = product.BasePrice,
        CashPrice = product.CashPrice,
        IsActive = product.IsActive,
        CreatedAt = product.CreatedAt
    };

    private static void ValidateTandaValues(string name, int totalWeeks, decimal weeklyAmount, decimal penaltyAmount)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new InvalidOperationException("La tanda necesita un nombre.");
        if (totalWeeks is < 1 or > 52) throw new InvalidOperationException("La tanda debe tener entre 1 y 52 semanas.");
        if (weeklyAmount <= 0) throw new InvalidOperationException("El abono semanal debe ser mayor a cero.");
        if (penaltyAmount < 0) throw new InvalidOperationException("La penalización no puede ser negativa.");
    }

    private static void ValidateTurn(int turn, int totalWeeks)
    {
        if (turn < 1 || turn > totalWeeks)
            throw new InvalidOperationException($"El lugar debe estar entre 1 y {totalWeeks}.");
    }

    private static void ValidatePayment(int weekNumber, decimal amountPaid, decimal penaltyPaid, Tanda? tanda)
    {
        if (tanda is null) throw new InvalidOperationException("La tanda del participante no existe.");
        ValidateTurn(weekNumber, tanda.TotalWeeks);
        if (amountPaid <= 0) throw new InvalidOperationException("El monto pagado debe ser mayor a cero.");
        if (penaltyPaid < 0) throw new InvalidOperationException("La penalización pagada no puede ser negativa.");
    }

    private static string? CleanOptionalText(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string GenerateAccessToken() =>
        Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");

    private static async Task<string?> DetectImageTypeAsync(Stream stream, CancellationToken cancellationToken)
    {
        var header = new byte[12];
        var read = await stream.ReadAsync(header.AsMemory(0, header.Length), cancellationToken);
        stream.Position = 0;

        if (read >= 3 && header[0] == 0xFF && header[1] == 0xD8 && header[2] == 0xFF)
            return "jpg";
        if (read >= 8 && header.AsSpan(0, 8).SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }))
            return "png";
        if (read >= 12 && header.AsSpan(0, 4).SequenceEqual("RIFF"u8) && header.AsSpan(8, 4).SequenceEqual("WEBP"u8))
            return "webp";
        return null;
    }

    private static bool IsAllowedImage(string contentType, string detectedFileType) =>
        (detectedFileType, contentType.ToLowerInvariant()) switch
        {
            ("jpg", "image/jpeg") => true,
            ("jpg", "image/jpg") => true,
            ("png", "image/png") => true,
            ("webp", "image/webp") => true,
            _ => false
        };

    private static DateTime EnsureUtc(DateTime dateTime) => dateTime.Kind switch
    {
        DateTimeKind.Utc => dateTime,
        DateTimeKind.Local => dateTime.ToUniversalTime(),
        _ => DateTime.SpecifyKind(dateTime, DateTimeKind.Utc)
    };

    private static string NormalizeTandaStatus(string status) =>
        ValidTandaStatuses.First(value => value.Equals(status, StringComparison.OrdinalIgnoreCase));

    private static string NormalizeParticipantStatus(string status) =>
        ValidParticipantStatuses.First(value => value.Equals(status, StringComparison.OrdinalIgnoreCase));

    private static string AnonymizeName(string fullName)
    {
        var parts = fullName.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return "Participante";
        if (parts.Length == 1) return parts[0];
        return $"{parts[0]} {char.ToUpperInvariant(parts[1][0])}.";
    }
}
