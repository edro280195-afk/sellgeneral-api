using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using EntregasApi.DTOs;
using EntregasApi.Services;
using EntregasApi.Data;
using EntregasApi.Hubs;
using EntregasApi.Models;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace EntregasApi.Controllers;

[ApiController]
[Route("api/public-tanda")]
[AllowAnonymous]
public class PublicTandaController : ControllerBase
{
    private const string CardPaymentsNotConfiguredMessage =
        "Esta tienda aun no tiene pagos con tarjeta configurados. Usa efectivo, transferencia u otro metodo acordado con la tienda.";

    private readonly ITandaService _tandaService;
    private readonly AppDbContext _db;
    private readonly IConfiguration _config;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IHubContext<DeliveryHub> _hub;
    private readonly IPushNotificationService _push;
    private readonly ILogger<PublicTandaController>? _logger;

    public PublicTandaController(
        ITandaService tandaService,
        AppDbContext db,
        IConfiguration config,
        IHttpClientFactory httpClientFactory,
        IHubContext<DeliveryHub> hub,
        IPushNotificationService push,
        ILogger<PublicTandaController>? logger = null)
    {
        _tandaService = tandaService;
        _db = db;
        _config = config;
        _httpClientFactory = httpClientFactory;
        _hub = hub;
        _push = push;
        _logger = logger;
    }

    [HttpGet("{token}")]
    [EnableRateLimiting(SecurityRateLimitPolicies.PublicTokenRead)]
    public async Task<IActionResult> GetTandaByToken(string token, CancellationToken cancellationToken)
    {
        try
        {
            var tanda = await _tandaService.GetTandaByTokenAsync(token, cancellationToken);

            if (tanda == null)
            {
                return NotFound(new { message = "Tanda no encontrada o enlace inválido." });
            }

            return Ok(tanda);
        }
        catch (Exception)
        {
            return BadRequest(new { message = "No se pudo consultar la tanda." });
        }
    }

    [HttpPost("{token}/payment-proofs")]
    [EnableRateLimiting(SecurityRateLimitPolicies.PublicTokenWrite)]
    [RequestSizeLimit(8_000_000)]
    [Consumes("multipart/form-data")]
    public async Task<IActionResult> UploadPaymentProof(
        string token,
        [FromForm] int weekNumber,
        [FromForm] decimal? amountClaimed,
        [FromForm] IFormFile? file,
        CancellationToken cancellationToken)
    {
        if (file is null || file.Length == 0)
            return BadRequest(new { message = "Selecciona la foto de tu comprobante." });
        if (file.Length > 8_000_000)
            return BadRequest(new { message = "La imagen no puede superar 8 MB." });

        try
        {
            await using var stream = file.OpenReadStream();
            var result = await _tandaService.UploadPaymentProofAsync(
                token,
                weekNumber,
                amountClaimed ?? 0,
                stream,
                file.FileName,
                file.ContentType,
                cancellationToken);

            try
            {
                await _hub.Clients.Group(SignalRGroupNames.Admins(result.BusinessId)).SendAsync("TandaPaymentProofSubmitted", new
                {
                    result.Proof.Id,
                    result.TandaId,
                    result.ParticipantName,
                    result.Proof.WeekNumber,
                    result.Proof.AmountClaimed
                }, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "No se pudo notificar por SignalR el comprobante de tanda {TandaId}.", result.TandaId);
            }

            try
            {
                await _push.SendNotificationToBusinessOwnersAsync(
                    result.BusinessId,
                    "Nuevo comprobante de tanda",
                    $"{result.ParticipantName} envió su comprobante de la semana {result.Proof.WeekNumber}.",
                    url: $"/admin/tandas/{result.TandaId}",
                    tag: "tanda-payment-proof");
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "No se pudo enviar push a dueñas por comprobante de tanda {TandaId}.", result.TandaId);
            }

            return Ok(result);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
        catch (Exception)
        {
            return StatusCode(500, new { message = "No se pudo recibir el comprobante." });
        }
    }

