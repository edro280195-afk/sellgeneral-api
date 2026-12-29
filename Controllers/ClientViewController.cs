using EntregasApi.Data;
using EntregasApi.DTOs;
using EntregasApi.Hubs;
using EntregasApi.Models;
using EntregasApi.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using System.Text.Json.Serialization;

namespace EntregasApi.Controllers;

[ApiController]
[Route("api/pedido/{accessToken}")]
public class ClientViewController : ControllerBase
{
    private const string CardPaymentsNotConfiguredMessage =
        "Esta tienda aun no tiene pagos con tarjeta configurados. Usa efectivo, transferencia u otro metodo acordado con la tienda.";

    private readonly AppDbContext _db;
    private readonly IHubContext<DeliveryHub> _hub;
    private readonly IPushNotificationService _push;
    private readonly ICamiService _cami;
    private readonly ICurrentTenant _tenant;
    private readonly IConfiguration _config;
    private readonly ILogger<ClientViewController> _logger;

    private readonly ICurrentAccount _currentAccount;

    public ClientViewController(
        AppDbContext db,
        IHubContext<DeliveryHub> hub,
        IPushNotificationService push,
        ICamiService cami,
        ICurrentTenant tenant,
        IConfiguration config,
        ILogger<ClientViewController> logger,
        ICurrentAccount currentAccount)
    {
        _currentAccount = currentAccount;
        _db = db;
        _hub = hub;
        _push = push;
        _cami = cami;
        _tenant = tenant;
        _config = config;
        _logger = logger;
    }

    /// <summary>
    /// ¿El enlace del pedido ya venció para quien lo está usando? El vencimiento
    /// protege el enlace anónimo que circula por WhatsApp, no a la dueña del
    /// pedido: si quien llama tiene sesión y el pedido es de una de sus fichas de
    /// clienta, el pedido sigue siendo suyo aunque el enlace haya vencido. Sin
    /// esto la app le mostraba "Este enlace ha expirado" sobre un pedido que ella
    /// misma ve como activo en su Inicio.
    /// </summary>
    private async Task<bool> IsLinkExpiredAsync(Order order)
    {
        if (order.ExpiresAt >= DateTime.UtcNow) return false;

        var accountId = _currentAccount.IsAuthenticated ? _currentAccount.AccountId : null;
        if (accountId is null || order.ClientId <= 0) return true;

        var isOwner = await _db.Clients.AsNoTracking().IgnoreQueryFilters()
            .AnyAsync(c => c.Id == order.ClientId && c.AccountId == accountId.Value);
        return !isOwner;
    }

    /// <summary>GET /api/pedido/{token} - Vista pública del pedido</summary>
    [HttpGet]
    [EnableRateLimiting(SecurityRateLimitPolicies.PublicTokenRead)]
    public async Task<ActionResult<ClientOrderView>> GetOrder(string accessToken)
    {
        var order = await _db.Orders
            .Include(o => o.Client)
            .Include(o => o.Items)
            .Include(o => o.DeliveryRoute)
            .Include(o => o.Payments)
            .Include(o => o.PaymentReports)
            .Include(o => o.Deliveries).ThenInclude(d => d.Evidences)
            .FirstOrDefaultAsync(o => o.AccessToken == accessToken);

        if (order == null)
            return NotFound("Pedido no encontrado.");

        if (await IsLinkExpiredAsync(order))
            return Gone("Este enlace ha expirado.");

        // Datos del negocio (branding para la experiencia V3)
        var business = await _db.Businesses
            .AsNoTracking()
            .Where(b => b.Id == order.BusinessId)
            .Select(b => new { b.Name, b.Slug, b.LogoUrl, b.MercadoPagoPublicKey })
            .FirstOrDefaultAsync();

        var mercadoPagoPublicKey = business?.MercadoPagoPublicKey;

        var payoutAccounts = await _db.PayoutAccounts
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(account => account.BusinessId == order.BusinessId && account.IsActive)
            .OrderByDescending(account => account.IsDefault)
            .ThenByDescending(account => account.UpdatedAt)
            .ToListAsync();

        // Ubicación del repartidor
        DriverLocationDto? driverLocation = null;
        if (order.DeliveryRoute?.Status == RouteStatus.Active &&
            order.DeliveryRoute.CurrentLatitude.HasValue)
        {
            driverLocation = new DriverLocationDto(
                order.DeliveryRoute.CurrentLatitude.Value,
                order.DeliveryRoute.CurrentLongitude!.Value,
                order.DeliveryRoute.LastLocationUpdate ?? DateTime.UtcNow
            );
        }

        // Info de posición en la ruta
        int? queuePosition = null;
        int? totalDeliveries = null;
        bool isCurrentDelivery = false;
        int? deliveriesAhead = null;

        if (order.DeliveryRouteId.HasValue)
        {
            var delivery = await _db.Deliveries
                .FirstOrDefaultAsync(d => d.OrderId == order.Id && d.DeliveryRouteId == order.DeliveryRouteId);

            if (delivery != null)
            {
                queuePosition = delivery.SortOrder;
                totalDeliveries = await _db.Deliveries
                    .CountAsync(d => d.DeliveryRouteId == order.DeliveryRouteId);

                isCurrentDelivery = delivery.Status == DeliveryStatus.InTransit;

                // Cuántas entregas hay antes de la mía que no se han completado
                deliveriesAhead = await _db.Deliveries
                    .CountAsync(d => d.DeliveryRouteId == order.DeliveryRouteId
                                     && d.SortOrder < delivery.SortOrder
                                     && (d.Status == DeliveryStatus.Pending || d.Status == DeliveryStatus.InTransit));
            }
        }

        // Nombre y teléfono del repartidor: buscamos el Account con rol Driver en
        // este negocio asociado a la ruta activa del pedido. Si no hay ruta, retorna null.
        // (La ruta se identifica por DriverToken, sin FK directa a Account; se toma el
        // chofer Driver del tenant como mejor esfuerzo — se refina cuando se vincule
        // la ruta a una cuenta concreta.)
        string? courierName = null;
        string? courierPhone = null;
        if (order.DeliveryRouteId.HasValue && order.DeliveryRoute != null)
        {
            var driverAccount = await _db.Memberships
                .AsNoTracking()
                .Where(m => m.BusinessId == order.BusinessId && m.Role == MembershipRole.Driver)
                .Join(
                    _db.Accounts.AsNoTracking(),
                    m => m.AccountId,
                    a => a.Id,
                    (m, a) => new { a.DisplayName, a.Phone }
                )
                .FirstOrDefaultAsync();

            courierName = driverAccount?.DisplayName ?? order.DeliveryRoute.Name;
            courierPhone = driverAccount?.Phone;
        }

        // Evaluación previa del pedido (si la clienta ya calificó)
        // Nota: la deserialización de Reasons se hace en memoria (no en el expression tree de EF).
        var rawRating = await _db.OrderRatings
            .AsNoTracking()
            .Where(r => r.OrderId == order.Id)
            .Select(r => new { r.Id, r.Stars, r.Reasons, r.Comment, r.CreatedAt })
            .FirstOrDefaultAsync();

        OrderRatingDto? existingRating = rawRating is null ? null : new OrderRatingDto(
            rawRating.Id,
            rawRating.Stars,
            rawRating.Reasons is not null
                ? System.Text.Json.JsonSerializer.Deserialize<List<string>>(rawRating.Reasons)
                : null,
            rawRating.Comment,
            rawRating.CreatedAt
        );

        // Determinar el status real para la clienta
        var clientStatus = order.Status.ToString();
        if (order.DeliveryRouteId.HasValue)
        {
            var myDelivery = await _db.Deliveries
                .FirstOrDefaultAsync(d => d.OrderId == order.Id && d.DeliveryRouteId == order.DeliveryRouteId);
            if (myDelivery?.Status == DeliveryStatus.InTransit)
            {
                clientStatus = "InTransit"; // Repartidor viene hacia esta clienta
            }
        }

        // El intento de entrega más reciente (puede ser de una ruta anterior si el
        // pedido está esperando reintento): ahí vive la firma/evidencia/motivo de falla.
        var latestDelivery = order.Deliveries?.OrderByDescending(d => d.Id).FirstOrDefault();

        // --- LIMPIEZA DE TIPO DE CLIENTA ---
        string finalType = "Nueva";
        if (order.Client != null && !string.IsNullOrEmpty(order.Client.Type) && order.Client.Type != "None")
        {
            finalType = order.Client.Type;
        }

        return Ok(new ClientOrderView(
            ClientId: order.ClientId,
            ClientName: order.Client?.Name ?? "Cliente",
            Items: order.Items.Select(i => new OrderItemDto(
                i.Id, i.ProductName, i.Quantity, i.UnitPrice, i.LineTotal
            )).ToList(),
            Subtotal: order.Subtotal,
            ShippingCost: order.ShippingCost,
            Total: order.Total,
            Status: clientStatus,
            EstimatedArrival: null,
            DriverLocation: driverLocation,
            QueuePosition: queuePosition,
            TotalDeliveries: totalDeliveries,
            IsCurrentDelivery: isCurrentDelivery,
            DeliveriesAhead: deliveriesAhead,

            ClientLatitude: order.Client?.Latitude,
            ClientLongitude: order.Client?.Longitude,
            ClientAddress: order.Client?.Address,
            CreatedAt: order.CreatedAt,
            Type: finalType,
            AdvancePayment: order.AdvancePayment,
            Payments: (order.Payments ?? new List<OrderPayment>())
                .Select(p => new OrderPaymentDto(p.Id, p.OrderId, p.Amount, p.Method, p.Date, p.RegisteredBy, p.Notes)).ToList(),
            AmountPaid: order.AmountPaid,
            BalanceDue: order.BalanceDue,
            ClientPoints: order.Client?.CurrentPoints ?? 0,
            DeliveryInstructions: order.DeliveryInstructions,
            ExpiresAt: order.ExpiresAt,
            ScheduledDeliveryDate: order.ScheduledDeliveryDate,
            EvidenceUrls: latestDelivery?.Evidences?
                .Where(e => e.Type == EvidenceType.DeliveryProof)
                .Select(e => e.ImagePath).ToList(),
            SignatureSvg: latestDelivery?.SignatureSvg,
            SignedByName: latestDelivery?.SignedByName,
            SignedAt: latestDelivery?.SignedAt,
            FailureReason: latestDelivery?.FailureReason,
            DeliveredAt: latestDelivery?.DeliveredAt,
            NonDeliveryEvidenceUrls: latestDelivery?.Evidences?
                .Where(e => e.Type == EvidenceType.NonDeliveryProof)
                .Select(e => e.ImagePath).ToList(),
            MercadoPagoPublicKey: mercadoPagoPublicKey,
            BusinessName: business?.Name,
            BusinessLogoUrl: business?.LogoUrl,
            CourierName: courierName,
            CourierPhone: courierPhone,
            Rating: existingRating,
            OrderId: order.Id,
            OrderType: order.OrderType.ToString(),
            ItemsQuantity: order.Items.Sum(i => i.Quantity),
            PaymentAccounts: payoutAccounts.Select(PublicPayoutAccountMapper.ToDto).ToList(),
            PaymentReports: (order.PaymentReports ?? new List<OrderPaymentReport>())
                .OrderByDescending(r => r.CreatedAt)
                .Select(r => new OrderPaymentReportDto(
                    r.Id, r.OrderId, r.Amount, r.Method, r.Reference, r.Notes,
                    r.ProofImageUrl, r.Status.ToString(), r.CreatedAt, r.ReviewedAt, r.RejectionReason))
                .ToList(),
            DeliveryTime: order.DeliveryTime,
            ClientPhone: order.Client?.Phone,
            BusinessSlug: business?.Slug
        ));
    }