    /// <summary>
    /// GET /tanda-view/{token} - Atiende el enlace público directo de la tanda.
    /// Si existe wwwroot/index.html, sirve el SPA Angular.
    /// </summary>
    [HttpGet("/tanda-view/{token}")]
    [AllowAnonymous]
    public async Task<IActionResult> ServeTandaWebPage(string token, CancellationToken cancellationToken)
    {
        var indexPath = Path.Combine(Directory.GetCurrentDirectory(), "wwwroot", "index.html");
        if (System.IO.File.Exists(indexPath))
        {
            return PhysicalFile(indexPath, "text/html");
        }

        var tanda = await _tandaService.GetTandaByTokenAsync(token, cancellationToken);
        if (tanda == null)
        {
            return Content(@"<!DOCTYPE html>
<html lang=""es"">
<head>
    <meta charset=""UTF-8"">
    <meta name=""viewport"" content=""width=device-width, initial-scale=1.0"">
    <title>Tanda No Encontrada</title>
    <script src=""https://cdn.tailwindcss.com""></script>
</head>
<body class=""bg-pink-50 min-h-screen flex items-center justify-center font-sans p-4"">
    <div class=""bg-white p-8 rounded-3xl shadow-xl max-w-sm text-center border border-pink-100"">
        <div class=""w-16 h-16 mx-auto mb-4 rounded-2xl bg-pink-100 text-pink-600 flex items-center justify-center"" aria-hidden=""true""><svg class=""w-8 h-8"" viewBox=""0 0 24 24"" fill=""none"" stroke=""currentColor"" stroke-width=""2"" stroke-linecap=""round"" stroke-linejoin=""round""><circle cx=""11"" cy=""11"" r=""8""/><path d=""m21 21-4.35-4.35""/></svg></div>
        <h2 class=""text-2xl font-black text-pink-900 mb-2"">Tanda no encontrada</h2>
        <p class=""text-pink-600 text-sm"">Verifica que el enlace sea correcto o solicita uno nuevo a tu vendedora.</p>
    </div>
</body>
</html>", "text/html");
        }

        var participantsHtml = string.Join("", tanda.Participants.Select(p => $@"
            <div class=""flex items-center justify-between p-3.5 rounded-2xl {(p.IsWinnerThisWeek ? "bg-pink-50 border-2 border-pink-300" : "bg-stone-50 border border-stone-100")}"">
                <div class=""flex items-center gap-3"">
                    <span class=""w-8 h-8 rounded-full {(p.IsWinnerThisWeek ? "bg-pink-600 text-white shadow-md shadow-pink-200" : "bg-pink-100 text-pink-700")} flex items-center justify-center text-xs font-black"">#{p.AssignedTurn}</span>
                    <div>
                        <p class=""text-sm font-black text-pink-950 leading-none mb-1"">{p.Name}</p>
                        {(p.WeeklyAmount.HasValue ? $"<p class=\"text-[10px] text-pink-500 font-bold\">${p.WeeklyAmount:N2} MXN / sem</p>" : "")}
                    </div>
                </div>
                <span class=""px-3 py-1 rounded-full text-xs font-black {(p.HasPaidCurrentWeek ? "bg-emerald-100 text-emerald-700" : "bg-amber-100 text-amber-700")}"">
                    {(p.HasPaidCurrentWeek ? "Pagado" : "Pendiente")}
                </span>
            </div>"));

        return Content($@"<!DOCTYPE html>
<html lang=""es"">
<head>
    <meta charset=""UTF-8"">
    <meta name=""viewport"" content=""width=device-width, initial-scale=1.0"">
    <title>{tanda.Name} - Neni's App</title>
    <script src=""https://cdn.tailwindcss.com""></script>
</head>
<body class=""bg-gradient-to-b from-pink-50 via-rose-50 to-purple-50 min-h-screen text-stone-800 p-4 sm:p-6"">
    <div class=""max-w-md mx-auto pt-6 space-y-6"">
        <div class=""text-center"">
            <div class=""w-14 h-14 mx-auto mb-3 rounded-2xl bg-pink-100 text-pink-600 flex items-center justify-center"" aria-hidden=""true""><svg class=""w-7 h-7"" viewBox=""0 0 24 24"" fill=""none"" stroke=""currentColor"" stroke-width=""2"" stroke-linecap=""round"" stroke-linejoin=""round""><path d=""m17 2 4 4-4 4""/><path d=""M3 11v-1a4 4 0 0 1 4-4h14""/><path d=""m7 22-4-4 4-4""/><path d=""M21 13v1a4 4 0 0 1-4 4H3""/></svg></div>
            <h1 class=""text-3xl font-black text-pink-600 tracking-tight mb-1"">{tanda.Name}</h1>
            <p class=""text-rose-500 font-medium text-sm"">¡Creciendo juntas en grupo!</p>
        </div>
        <div class=""bg-white/90 rounded-[2.5rem] p-6 shadow-xl border border-pink-100 text-center space-y-3"">
            <p class=""text-[10px] font-black text-pink-400 uppercase tracking-widest"">Estado de la Tanda</p>
            <div class=""text-4xl font-black text-pink-950"">Semana {tanda.CurrentWeek} de {tanda.TotalWeeks}</div>
            <div class=""bg-pink-100/60 px-4 py-2 rounded-2xl inline-block text-xs font-black text-pink-700 border border-pink-200"">
                Abono Semanal: ${tanda.WeeklyAmount:N2} MXN
            </div>
        </div>
        <div class=""bg-white/90 rounded-[2.5rem] p-6 shadow-xl border border-pink-100 space-y-3"">
            <h3 class=""text-xs font-black text-pink-400 uppercase tracking-widest mb-3"">Turnos del Grupo</h3>
            <div class=""space-y-2"">{participantsHtml}</div>
        </div>
    </div>
</body>
</html>", "text/html");
    }

    [HttpPost("{token}/payment/card")]
    [EnableRateLimiting(SecurityRateLimitPolicies.PublicTokenWrite)]
    public async Task<IActionResult> PayWithCard(string token, [FromBody] TandaCardPaymentRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.CardToken) ||
            string.IsNullOrWhiteSpace(req.PaymentMethodId) ||
            req.WeekNumber < 1)
        {
            return BadRequest(new { message = "Datos de pago incompletos." });
        }

        var tanda = await _db.Tandas
            .IgnoreQueryFilters()
            .Include(t => t.Participants).ThenInclude(p => p.Client)
            .Include(t => t.Participants).ThenInclude(p => p.Items)
            .FirstOrDefaultAsync(t => t.AccessToken == token);

        TandaParticipant? participant = null;
        if (tanda == null)
        {
            participant = await _db.TandaParticipants
                .IgnoreQueryFilters()
                .Include(p => p.Client)
                .Include(p => p.Items)
                .FirstOrDefaultAsync(p => p.PublicAccessToken == token);

            if (participant != null)
            {
                tanda = await _db.Tandas
                    .IgnoreQueryFilters()
                    .Include(t => t.Participants).ThenInclude(p => p.Client)
                    .Include(t => t.Participants).ThenInclude(p => p.Items)
                    .FirstOrDefaultAsync(t => t.Id == participant.TandaId);
            }
        }

        if (tanda == null) return NotFound("Tanda no encontrada.");

        participant ??= tanda.Participants.FirstOrDefault(p => p.Id == req.ParticipantId);
        if (participant == null) return NotFound("Participante no encontrado en esta tanda.");

        var chargeAmount = TandaService.CalculateParticipantWeeklyAmount(participant, tanda);

        var business = await _db.Businesses
            .AsNoTracking()
            .FirstOrDefaultAsync(b => b.Id == tanda.BusinessId);
        if (business is null ||
            string.IsNullOrWhiteSpace(business.MercadoPagoAccessToken) ||
            string.IsNullOrWhiteSpace(business.MercadoPagoPublicKey))
        {
            return StatusCode(StatusCodes.Status409Conflict, new { message = CardPaymentsNotConfiguredMessage });
        }

        using var httpClient = _httpClientFactory.CreateClient();
        httpClient.DefaultRequestHeaders.Add("Authorization", $"Bearer {business.MercadoPagoAccessToken}");
        httpClient.DefaultRequestHeaders.Add("X-Idempotency-Key", Guid.NewGuid().ToString());

        var paymentBody = new
        {
            transaction_amount = chargeAmount,
            token = req.CardToken,
            description = $"Tanda {tanda.Name} - Semana {req.WeekNumber}",
            installments = 1,
            payment_method_id = req.PaymentMethodId,
            payer = new { email = $"pagos+business-{business.Id}@sellgeneral.app" },
            external_reference = $"tanda_{tanda.Id}_{participant.Id}_{req.WeekNumber}",
            notification_url = BuildTenantPaymentWebhookUrl(business.Id),
            metadata = new
            {
                tanda_id = tanda.Id,
                participant_id = participant.Id,
                business_id = business.Id,
                week = req.WeekNumber,
                type = "tanda_payment"
            }
        };

        try
        {
            var response = await httpClient.PostAsJsonAsync("https://api.mercadopago.com/v1/payments", paymentBody);
            var rawBody = await response.Content.ReadAsStringAsync();

            if (!response.IsSuccessStatusCode)
            {
                return StatusCode((int)response.StatusCode, new
                {
                    message = ReadMercadoPagoError(rawBody)
                });
            }

            var mpResult = System.Text.Json.JsonSerializer.Deserialize<MpPaymentApiResponse>(
                rawBody,
                new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });

            if (mpResult?.Status == "approved")
            {
                var payment = new TandaPayment
                {
                    BusinessId = tanda.BusinessId,
                    ParticipantId = participant.Id,
                    WeekNumber = req.WeekNumber,
                    AmountPaid = chargeAmount,
                    PaymentDate = DateTime.UtcNow,
                    PaymentMethod = "Tarjeta",
                    IsVerified = true,
                    Notes = $"MP#{mpResult.Id} (Tarjeta)"
                };
                _db.TandaPayments.Add(payment);
                await _db.SaveChangesAsync();

                var clientName = participant.Client?.Name ?? "Participante";
                await _hub.Clients.Group(SignalRGroupNames.Admins(tanda.BusinessId)).SendAsync("DeliveryUpdate", new
                {
                    TandaId = tanda.Id,
                    ParticipantName = clientName,
                    Amount = chargeAmount,
                    Type = "tanda_card_payment"
                });

                try
                {
                    await _push.SendNotificationToBusinessOwnersAsync(
                        tanda.BusinessId,
                        $"Pago tanda: ${chargeAmount:F2}",
                        $"{clientName} pago la semana {req.WeekNumber} de {tanda.Name}.",
                        url: $"/admin/tandas/{tanda.Id}",
                        tag: "tanda-payment"
                    );
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning(ex, "No pude avisar a la vendedora del pago de la tanda {TandaId}.", tanda.Id);
                }
            }

            return Ok(new
            {
                status = mpResult?.Status,
                statusDetail = mpResult?.StatusDetail,
                paymentId = mpResult?.Id
            });
        }
        catch (Exception)
        {
            return BadRequest(new { message = "No se pudo procesar el pago de la tanda." });
        }
    }

    public class TandaCardPaymentRequest
    {
        [Required]
        public Guid ParticipantId { get; set; }

        [Range(1, 500)]
        public int WeekNumber { get; set; }

        [Required]
        [MaxLength(2048)]
        public string CardToken { get; set; } = "";

        [Required]
        [MaxLength(64)]
        public string PaymentMethodId { get; set; } = "";
    }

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

    private class MpPaymentApiResponse
    {
        [JsonPropertyName("id")]
        public long Id { get; set; }

        [JsonPropertyName("status")]
        public string Status { get; set; } = "";

        [JsonPropertyName("status_detail")]
        public string StatusDetail { get; set; } = "";
    }
}