    /// <summary>
    /// POST /api/pedido/{token}/rating — La clienta evalúa su experiencia de entrega.
    /// Idempotente: si ya existe una evaluación para este pedido, se actualiza.
    /// Solo se permite evaluar pedidos en estado Delivered.
    /// </summary>
    [HttpPost("rating")]
    [AllowAnonymous]
    [EnableRateLimiting(SecurityRateLimitPolicies.PublicTokenWrite)]
    public async Task<ActionResult<OrderRatingDto>> SubmitRating(
        string accessToken,
        [FromBody] SubmitOrderRatingRequest req)
    {
        var order = await _db.Orders
            .AsNoTracking()
            .FirstOrDefaultAsync(o => o.AccessToken == accessToken);

        if (order == null)
            return NotFound(new { message = "Pedido no encontrado." });

        if (await IsLinkExpiredAsync(order))
            return StatusCode(410, new { message = "Este enlace ha expirado." });

        // Solo se puede calificar un pedido entregado
        if (order.Status != Models.OrderStatus.Delivered)
            return BadRequest(new { message = "Solo puedes evaluar pedidos que ya fueron entregados." });

        // Idempotente: buscar evaluación existente
        var existing = await _db.OrderRatings
            .FirstOrDefaultAsync(r => r.OrderId == order.Id);

        string? reasonsJson = req.Reasons is { Count: > 0 }
            ? System.Text.Json.JsonSerializer.Serialize(req.Reasons)
            : null;

        if (existing is not null)
        {
            existing.Stars = req.Stars;
            existing.Reasons = reasonsJson;
            existing.Comment = req.Comment?.Trim();
        }
        else
        {
            existing = new Models.OrderRating
            {
                BusinessId = order.BusinessId,
                OrderId = order.Id,
                Stars = req.Stars,
                Reasons = reasonsJson,
                Comment = req.Comment?.Trim(),
                CreatedAt = DateTime.UtcNow
            };
            _db.OrderRatings.Add(existing);
        }

        await _db.SaveChangesAsync();

        var dto = new OrderRatingDto(
            existing.Id,
            existing.Stars,
            req.Reasons,
            existing.Comment,
            existing.CreatedAt
        );

        return Ok(dto);
    }

    [HttpGet("cami-greeting")]
    [EnableRateLimiting(SecurityRateLimitPolicies.PublicTokenWrite)]
    public async Task<ActionResult<CamiGreetingResponse>> GetCamiGreeting(string accessToken)
    {
        var order = await _db.Orders
            .Include(o => o.Client)
            .Include(o => o.Items)
            .Include(o => o.Payments)
            .FirstOrDefaultAsync(o => o.AccessToken == accessToken);

        if (order == null) return NotFound("Pedido no encontrado.");

        var response = await _cami.GetProactiveGreetingAsync(order);
        return Ok(response);
    }

    /// <summary>POST /api/pedido/{token}/confirm - La clienta confirma su pedido</summary>
    [HttpPost("confirm")]
    [AllowAnonymous] // Cualquier clienta con el link puede hacerlo
    [EnableRateLimiting(SecurityRateLimitPolicies.PublicTokenWrite)]
    public async Task<IActionResult> ConfirmOrder(string accessToken)
    {
        var order = await _db.Orders
            .Include(o => o.Client)
            .FirstOrDefaultAsync(o => o.AccessToken == accessToken);

        if (order == null) return NotFound(new { message = "Pedido no encontrado." });
        if (await IsLinkExpiredAsync(order)) return StatusCode(410, new { message = "Este enlace ha expirado." });

        // Solo se puede confirmar si estaba Pendiente o Pospuesto
        if (order.Status == Models.OrderStatus.Pending || order.Status == Models.OrderStatus.Postponed)
        {
            order.Status = Models.OrderStatus.Confirmed;
            await _db.SaveChangesAsync();

            await _hub.Clients.Group(SignalRGroupNames.Admins(_tenant.ActiveBusinessId)).SendAsync("OrderConfirmed", new
            {
                OrderId = order.Id,
                ClientName = order.Client?.Name ?? "Clienta",
                NewStatus = "Confirmed"
            });

            // 🔔 Aviso a la vendedora: dueña y administradoras de ESTE negocio.
            // Nunca a la clienta ni a otro negocio; un fallo del push no revierte la confirmación.
            try
            {
                await _push.SendNotificationToBusinessOwnersAsync(
                    order.BusinessId,
                    "💖 ¡Pedido Confirmado!",
                    $"{order.Client?.Name ?? "Una clienta"} ha confirmado su pedido #{DisplayNumber(order)}. ¡A darle!",
                    url: $"/orders/detail/{order.Id}",
                    tag: "order-confirmed");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "No pude avisar a la vendedora de la confirmación del pedido {OrderId}.", order.Id);
            }

            return Ok(new { message = "¡Pedido confirmado exitosamente! 💖" });
        }

        return BadRequest(new { message = $"El pedido ya se encuentra en estado: {order.Status}" });
    }

    // ═══════════════════════════════════════════
    //  CHAT CLIENTA ↔️ CHOFER
    // ═══════════════════════════════════════════

    [HttpGet("chat")]
    [AllowAnonymous]
    [EnableRateLimiting(SecurityRateLimitPolicies.PublicTokenRead)]
    public async Task<IActionResult> GetChat(string accessToken)
    {
        var order = await _db.Orders.FirstOrDefaultAsync(o => o.AccessToken == accessToken);
        if (order == null) return NotFound("Pedido no encontrado.");

        // Intentamos obtener el delivery asociado para filtrar los mensajes
        var delivery = await _db.Deliveries.FirstOrDefaultAsync(d => d.OrderId == order.Id);

        // Solo mensajes de ESTA entrega — nunca "toda la ruta". El filtro
        // anterior (`DeliveryRouteId == order.DeliveryRouteId` sin exigir
        // DeliveryId) devolvía también el chat de OTRAS clientas en la
        // misma ruta y el chat interno chofer↔admin (DeliveryId null,
        // ver RoutesController.SendAdminMessage) a cualquiera con el token
        // de un solo pedido. `order.DeliveryRouteId` y el `Delivery` de la
        // orden siempre se crean juntos (RoutesController.AddOrderToRoute/
        // Recompose), así que si hay ruta asignada, `delivery` no es null;
        // si todavía no hay delivery, no hay nada que mostrarle a la
        // clienta (el chat siempre es por entrega, nunca a nivel ruta).
        if (delivery == null) return Ok(Array.Empty<object>());

        var msgs = await _db.ChatMessages
            .Where(m => m.DeliveryId == delivery.Id)
            .OrderBy(m => m.Timestamp)
            .Select(m => new {
                id = m.Id,
                deliveryRouteId = m.DeliveryRouteId,
                deliveryId = m.DeliveryId,
                sender = m.Sender,
                text = m.Text,
                timestamp = m.Timestamp
            })
            .ToListAsync();

        return Ok(msgs);
    }

    [HttpPost("chat")]
    [AllowAnonymous]
    [EnableRateLimiting(SecurityRateLimitPolicies.PublicTokenWrite)]
    public async Task<IActionResult> SendMessage(string accessToken, [FromBody] SendMessageRequest req)
    {
        var text = req.Text?.Trim();
        if (string.IsNullOrWhiteSpace(text) || text.Length > 500)
        {
            return BadRequest(new { message = "El mensaje debe tener entre 1 y 500 caracteres." });
        }

        var order = await _db.Orders.FirstOrDefaultAsync(o => o.AccessToken == accessToken);
        if (order == null) return NotFound("Pedido no encontrado.");

        var delivery = await _db.Deliveries.FirstOrDefaultAsync(d => d.OrderId == order.Id);

        var msg = new ChatMessage
        {
            DeliveryRouteId = order.DeliveryRouteId,
            DeliveryId = delivery?.Id,
            Sender = "Client",
            Text = text,
            Timestamp = DateTime.UtcNow
        };

        _db.ChatMessages.Add(msg);
        await _db.SaveChangesAsync();

        var msgDto = new
        {
            id = msg.Id,
            deliveryRouteId = msg.DeliveryRouteId,
            deliveryId = msg.DeliveryId,
            sender = msg.Sender,
            text = msg.Text,
            timestamp = msg.Timestamp
        };

        // Notificamos a los Administradores (Siempre)
        await _hub.Clients.Group(SignalRGroupNames.Admins(_tenant.ActiveBusinessId))
            .SendAsync("ReceiveClientChatMessage", msgDto);

        // Si hay una ruta activa, notificamos al repartidor
        if (order.DeliveryRouteId.HasValue)
        {
            var route = await _db.DeliveryRoutes.FindAsync(order.DeliveryRouteId.Value);
            if (route != null)
            {
                await _hub.Clients.Group(SignalRGroupNames.Route(_tenant.ActiveBusinessId, route.DriverToken))
                    .SendAsync("ReceiveClientChatMessage", msgDto);
            }
        }

        return Ok(msgDto);
    }
    /// <summary>PATCH /api/pedido/{token}/instructions - Actualiza las instrucciones de entrega</summary>
    [HttpPatch("instructions")]
    [AllowAnonymous]
    [EnableRateLimiting(SecurityRateLimitPolicies.PublicTokenWrite)]
    public async Task<IActionResult> UpdateInstructions(string accessToken, [FromBody] UpdateInstructionsRequest req)
    {
        var instructions = req.Instructions?.Trim();
        if (instructions is { Length: > 1000 })
        {
            return BadRequest(new { message = "Las instrucciones no pueden exceder 1000 caracteres." });
        }

        var order = await _db.Orders.FirstOrDefaultAsync(o => o.AccessToken == accessToken);
        if (order == null) return NotFound(new { message = "Pedido no encontrado." });
        if (await IsLinkExpiredAsync(order)) return StatusCode(410, new { message = "Este enlace ha expirado." });

        order.DeliveryInstructions = instructions;
        await _db.SaveChangesAsync();

        return Ok(new { message = "Instrucciones actualizadas." });
    }

    /// <summary>POST /api/pedido/{token}/payment/card - La clienta paga con tarjeta via Mercado Pago</summary>
    [HttpPost("payment/card")]
    [AllowAnonymous]
    [EnableRateLimiting(SecurityRateLimitPolicies.PublicTokenWrite)]
    public async Task<ActionResult<CardPaymentResultDto>> PayWithCard(
        string accessToken,
        [FromBody] CardPaymentRequest req,
        [FromServices] IHttpClientFactory httpClientFactory)
    {
        if (string.IsNullOrWhiteSpace(req.CardToken) ||
            string.IsNullOrWhiteSpace(req.PaymentMethodId) ||
            req.Installments < 1)
        {
            return BadRequest(new { message = "Datos de pago incompletos." });
        }

        var order = await _db.Orders
            .Include(o => o.Payments)
            .Include(o => o.Client)
            .FirstOrDefaultAsync(o => o.AccessToken == accessToken);

        if (order == null) return NotFound(new { message = "Pedido no encontrado." });
        if (order.ExpiresAt < DateTime.UtcNow) return StatusCode(410, new { message = "Este enlace ha expirado." });

        var balanceDue = order.BalanceDue;
        if (balanceDue <= 0)
        {
            return BadRequest(new { message = "Este pedido ya esta liquidado." });
        }

        var business = await _db.Businesses
            .AsNoTracking()
            .FirstOrDefaultAsync(b => b.Id == order.BusinessId);
        if (business is null ||
            string.IsNullOrWhiteSpace(business.MercadoPagoAccessToken) ||
            string.IsNullOrWhiteSpace(business.MercadoPagoPublicKey))
        {
            return StatusCode(StatusCodes.Status409Conflict, new { message = CardPaymentsNotConfiguredMessage });
        }

        var idempotencyKey = Guid.NewGuid().ToString();

        using var httpClient = httpClientFactory.CreateClient();
        httpClient.DefaultRequestHeaders.Add("Authorization", $"Bearer {business.MercadoPagoAccessToken}");
        httpClient.DefaultRequestHeaders.Add("X-Idempotency-Key", idempotencyKey);

        long? issuerId = long.TryParse(req.IssuerId, out var parsed) ? parsed : null;
        var paymentBody = new
        {
            transaction_amount = balanceDue,
            token = req.CardToken,
            description = $"Pedido #{order.Id} - {business.Name}",
            installments = req.Installments,
            payment_method_id = req.PaymentMethodId,
            issuer_id = issuerId,
            payer = new { email = $"pagos+business-{business.Id}@sellgeneral.app" },
            external_reference = $"order_{order.Id}",
            notification_url = BuildTenantPaymentWebhookUrl(business.Id),
            metadata = new { order_id = order.Id, business_id = business.Id, type = "order_payment" }
        };

        HttpResponseMessage httpResponse;
        try
        {
            httpResponse = await httpClient.PostAsJsonAsync("https://api.mercadopago.com/v1/payments", paymentBody);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[MercadoPago] Error de red al procesar pago de pedido {OrderId}", order.Id);
            return StatusCode(502, new { message = "No se pudo conectar con Mercado Pago. Intenta de nuevo." });
        }

        var rawBody = await httpResponse.Content.ReadAsStringAsync();
        _logger.LogInformation(
            "[MercadoPago] Respuesta HTTP {StatusCode} para pago de pedido {OrderId}",
            (int)httpResponse.StatusCode,
            order.Id);

        if (!httpResponse.IsSuccessStatusCode)
        {
            return StatusCode(502, new { message = ReadMercadoPagoError(rawBody) });
        }

        MpPaymentApiResponse? mpResult;
        try
        {
            mpResult = System.Text.Json.JsonSerializer.Deserialize<MpPaymentApiResponse>(
                rawBody,
                new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch
        {
            return StatusCode(502, new { message = "Respuesta inesperada de Mercado Pago." });
        }

        if (mpResult == null)
        {
            return StatusCode(502, new { message = "Error al procesar la respuesta de Mercado Pago." });
        }

        if (mpResult.Status is "approved" or "in_process")
        {
            var payment = new OrderPayment
            {
                BusinessId = order.BusinessId,
                OrderId = order.Id,
                Amount = balanceDue,
                Method = "Tarjeta",
                RegisteredBy = "Cliente",
                Notes = $"MP#{mpResult.Id} | {mpResult.StatusDetail}"
            };
            _db.OrderPayments.Add(payment);

            if (mpResult.Status == "approved" &&
                order.Status is Models.OrderStatus.Pending or
                               Models.OrderStatus.Postponed or
                               Models.OrderStatus.Confirmed)
            {
                order.Status = Models.OrderStatus.Confirmed;
            }

            await _db.SaveChangesAsync();

            await _hub.Clients.Group(SignalRGroupNames.Admins(order.BusinessId)).SendAsync("DeliveryUpdate", new
            {
                OrderId = order.Id,
                Status = order.Status.ToString(),
                ChangeType = "card_payment",
                ClientName = order.Client?.Name,
                AmountPaid = balanceDue
            });

            var clientName = order.Client?.Name ?? "Clienta";
            try
            {
                await _push.SendNotificationToBusinessOwnersAsync(
                    order.BusinessId,
                    $"Pago con tarjeta: {clientName}",
                    $"Pedido #{DisplayNumber(order)} liquidado por ${balanceDue:F2}.",
                    url: $"/orders/detail/{order.Id}",
                    tag: "card-payment");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "No pude avisar a la vendedora del pago con tarjeta del pedido {OrderId}.", order.Id);
            }
        }

        var message = mpResult.Status switch
        {
            "approved"   => "Pago aprobado con exito.",
            "in_process" => "Tu pago esta en revision. Recibiras confirmacion pronto.",
            "pending"    => "Pago pendiente de confirmacion.",
            "rejected"   => GetRejectionMessage(mpResult.StatusDetail),
            _            => "No se pudo procesar el pago. Intenta con otra tarjeta."
        };

        return Ok(new CardPaymentResultDto(mpResult.Status, mpResult.StatusDetail, balanceDue, message, mpResult.Id));
    }

    /// <summary>POST /api/pedido/{token}/payment/report - La clienta avisa que realizó transferencia/depósito con comprobante opcional</summary>
    [HttpPost("payment/report")]
    [AllowAnonymous]
    [EnableRateLimiting(SecurityRateLimitPolicies.PublicTokenWrite)]
    [RequestSizeLimit(8_000_000)]
    [Consumes("multipart/form-data")]
    public async Task<ActionResult<OrderPaymentReportDto>> ReportPayment(
        string accessToken,
        [FromForm] string method,
        [FromForm] decimal? amount,
        [FromForm] string? reference,
        [FromForm] string? notes,
        [FromForm] IFormFile? file,
        [FromServices] ICloudinaryService cloudinary)
    {
        var order = await _db.Orders
            .Include(o => o.Payments)
            .Include(o => o.Client)
            .FirstOrDefaultAsync(o => o.AccessToken == accessToken);

        if (order == null) return NotFound(new { message = "Pedido no encontrado." });
        if (await IsLinkExpiredAsync(order)) return StatusCode(410, new { message = "Este enlace ha expirado." });
        if (order.Status == Models.OrderStatus.Canceled || order.BalanceDue <= 0m)
            return BadRequest(new { message = "Este pedido ya no tiene saldo pendiente por reportar." });

        var reportedAmount = amount is > 0m
            ? Math.Round(amount.Value, 2, MidpointRounding.AwayFromZero)
            : Math.Round(order.BalanceDue, 2, MidpointRounding.AwayFromZero);
        if (reportedAmount <= 0m)
            return BadRequest(new { message = "Indica un monto válido." });

        var cleanMethod = string.IsNullOrWhiteSpace(method) ? "Transferencia" : method.Trim();
        if (cleanMethod.Length > 50) cleanMethod = cleanMethod[..50];

        string? proofUrl = null;
        if (file is { Length: > 0 })
        {
            if (file.Length > 8_000_000)
                return BadRequest(new { message = "La imagen del comprobante no puede superar 8 MB." });

            try
            {
                await using var stream = file.OpenReadStream();
                proofUrl = await cloudinary.UploadAsync(stream, file.FileName, "order-payment-proofs");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[PaymentReport] Error subiendo comprobante del pedido {OrderId}", order.Id);
                return StatusCode(500, new { message = "No se pudo guardar la foto del comprobante. Intenta de nuevo." });
            }
        }

        var report = new OrderPaymentReport
        {
            BusinessId = order.BusinessId,
            OrderId = order.Id,
            Amount = reportedAmount,
            Method = cleanMethod,
            Reference = string.IsNullOrWhiteSpace(reference) ? null : reference.Trim()[..Math.Min(120, reference.Trim().Length)],
            Notes = string.IsNullOrWhiteSpace(notes) ? null : notes.Trim()[..Math.Min(500, notes.Trim().Length)],
            ProofImageUrl = proofUrl,
            Status = PaymentReportStatus.Pending,
            CreatedAt = DateTime.UtcNow
        };

        _db.OrderPaymentReports.Add(report);
        await _db.SaveChangesAsync();

        var clientName = order.Client?.Name ?? "Clienta";
        await _hub.Clients.Group(SignalRGroupNames.Admins(order.BusinessId)).SendAsync("DeliveryUpdate", new
        {
            OrderId = order.Id,
            Status = order.Status.ToString(),
            ChangeType = "payment_report",
            ClientName = clientName,
            AmountPaid = reportedAmount
        });

        try
        {
            await _push.SendNotificationToBusinessOwnersAsync(
                order.BusinessId,
                $"💸 Pago reportado: ${reportedAmount:N2} ({clientName})",
                $"Pedido #{DisplayNumber(order)} ({cleanMethod}). Revisa y confirma de recibido.",
                url: $"/admin/orders?focusOrder={order.Id}",
                tag: "payment-report");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "No pude avisar a la vendedora del pago reportado en pedido {OrderId}.", order.Id);
        }

        return Ok(new OrderPaymentReportDto(
            report.Id, report.OrderId, report.Amount, report.Method, report.Reference,
            report.Notes, report.ProofImageUrl, report.Status.ToString(),
            report.CreatedAt, report.ReviewedAt, report.RejectionReason));
    }

    /// <summary>
    /// Número que la vendedora ve en su lista ("Pedido #851"): el consecutivo del
    /// negocio, o el id interno si el pedido es anterior a la numeración por negocio.
    /// </summary>
    private static int DisplayNumber(Order order) => order.OrderNumber > 0 ? order.OrderNumber : order.Id;

    private string BuildTenantPaymentWebhookUrl(int businessId)
    {
        var configuredBaseUrl = _config["App:BackendUrl"]?.TrimEnd('/');
        var baseUrl = string.IsNullOrWhiteSpace(configuredBaseUrl)
            ? $"{Request.Scheme}://{Request.Host}{Request.PathBase}"
            : configuredBaseUrl;

        return $"{baseUrl}/api/payments/webhook?businessId={businessId}";
    }

    private static string ReadMercadoPagoError(string rawBody)
    {
        var mpErrorMsg = "Error al procesar el pago con Mercado Pago.";
        try
        {
            var errDoc = System.Text.Json.JsonDocument.Parse(rawBody);
            if (errDoc.RootElement.TryGetProperty("message", out var msgEl))
            {
                mpErrorMsg = msgEl.GetString() ?? mpErrorMsg;
            }

            if (errDoc.RootElement.TryGetProperty("cause", out var causeEl) && causeEl.GetArrayLength() > 0)
            {
                var desc = causeEl[0].TryGetProperty("description", out var d) ? d.GetString() : null;
                if (!string.IsNullOrEmpty(desc)) mpErrorMsg = desc;
            }
        }
        catch
        {
            // Mantener mensaje generico si Mercado Pago responde algo no JSON.
        }

        return mpErrorMsg;
    }

    private static string GetRejectionMessage(string statusDetail) => statusDetail switch
    {
        "cc_rejected_insufficient_amount" => "Fondos insuficientes. Verifica tu saldo.",
        "cc_rejected_bad_filled_card_number" => "Numero de tarjeta incorrecto.",
        "cc_rejected_bad_filled_date" => "Fecha de vencimiento incorrecta.",
        "cc_rejected_bad_filled_security_code" => "Codigo de seguridad incorrecto.",
        "cc_rejected_blacklist" => "Tarjeta no autorizada. Intenta con otra.",
        "cc_rejected_call_for_authorize" => "Tu banco requiere autorizacion. Llama a tu banco.",
        "cc_rejected_card_disabled" => "Tarjeta deshabilitada. Comunicate con tu banco.",
        "cc_rejected_duplicated_payment" => "Pago duplicado detectado.",
        _ => "Pago rechazado. Intenta con otra tarjeta o metodo de pago."
    };

    private ObjectResult Gone(string message)
    {
        return StatusCode(410, new { message });
    }

    private sealed class MpPaymentApiResponse
    {
        [JsonPropertyName("id")]
        public long Id { get; set; }

        [JsonPropertyName("status")]
        public string Status { get; set; } = "";

        [JsonPropertyName("status_detail")]
        public string StatusDetail { get; set; } = "";
    }
}
