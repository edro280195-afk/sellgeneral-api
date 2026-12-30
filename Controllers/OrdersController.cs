using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using EntregasApi.Data;
using EntregasApi.DTOs;
using EntregasApi.Models;
using EntregasApi.Services;
using Microsoft.AspNetCore.SignalR;
using EntregasApi.Hubs;

namespace EntregasApi.Controllers;

[ApiController]
[Route("api/[controller]")]
[Authorize]
public class OrdersController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly IExcelService _excelService;
    private readonly ITokenService _tokenService;
    private readonly IConfiguration _config;
    private readonly IPushNotificationService _pushService;
    private readonly IGeminiService _geminiService;
    private readonly IOrderService _orderService;
    private readonly IHubContext<DeliveryHub> _hub;
    private readonly IClientResolverService _clientResolver;
    private readonly ILogger<OrdersController> _logger;
    private readonly ICurrentTenant _tenant;
    private readonly ICurrentBusiness _currentBusiness;

    public OrdersController(AppDbContext db, IExcelService excelService,
        ITokenService tokenService, IConfiguration config, IPushNotificationService pushService,
        IGeminiService geminiService, IOrderService orderService, IHubContext<DeliveryHub> hub,
        IClientResolverService clientResolver, ILogger<OrdersController> logger,
        ICurrentTenant tenant, ICurrentBusiness currentBusiness)
    {
        _db = db;
        _excelService = excelService;
        _tokenService = tokenService;
        _config = config;
        _pushService = pushService;
        _geminiService = geminiService;
        _orderService = orderService;
        _hub = hub;
        _clientResolver = clientResolver;
        _logger = logger;
        _tenant = tenant;
        _currentBusiness = currentBusiness;
    }

    // Dominio público del negocio activo (antes el fijo App:FrontendUrl).
    private string FrontendUrl => PublicLinkUrlResolver.ResolveTenantBaseUrl(_currentBusiness.Current, _config);

    [HttpPost("{id}/apply-birthday-discount")]
    public async Task<ActionResult<OrderSummaryDto>> ApplyBirthdayDiscount(int id)
    {
        var order = await _db.Orders
            .Include(o => o.Client)
            .Include(o => o.Items)
            .Include(o => o.Payments)
            .Include(o => o.MergedIntoOrder)
            .FirstOrDefaultAsync(o => o.Id == id);

        if (order == null) return NotFound("Pedido no encontrado 😿");

        order.DiscountAmount = 200m;
        order.Total = Math.Max(0, order.Subtotal + order.ShippingCost - order.DiscountAmount);

        await _db.SaveChangesAsync();

        return Ok(ExcelService.MapToSummary(order, order.Client, FrontendUrl));
    }

    // ---------------------------------------------------------
    // AI LIVE PARSING
    // ---------------------------------------------------------

    [HttpPost("parse-live")]
    public async Task<ActionResult<List<AiParsedOrder>>> ParseLiveText([FromBody] ParseLiveRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Text))
            return BadRequest("Text is required");

        try
        {
            var orders = await _geminiService.ParseLiveTextAsync(request.Text);
            return Ok(orders);
        }
        catch (Exception ex)
        {
            return StatusCode(500, new { message = $"Error al analizar con IA: {ex.Message}" });
        }
    }

    // ---------------------------------------------------------
    // GET & UPLOAD (SIN CAMBIOS)
    // ---------------------------------------------------------

    [HttpGet]
    public async Task<ActionResult<List<OrderSummaryDto>>> GetAll()
    {
        var orders = await _db.Orders
            .Include(o => o.Client)
            .Include(o => o.Items)
            .Include(o => o.Payments)
            .Include(o => o.Deliveries)
            .OrderByDescending(o => o.CreatedAt)
            .ToListAsync();

        return Ok(orders.Select(o =>
            ExcelService.MapToSummary(o, o.Client, FrontendUrl)).ToList());
    }

    [HttpGet("{id}")]
    public async Task<ActionResult<OrderSummaryDto>> GetOrder(int id)
    {
        var order = await _db.Orders
            .Include(o => o.Client)
            .Include(o => o.Items)
            .Include(o => o.Payments)
            .Include(o => o.MergedIntoOrder)
            .FirstOrDefaultAsync(o => o.Id == id);

        if (order == null) return NotFound("Order no encontrada");

        return Ok(ExcelService.MapToSummary(order, order.Client, FrontendUrl));
    }

    /// <summary>
    /// GET /api/orders/open?clientId={id}&amp;name={name}
    /// Devuelve los pedidos "abiertos" (cualquier estado distinto a Cancelado) de una
    /// clienta, con sus artículos. El frontend lo usa para preguntarle a la dueña si
    /// desea crear un pedido nuevo o agregar los artículos a uno ya existente.
    /// Se resuelve por clientId si viene; si no, por nombre (match exact-lower-trim).
    /// </summary>
    [HttpGet("open")]
    public async Task<ActionResult<List<OrderSummaryDto>>> GetOpenForClient(
        [FromQuery] int? clientId = null,
        [FromQuery] string? name = null)
    {
        int? resolvedClientId = clientId;
        if (resolvedClientId == null)
        {
            var typed = name?.Trim();
            if (string.IsNullOrEmpty(typed)) return Ok(new List<OrderSummaryDto>());
            var client = await _db.Clients.FirstOrDefaultAsync(c => c.Name.ToLower() == typed.ToLower());
            if (client == null) return Ok(new List<OrderSummaryDto>());
            resolvedClientId = client.Id;
        }

        var orders = await _db.Orders
            .Include(o => o.Client)
            .Include(o => o.Items)
            .Include(o => o.Payments)
            .Where(o => o.ClientId == resolvedClientId
                     && o.Status != Models.OrderStatus.Canceled)
            .OrderByDescending(o => o.CreatedAt)
            .ToListAsync();

        return Ok(orders.Select(o => ExcelService.MapToSummary(o, o.Client, FrontendUrl)).ToList());
    }

    [HttpGet("paged")]
    public async Task<ActionResult<PagedResult<OrderSummaryDto>>> GetPaged(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        [FromQuery] string search = "",
        [FromQuery] string status = "",
        [FromQuery] string type = "",
        [FromQuery] DateTime? dateFrom = null,
        [FromQuery] DateTime? dateTo = null,
        [FromQuery] int? clientId = null,
        [FromQuery] int? salesPeriodId = null,
        [FromQuery] string orderType = "",
        [FromQuery] string sortBy = "date",
        [FromQuery] string sortDir = "desc")
    {
        var query = _db.Orders
            .Include(o => o.Client)
            .Include(o => o.Items)
            .Include(o => o.Payments)
            .AsQueryable();

        if (clientId.HasValue)
        {
            query = query.Where(o => o.ClientId == clientId.Value);
        }

        if (salesPeriodId.HasValue)
        {
            query = query.Where(o => o.SalesPeriodId == salesPeriodId.Value);
        }

        if (!string.IsNullOrWhiteSpace(status))
        {
            if (status.Equals("unpaid_delivered", StringComparison.OrdinalIgnoreCase))
            {
                query = query.Where(o =>
                    o.Status == EntregasApi.Models.OrderStatus.Delivered &&
                    (o.DeliveredWithoutPayment || o.Total > (o.Payments.Sum(p => p.Amount) + o.AdvancePayment)));
            }
            else if (Enum.TryParse<EntregasApi.Models.OrderStatus>(status, true, out var parsedStatus))
            {
                query = query.Where(o => o.Status == parsedStatus);
            }
        }

        if (!string.IsNullOrWhiteSpace(type))
        {
            query = query.Where(o => o.Client != null && o.Client.Type == type);
        }

        if (!string.IsNullOrWhiteSpace(orderType)
            && Enum.TryParse<EntregasApi.Models.OrderType>(orderType, true, out var parsedOrderType))
        {
            query = query.Where(o => o.OrderType == parsedOrderType);
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            var searchStr = search.ToLower().Trim();
            // Try to parse search as order ID if it's numeric or #123
            if (searchStr.StartsWith("#") && int.TryParse(searchStr.Substring(1), out int idVal1))
            {
                query = query.Where(o => o.Id == idVal1);
            }
            else if (int.TryParse(searchStr, out int idVal2))
            {
                query = query.Where(o => o.Id == idVal2 || (o.Client != null && o.Client.Name.ToLower().Contains(searchStr)));
            }
            else
            {
                // Búsqueda general: nombre/tel de clienta O nombre de artículo en la tabla OrderItems
                query = query.Where(o =>
                    (o.Client != null && o.Client.Name.ToLower().Contains(searchStr)) ||
                    (o.Client != null && o.Client.Phone != null && o.Client.Phone.Contains(searchStr)) ||
                    _db.OrderItems.Any(i => i.OrderId == o.Id && i.ProductName.ToLower().Contains(searchStr)));
            }
        }

        if (dateFrom.HasValue)
        {
            var from = DateTime.SpecifyKind(dateFrom.Value.Date, DateTimeKind.Utc);
            query = query.Where(o =>
                o.CreatedAt >= from ||
                (o.PostponedAt != null && o.PostponedAt >= from));
        }

        if (dateTo.HasValue)
        {
            var to = DateTime.SpecifyKind(dateTo.Value.Date.AddDays(1), DateTimeKind.Utc);
            query = query.Where(o =>
                o.CreatedAt < to ||
                (o.PostponedAt != null && o.PostponedAt < to));
        }

        var total = await query.CountAsync();

        IOrderedQueryable<Order> sortedQuery = (sortBy, sortDir) switch
        {
            ("total", "asc")    => query.OrderBy(o => o.Total),
            ("total", _)        => query.OrderByDescending(o => o.Total),
            ("client", "desc")  => query.OrderByDescending(o => o.Client!.Name),
            ("client", _)       => query.OrderBy(o => o.Client!.Name),
            ("date", "asc")     => query.OrderBy(o => o.CreatedAt),
            _                   => query.OrderByDescending(o => o.CreatedAt)
        };

        var orders = await sortedQuery
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync();

        var items = orders.Select(o => ExcelService.MapToSummary(o, o.Client, FrontendUrl)).ToList();

        return Ok(new PagedResult<OrderSummaryDto>(items, total, page, pageSize));
    }

    /// <summary>
    /// GET /api/orders/merge-candidates — Pedidos vigentes que pueden moverse a otro pedido.
    /// Excluye pedidos con bolsas generadas y pedidos que ya fueron fusionados.
    /// </summary>
    [HttpGet("merge-candidates")]
    public async Task<ActionResult<PagedResult<OrderSummaryDto>>> GetMergeCandidates(
        [FromQuery] int targetOrderId,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 8,
        [FromQuery] string search = "")
    {
        if (targetOrderId <= 0) return BadRequest(new { message = "Selecciona un pedido destino válido." });

        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 50);

        IQueryable<Order> query = _db.Orders
            .Where(o => o.Id != targetOrderId)
            .Where(o => o.Status == OrderStatus.Pending
                || o.Status == OrderStatus.Confirmed
                || o.Status == OrderStatus.Postponed)
            .Where(o => !o.MergedIntoOrderId.HasValue
                && !o.OrderConsolidationId.HasValue
                && !o.Packages.Any())
            .Include(o => o.Client)
            .Include(o => o.Items)
            .Include(o => o.Payments);

        var searchTerm = search.Trim().ToLower();
        if (!string.IsNullOrWhiteSpace(searchTerm))
        {
            var orderIdText = searchTerm.StartsWith('#') ? searchTerm[1..] : searchTerm;
            if (int.TryParse(orderIdText, out var orderId))
            {
                query = query.Where(o => o.Id == orderId
                    || (o.Client != null && o.Client.Name.ToLower().Contains(searchTerm)));
            }
            else
            {
                query = query.Where(o =>
                    (o.Client != null && o.Client.Name.ToLower().Contains(searchTerm))
                    || (o.Client != null && o.Client.Phone != null && o.Client.Phone.Contains(searchTerm))
                    || (o.Client != null && _db.ClientAliases.Any(a => a.ClientId == o.ClientId && a.Alias.ToLower().Contains(searchTerm)))
                    || _db.OrderItems.Any(i => i.OrderId == o.Id && i.ProductName.ToLower().Contains(searchTerm)));
            }
        }

        var total = await query.CountAsync();
        var candidates = await query
            .OrderByDescending(o => o.CreatedAt)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync();

        var items = candidates
            .Select(o => ExcelService.MapToSummary(o, o.Client, FrontendUrl))
            .ToList();

        return Ok(new PagedResult<OrderSummaryDto>(items, total, page, pageSize));
    }

    /// <summary>
    /// GET /api/orders/unpaid - Cuentas por cobrar: pedidos con saldo pendiente que no están
    /// cancelados. Los entregados-con-saldo (fugas) se devuelven primero por ser los más urgentes.
    /// Filtro opcional por corte de venta.
    /// </summary>
    /// <summary>GET /api/orders/unpaid-delivered - Pedidos entregados que aún tienen saldo pendiente.</summary>
    [HttpGet("unpaid-delivered")]
    public async Task<ActionResult<List<OrderSummaryDto>>> GetUnpaidDelivered()
    {
        var orders = await _db.Orders
            .Include(o => o.Client)
            .Include(o => o.Items)
            .Include(o => o.Payments)
            .Include(o => o.SalesPeriod)
            .Where(o => o.Status == OrderStatus.Delivered
                && (o.DeliveredWithoutPayment || o.Total > (o.Payments.Sum(p => p.Amount) + o.AdvancePayment)))
            .OrderByDescending(o => o.DeliveredWithoutPaymentAt ?? o.CreatedAt)
            .ToListAsync();

        return Ok(orders.Select(o => ExcelService.MapToSummary(o, o.Client, FrontendUrl)).ToList());
    }

    [HttpGet("unpaid")]
    public async Task<ActionResult<List<OrderSummaryDto>>> GetUnpaid([FromQuery] int? salesPeriodId = null)
    {
        var query = _db.Orders
            .Include(o => o.Client)
            .Include(o => o.Items)
            .Include(o => o.Payments)
            .Include(o => o.SalesPeriod)
            .Where(o => o.Status != Models.OrderStatus.Canceled);

        if (salesPeriodId.HasValue)
            query = query.Where(o => o.SalesPeriodId == salesPeriodId.Value);

        // Pre-filtro en BD: descarta los claramente saldados por la colección de pagos.
        query = query.Where(o => o.Total > o.Payments.Sum(p => p.Amount));

        var candidates = await query.ToListAsync();

        // Refinamiento exacto en memoria: BalanceDue también contempla el AdvancePayment legacy.
        var unpaid = candidates
            .Where(o => o.BalanceDue > 0)
            .OrderByDescending(o => o.Status == Models.OrderStatus.Delivered) // entregado sin cobrar = urgente
            .ThenBy(o => o.CreatedAt)
            .Select(o => ExcelService.MapToSummary(o, o.Client, FrontendUrl))
            .ToList();

        return Ok(unpaid);
    }

    [HttpGet("stats")]
    public async Task<ActionResult<OrderStatsDto>> GetOrderStats()
    {
        var totalOrders = await _db.Orders.CountAsync();

        var pendingOrders = await _db.Orders.CountAsync(o => o.Status == EntregasApi.Models.OrderStatus.Pending);
        var inRouteOrders = await _db.Orders.CountAsync(o => o.Status == EntregasApi.Models.OrderStatus.InRoute);
        var unpaidDelivered = await _db.Orders.CountAsync(o =>
            o.Status == EntregasApi.Models.OrderStatus.Delivered &&
            (o.DeliveredWithoutPayment || o.Total > (o.Payments.Sum(p => p.Amount) + o.AdvancePayment)));

        // 🚀 CORRECCIÓN: Por Cobrar (Todos los NO entregados/cancelados menos sus abonos)
        var activeOrders = await _db.Orders
            .Include(o => o.Payments) // Vital para que no sea null
            .Where(o => o.Status != Models.OrderStatus.Delivered
                     && o.Status != Models.OrderStatus.Canceled
                     && o.Status != Models.OrderStatus.NotDelivered)
            .ToListAsync(); // Lo traemos a memoria RAM para sumar seguros

        // Hacemos la matemática exacta en C# (Total del pedido - Suma de sus pagos)
        var pendingAmount = activeOrders.Sum(o => Math.Max(0m, o.Total - (o.Payments?.Sum(p => p.Amount) ?? 0) - o.AdvancePayment));

        // 🚀 Ajustar la Zona Horaria para el Cobrado Hoy (CST México) de manera idéntica al Dashboard
        var mexicoTimeZone = BackendExtensions.GetMexicoZone();
        var nowMexico = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, mexicoTimeZone);
        
        var todayStartMexico = new DateTime(nowMexico.Year, nowMexico.Month, nowMexico.Day, 0, 0, 0);
        var todayEndMexico = todayStartMexico.AddDays(1).AddTicks(-1);
        
        var todayStartUtc = TimeZoneInfo.ConvertTimeToUtc(todayStartMexico, mexicoTimeZone);
        var todayEndUtc = TimeZoneInfo.ConvertTimeToUtc(todayEndMexico, mexicoTimeZone);

        // EXTRAEMOS A MEMORIA RAM PARA EMULAR EXACTAMENTE EL MISMO EFECTO DE DASHBOARD()
        var allPayments = await _db.OrderPayments.ToListAsync();
        var collectedToday = allPayments
            .Where(p => p.Date >= todayStartUtc && p.Date <= todayEndUtc)
            .Sum(p => p.Amount);

        return Ok(new OrderStatsDto(totalOrders, pendingOrders, pendingAmount, collectedToday, inRouteOrders, unpaidDelivered));
    }

    [HttpGet("generate-vapid")]
    public ActionResult GenerateVapid()
    {
        var keys = WebPush.VapidHelper.GenerateVapidKeys();
        return Ok(new { keys.PublicKey, keys.PrivateKey });
    }

    [HttpGet("export")]
    [RequiresFeature(Feature.Exports)]
    public async Task<IActionResult> Export([FromQuery] DateTime start, [FromQuery] DateTime end)
    {
        var fileBytes = await _excelService.GenerateReportExcelAsync(start, end);
        return File(fileBytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", $"Reporte_{start:yyyyMMdd}_{end:yyyyMMdd}.xlsx");
    }

    [HttpPost("upload")]
    public async Task<ActionResult<ExcelUploadResult>> UploadExcel(IFormFile file)
    {
        if (file == null || file.Length == 0) return BadRequest("No se recibió archivo.");
        var ext = Path.GetExtension(file.FileName).ToLower();
        if (ext != ".xlsx" && ext != ".xls" && ext != ".xlsm") return BadRequest("Solo Excel (.xlsx, .xls).");

        using var stream = file.OpenReadStream();
        var result = await _excelService.ProcessExcelAsync(stream, FrontendUrl);
        return Ok(result);
    }


    /// <summary>POST /api/orders/manual - Crea o FUSIONA pedidos pendientes</summary>
    [HttpPost("manual")]
    public async Task<ActionResult<OrderSummaryDto>> CreateManual(ManualOrderRequest req)
    {
        var settings = await _db.GetOrCreateTenantSettingsAsync();
        var typedName = req.ClientName?.Trim() ?? string.Empty;

        // 1. Resolución de clienta:
        //    a) Si el frontend ya identificó a la clienta vía el resolver multi-señal,
        //       viene ClientId y se usa directo (saltamos el lookup por nombre).
        //    b) Si no, fallback al match exact-lower-trim por nombre o creación nueva.
        Client? client = null;
        if (req.ClientId is int forcedId)
        {
            client = await _db.Clients.FirstOrDefaultAsync(c => c.Id == forcedId);
            if (client == null) return BadRequest($"ClientId {forcedId} no existe");
        }
        else
        {
            client = await _db.Clients.FirstOrDefaultAsync(c => c.Name.ToLower() == typedName.ToLower());
        }

        if (client == null)
        {
            var clientAddress = ClientDataPolicy.NormalizeOptionalAddress(req.ClientAddress);
            client = new Client
            {
                Name = typedName,
                Phone = req.ClientPhone,
                Address = clientAddress,
                Type = req.Type ?? "Nueva",
                CreatedAt = DateTime.UtcNow,
                NormalizedName = TextNormalizer.NormalizeName(typedName),
                NormalizedPhone = TextNormalizer.NormalizePhone(req.ClientPhone),
                NormalizedAddress = TextNormalizer.NormalizeAddress(clientAddress),
            };
            _db.Clients.Add(client);
            await _db.SaveChangesAsync(); // Guardamos para tener el ID
        }
        else
        {
            // Detectamos si cambió el tipo ANTES de actualizar
            bool typeChanged = !string.IsNullOrEmpty(req.Type) && client.Type != req.Type;

            // Actualizamos datos de contacto si vienen nuevos
            if (!string.IsNullOrWhiteSpace(req.ClientPhone))
            {
                client.Phone = req.ClientPhone.Trim();
                client.NormalizedPhone = TextNormalizer.NormalizePhone(client.Phone);
            }
            if (!string.IsNullOrWhiteSpace(req.ClientAddress))
            {
                client.Address = req.ClientAddress.Trim();
                client.NormalizedAddress = TextNormalizer.NormalizeAddress(client.Address);
            }
            if (!string.IsNullOrEmpty(req.Type)) client.Type = req.Type;

            // Si la clienta vino forzada por ClientId y el nombre tecleado difiere del nombre
            // canónico (y no es un alias ya conocido), lo agregamos como alias automáticamente.
            // Esto es el alias learning del resolver multi-señal.
            if (req.ClientId is int && !string.IsNullOrEmpty(typedName))
            {
                var normalizedTyped = TextNormalizer.NormalizeName(typedName);
                if (!string.IsNullOrEmpty(normalizedTyped) && normalizedTyped != client.NormalizedName)
                {
                    var aliasExists = await _db.ClientAliases.AnyAsync(a => a.NormalizedAlias == normalizedTyped);
                    if (!aliasExists)
                    {
                        _db.ClientAliases.Add(new ClientAlias
                        {
                            ClientId = client.Id,
                            Alias = typedName,
                            NormalizedAlias = normalizedTyped,
                            CreatedAt = DateTime.UtcNow,
                            Source = ClientAliasSource.ManualConfirm,
                            TimesSeen = 1,
                        });
                    }
                }
            }

            // Si el tipo cambió, sincronizamos las caducidades
            if (typeChanged)
            {
                await _orderService.SyncOrderExpirationsAsync(client.Id);
            }
        }

        // 2. DECIDIMOS SI FUSIONAMOS CONTRA UN PEDIDO ABIERTO O CREAMOS UNO NUEVO 🕵️‍♂️
        if (req.ClientLatitude.HasValue && req.ClientLongitude.HasValue)
        {
            client.Latitude = req.ClientLatitude;
            client.Longitude = req.ClientLongitude;
        }

        Order? existingOrder = null;
        if (req.TargetOrderId is int targetId)
        {
            // (a) La dueña eligió explícitamente agregar a un pedido abierto concreto.
            //     Validamos que sea de esta clienta y que no esté cancelado.
            existingOrder = await _db.Orders
                .Include(o => o.Items) // Importante traer los items para no borrarlos
                .FirstOrDefaultAsync(o => o.Id == targetId
                                       && o.ClientId == client.Id
                                       && o.Status != Models.OrderStatus.Canceled);
            if (existingOrder == null)
                return BadRequest("El pedido elegido ya no está disponible para agregarle artículos 🥺");
        }
        else if (!req.ForceNew)
        {
            // (b) Auto-merge legacy (modos IA/Excel que no preguntan): si la clienta ya
            //     tiene un pedido abierto le agregamos los artículos en lugar de crear
            //     uno nuevo. Tomamos el más reciente cuando hay varios.
            existingOrder = await _db.Orders
                .Include(o => o.Items)
                .Where(o => o.ClientId == client.Id
                         && (o.Status == Models.OrderStatus.Pending
                          || o.Status == Models.OrderStatus.Confirmed))
                .OrderByDescending(o => o.CreatedAt)
                .FirstOrDefaultAsync();
        }
        // (c) ForceNew == true y sin TargetOrderId → existingOrder queda null → nuevo pedido.

        // Parseamos el tipo de orden que viene del request
        Enum.TryParse<OrderType>(req.OrderType, true, out var reqOrderType);

        if (existingOrder != null)
        {
            // --- FUSIÓN (MERGE) ---
            // Ya existe un pedido abierto, le agregamos lo nuevo.

            // Actualizamos al tipo más reciente
            existingOrder.OrderType = reqOrderType;
            existingOrder.ShippingCost = (reqOrderType == OrderType.PickUp) ? 0 : settings.DefaultShippingCost;

            // Agregamos los items nuevos a la lista existente
            foreach (var item in req.Items)
            {
                var lineTotal = item.UnitPrice * item.Quantity;
                existingOrder.Items.Add(new OrderItem
                {
                    ProductName = item.ProductName,
                    Quantity = item.Quantity,
                    UnitPrice = item.UnitPrice,
                    LineTotal = lineTotal
                });
            }

            // Recalculamos totales sumando lo viejo + lo nuevo
            existingOrder.Subtotal = existingOrder.Items.Sum(i => i.LineTotal);
            existingOrder.Total = Math.Max(0, existingOrder.Subtotal + existingOrder.ShippingCost - existingOrder.DiscountAmount);

            // Actualizamos fecha para que suba en la lista (opcional, para que se vea reciente)
            existingOrder.CreatedAt = DateTime.UtcNow;
            // Actualizamos fechas basándonos en si mandó una fecha manual o no
            var dates = _orderService.CalculateOrderDates(client.Type, existingOrder.CreatedAt, req.ScheduledDeliveryDate);
            existingOrder.ExpiresAt = dates.ExpiresAt;
            existingOrder.ScheduledDeliveryDate = dates.ScheduledDeliveryDate;

            var alternativeAddress = ClientDataPolicy.NormalizeOptionalAddress(req.AlternativeAddress);
            if (alternativeAddress != null)
            {
                existingOrder.AlternativeAddress = alternativeAddress;
            }
        }
        else
        {
            // --- CREACIÓN NUEVA ---
            // No tiene pendientes, creamos uno nuevo.
            if (OrderPackagePolicy.ValidateTotal(req.TotalPackages) is { } pkgErr)
                return BadRequest(pkgErr);

            var accessToken = _tokenService.GenerateAccessToken();
            var dates = _orderService.CalculateOrderDates(client.Type, DateTime.UtcNow, req.ScheduledDeliveryDate);
            var isOpenDate = req.IsOpenDate && !req.ScheduledDeliveryDate.HasValue;

            // 6. Creamos la orden con la fecha calculada (o fecha abierta para ventas al contado)
            var newOrder = new Order
            {
                ClientId      = client.Id,
                AccessToken   = accessToken,
                ShippingCost  = (reqOrderType == OrderType.PickUp) ? 0 : settings.DefaultShippingCost,
                ExpiresAt     = isOpenDate ? DateTime.UtcNow.AddDays(30) : dates.ExpiresAt,
                ScheduledDeliveryDate = isOpenDate ? null : dates.ScheduledDeliveryDate,
                IsOpenDate    = isOpenDate,
                DeliveryTime  = string.IsNullOrWhiteSpace(req.DeliveryTime) ? null : req.DeliveryTime.Trim(),
                Tags          = string.IsNullOrWhiteSpace(req.Tags) ? null : req.Tags.Trim(),
                Status        = Models.OrderStatus.Pending,
                OrderType     = reqOrderType,
                AlternativeAddress = ClientDataPolicy.NormalizeOptionalAddress(req.AlternativeAddress),
                Items         = new List<OrderItem>(),
                CreatedAt     = DateTime.UtcNow,
                SalesPeriodId = (await _db.SalesPeriods.FirstOrDefaultAsync(p => p.IsActive))?.Id,
                DeliveryInstructions = req.DeliveryInstructions ?? client.DeliveryInstructions
            };

            foreach (var item in req.Items)
            {
                var lineTotal = item.UnitPrice * item.Quantity;
                newOrder.Items.Add(new OrderItem
                {
                    ProductName = item.ProductName,
                    Quantity = item.Quantity,
                    UnitPrice = item.UnitPrice,
                    LineTotal = lineTotal
                });
            }

            newOrder.Subtotal = newOrder.Items.Sum(i => i.LineTotal);
            newOrder.Total = Math.Max(0, newOrder.Subtotal + newOrder.ShippingCost - newOrder.DiscountAmount);

            _db.Orders.Add(newOrder);
            existingOrder = newOrder; // Referencia para el return
        }

        await _db.SaveChangesAsync();

        // Pago inicial (ej. ventas al contado o anticipo al capturar)
        if (req.InitialPaymentAmount is > 0m)
        {
            var initialPayment = new OrderPayment
            {
                BusinessId = existingOrder.BusinessId,
                OrderId = existingOrder.Id,
                Amount = req.InitialPaymentAmount.Value,
                Method = string.IsNullOrWhiteSpace(req.InitialPaymentMethod) ? "Efectivo" : req.InitialPaymentMethod.Trim(),
                Date = DateTime.UtcNow,
                RegisteredBy = "Admin",
                Notes = req.IsOpenDate ? "Pago inicial (venta al contado)" : "Anticipo al capturar"
            };
            _db.OrderPayments.Add(initialPayment);
            existingOrder.Payments.Add(initialPayment);
            if (existingOrder.Status == Models.OrderStatus.Pending)
            {
                existingOrder.Status = Models.OrderStatus.Confirmed;
            }
            await _db.SaveChangesAsync();
        }

        // Bolsas reales con QR al capturar, si la vendedora indicó cuántas bolsas lleva
        if (req.TotalPackages.HasValue)
        {
            await _db.Entry(existingOrder).Collection(o => o.Packages).LoadAsync();
            var pkgSync = OrderPackagePolicy.ApplyDeclaration(existingOrder, req.TotalPackages.Value, confirmed: true, DateTime.UtcNow);
            _db.OrderPackages.AddRange(pkgSync.Created);
            await _db.SaveChangesAsync();
        }

        // 🤝 Auto-merge: si la clienta resultante choca con otra por teléfono+nombre muy parecido,
        // las fusionamos automáticamente y registramos el evento. No bloqueamos la creación
        // del pedido si la fusión falla.
        try
        {
            await _clientResolver.TryAutoMergeAsync(client.Id);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Auto-merge attempt failed for client {Id}", client.Id);
        }

        return Ok(ExcelService.MapToSummary(existingOrder, client, FrontendUrl));
    }

    // ---------------------------------------------------------
    // ACTUALIZACIONES, BORRADO Y OTROS
    // ---------------------------------------------------------

    /// <summary>DELETE /api/orders/{id} - Borrado inteligente</summary>
    [HttpDelete("{id}")]
    public async Task<IActionResult> Delete(int id)
    {
        var order = await _db.Orders.FindAsync(id);
        if (order == null) return NotFound();

        if (order.OrderConsolidationId.HasValue)
        {
            return Conflict($"El pedido forma parte de la bolsa #{order.OrderConsolidationId.Value}. No se puede borrar sin perder el historial de la bolsa.");
        }

        // Usamos 'Delivery' (tu modelo) en lugar de 'RouteDelivery'
        var delivery = await _db.Deliveries
            .Include(d => d.DeliveryRoute) // Tu propiedad de navegación es 'DeliveryRoute'
            .FirstOrDefaultAsync(d => d.OrderId == id);

        if (delivery != null)
        {
            // Contamos cuántas entregas quedan en esa ruta
            var deliveriesInRoute = await _db.Deliveries
                .CountAsync(d => d.DeliveryRouteId == delivery.DeliveryRouteId);

            // Borramos la entrega de este pedido
            _db.Deliveries.Remove(delivery);

            // Si era la única entrega, borramos la ruta padre
            if (deliveriesInRoute <= 1)
            {
                _db.DeliveryRoutes.Remove(delivery.DeliveryRoute);
            }
        }

        _db.Orders.Remove(order);
        await _db.SaveChangesAsync();
        return NoContent();
    }

    /// <summary>DELETE /api/orders/{orderId}/items/{itemId}</summary>
    [HttpDelete("{orderId}/items/{itemId}")]
    public async Task<ActionResult<OrderSummaryDto>> RemoveItem(int orderId, int itemId)
    {
        var order = await _db.Orders
            .Include(o => o.Items)
            .Include(o => o.Client)
            .Include(o => o.Payments)
            .FirstOrDefaultAsync(o => o.Id == orderId);

        if (order == null) return NotFound("Pedido no encontrado 😿");

        var item = order.Items.FirstOrDefault(i => i.Id == itemId);
        if (item == null) return NotFound("El artículo no está en este pedido 🤷‍♀️");

        order.Items.Remove(item);

        if (order.Items.Any())
        {
            order.Subtotal = order.Items.Sum(i => i.LineTotal);
            order.Total = Math.Max(0, order.Subtotal + order.ShippingCost - order.DiscountAmount);
        }
        else
        {
            order.Subtotal = 0;
            order.Total = 0;
            if (order.Status != Models.OrderStatus.Delivered) order.Status = Models.OrderStatus.Pending;
        }

        await _db.SaveChangesAsync();

        // ✨ Sincronización Admin-a-Admin en tiempo real
        await _hub.Clients.Group(SignalRGroupNames.Admins(_tenant.ActiveBusinessId)).SendAsync("DeliveryUpdate", new {
            OrderId = order.Id,
            Status = order.Status.ToString(),
            UpdatedBy = "Admin"
        });

        // ✨ Notificar al conductor si el pedido está en ruta activa
        if (order.DeliveryRouteId.HasValue)
        {
            var route = await _db.DeliveryRoutes.FindAsync(order.DeliveryRouteId.Value);
            if (route != null)
                await _hub.Clients.Group(SignalRGroupNames.Route(_tenant.ActiveBusinessId, route.DriverToken)).SendAsync("OrderDataChanged", new {
                    OrderId = order.Id,
                    ClientName = order.Client?.Name ?? "",
                    NewTotal = order.Total
                });
        }

        return Ok(ExcelService.MapToSummary(order, order.Client, FrontendUrl));
    }

    // ... [GET Dashboard] ...
    [HttpGet("dashboard")]
    public async Task<ActionResult<DashboardDto>> Dashboard()
    {
        var totalInvestment = await _db.Investments.SumAsync(i => i.Amount * (i.ExchangeRate == 0 ? 1 : i.ExchangeRate));

        var deliveredOrders = await _db.Orders
            .Where(o => o.Status == Models.OrderStatus.Delivered)
            .ToListAsync();

        // Se debe usar la hora actual (CST para México o basarse en UTC con una resta horaria para evitar traslapes del día siguiente)
        var mexicoTimeZone = TimeZoneInfo.FindSystemTimeZoneById("Central Standard Time (Mexico)") ?? TimeZoneInfo.FindSystemTimeZoneById("America/Mexico_City");
        var nowMexico = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, mexicoTimeZone);
        
        var todayStartMexico = new DateTime(nowMexico.Year, nowMexico.Month, nowMexico.Day, 0, 0, 0);
        var todayEndMexico = todayStartMexico.AddDays(1).AddTicks(-1);
        
        var startOfMonthMexico = new DateTime(nowMexico.Year, nowMexico.Month, 1, 0, 0, 0);

        // Convertimos esos límites de regreso a UTC para comparar con la base de datos (que guarda las fechas en UTC)
        var todayStartUtc = TimeZoneInfo.ConvertTimeToUtc(todayStartMexico, mexicoTimeZone);
        var todayEndUtc = TimeZoneInfo.ConvertTimeToUtc(todayEndMexico, mexicoTimeZone);
        var startOfMonthUtc = TimeZoneInfo.ConvertTimeToUtc(startOfMonthMexico, mexicoTimeZone);

        // Get active period for filtering
        var activePeriod = await _db.SalesPeriods.FirstOrDefaultAsync(p => p.IsActive);

        // All payments - Filter by active period if exists for the "Wallet" section
        var queryPayments = _db.OrderPayments.AsQueryable();
        if (activePeriod != null)
        {
            queryPayments = queryPayments.Where(p => p.Order.SalesPeriodId == activePeriod.Id);
        }
        var paymentsForWallet = await queryPayments.ToListAsync();
        
        // Total investment - Also filter by active period if exists
        var investmentToDisplay = activePeriod != null 
            ? await _db.Investments.Where(i => i.SalesPeriodId == activePeriod.Id).SumAsync(i => i.Amount * (i.ExchangeRate == 0 ? 1 : i.ExchangeRate))
            : await _db.Investments.SumAsync(i => i.Amount * (i.ExchangeRate == 0 ? 1 : i.ExchangeRate));

        // Period sales
        var allPayments = await _db.OrderPayments.ToListAsync();
        var revenueToday = allPayments.Where(p => p.Date >= todayStartUtc && p.Date <= todayEndUtc).Sum(p => p.Amount);
        var revenueMonth = allPayments.Where(p => p.Date >= startOfMonthUtc).Sum(p => p.Amount);
        var totalRevenue = paymentsForWallet.Sum(p => p.Amount); // Now represents the active period if exists

        // Chart data
        var sixMonthsAgo = startOfMonthUtc.AddMonths(-5);
        var recentPayments = allPayments.Where(p => p.Date >= sixMonthsAgo).ToList();
        var salesByMonth = recentPayments
            .GroupBy(p => new { p.Date.Year, p.Date.Month })
            .OrderBy(g => g.Key.Year).ThenBy(g => g.Key.Month)
            .Select(g => new MonthlySalesDto(
                Month: new DateTime(g.Key.Year, g.Key.Month, 1).ToString("MMM", System.Globalization.CultureInfo.GetCultureInfo("es-MX")),
                Sales: g.Sum(p => p.Amount)
            ))
            .ToList();

        // Active Period ROI (Targeting current cycle)
        ActivePeriodSummaryDto? activePeriodSummary = null;
        if (activePeriod != null)
        {
            var periodSales = await _db.Orders
                .Where(o => o.SalesPeriodId == activePeriod.Id && o.Status == Models.OrderStatus.Delivered)
                .SumAsync(o => o.Total);
            
            activePeriodSummary = new ActivePeriodSummaryDto(
                activePeriod.Id,
                activePeriod.Name,
                periodSales,
                investmentToDisplay,
                periodSales - investmentToDisplay,
                totalRevenue
            );
        }

        // Por Cobrar (definición unificada): TODO pedido no cancelado con saldo pendiente,
        // incluidos los entregados sin cobrar. Usa BalanceDue (contempla pagos + abono legacy).
        // Mismo criterio que el endpoint /orders/unpaid y la tabla "Por Cobrar".
        var activeOrdersForPending = await _db.Orders
            .Include(o => o.Payments)
            .Where(o => o.Status != Models.OrderStatus.Canceled)
            .Where(o => o.Total > o.Payments.Sum(p => p.Amount)) // pre-filtro en BD, igual que /orders/unpaid
            .ToListAsync();
        var pendingAmount = activeOrdersForPending.Where(o => o.BalanceDue > 0).Sum(o => o.BalanceDue);

        // Recent Activity - 10 most recent orders
        var ordersForDashboard = await _db.Orders
            .Include(o => o.Client)
            .Include(o => o.Items)
            .Include(o => o.Payments)
            .Include(o => o.SalesPeriod)
            .OrderByDescending(o => o.CreatedAt)
            .Take(10)
            .ToListAsync();

        var recentOrders = ordersForDashboard.Select(o => ExcelService.MapToSummary(o, o.Client, FrontendUrl)).ToList();

        var dto = new DashboardDto(
            TotalClients: await _db.Clients.CountAsync(),
            TotalOrders: await _db.Orders.CountAsync(),
            PendingOrders: await _db.Orders.CountAsync(o => o.Status == Models.OrderStatus.Pending),
            DeliveredOrders: deliveredOrders.Count,
            NotDeliveredOrders: await _db.Orders.CountAsync(o => o.Status == Models.OrderStatus.NotDelivered),
            ActiveRoutes: await _db.DeliveryRoutes.CountAsync(r => r.Status == RouteStatus.Active),
            TotalRevenue: totalRevenue,
            RevenueMonth: revenueMonth,
            RevenueToday: revenueToday,
            TotalInvestment: investmentToDisplay,
            TotalCashOrders: paymentsForWallet.Count(p => p.Method == "Efectivo"),
            TotalCashAmount: paymentsForWallet.Where(p => p.Method == "Efectivo").Sum(p => p.Amount),
            TotalTransferOrders: paymentsForWallet.Count(p => p.Method == "Transferencia"),
            TotalTransferAmount: paymentsForWallet.Where(p => p.Method == "Transferencia").Sum(p => p.Amount),
            // "Otros" = todo lo que no es Efectivo ni Transferencia (Tarjeta, Depósito, etc.)
            TotalDepositOrders: paymentsForWallet.Count(p => p.Method != "Efectivo" && p.Method != "Transferencia"),
            TotalDepositAmount: paymentsForWallet.Where(p => p.Method != "Efectivo" && p.Method != "Transferencia").Sum(p => p.Amount),
            SalesByMonth: salesByMonth,
            ClientsNueva: await _db.Clients.CountAsync(c => c.Type == "Nueva"),
            ClientsFrecuente: await _db.Clients.CountAsync(c => c.Type == "Frecuente"),
            OrdersDelivery: await _db.Orders.CountAsync(o => o.OrderType == OrderType.Delivery),
            OrdersPickUp: await _db.Orders.CountAsync(o => o.OrderType == OrderType.PickUp),
            ActivePeriod: activePeriodSummary,
            PendingAmount: pendingAmount,
            RecentOrders: recentOrders
        );
        return Ok(dto);
    }

    /// <summary>GET /api/orders/reports?start=2024-01-01&end=2024-01-31</summary>
    [HttpGet("reports")]
    public async Task<ActionResult<ReportDto>> GetReports([FromQuery] string start, [FromQuery] string end)
    {
        var startDate = DateTime.SpecifyKind(DateTime.Parse(start).Date, DateTimeKind.Utc);
        var endDate = DateTime.SpecifyKind(DateTime.Parse(end).Date, DateTimeKind.Utc);
        var endDateExclusive = endDate.AddDays(1);

        // ── 1. Pedidos involucrados (Creados, Entregados o con Pagos en el rango) ──
        // Para que los totales sean consistentes, traemos pedidos que tengan actividad en el rango
        var orders = await _db.Orders
            .Include(o => o.Items)
            .Include(o => o.Client)
            .Include(o => o.Payments)
            .Where(o => (o.CreatedAt >= startDate && o.CreatedAt < endDateExclusive)
                     || (o.Status == Models.OrderStatus.Delivered && o.Items.Any() && _db.Deliveries.Any(d => d.OrderId == o.Id && d.Status == DeliveryStatus.Delivered && d.DeliveredAt >= startDate && d.DeliveredAt < endDateExclusive))
                     || o.Payments.Any(p => p.Date >= startDate && p.Date < endDateExclusive))
            .ToListAsync();

        // ── 2. Incomes / Billed (Venta Real: pedidos entregados creados en el rango) ──
        // Definición unificada con Finanzas: "facturado" = pedidos Delivered cuya CREACIÓN cae en
        // el rango. Mismo criterio en ambas pantallas y en la comparativa para que los números cuadren.
        var deliveredOrders = orders
            .Where(o => o.Status == Models.OrderStatus.Delivered
                        && o.CreatedAt >= startDate && o.CreatedAt < endDateExclusive)
            .ToList();

        var revenue = deliveredOrders.Sum(o => o.Total);

        // ── 3. Lo Cobrado REAL (OrderPayments con fecha en el rango) ──
        var allPaymentsInRange = await _db.OrderPayments
            .Where(p => p.Date >= startDate && p.Date < endDateExclusive)
            .ToListAsync();
        
        var totalCollected = allPaymentsInRange.Sum(p => p.Amount);

        // ── 4. Inversiones y Gastos (Basados en FECHA) ──
        var totalInvestment = await _db.Investments
            .Where(i => i.Date >= startDate && i.Date < endDateExclusive)
            .SumAsync(i => (decimal?)(i.Amount * (i.ExchangeRate == 0 ? 1 : i.ExchangeRate))) ?? 0m;

        var driverExpenses = await _db.DriverExpenses
            .Where(e => e.Date >= startDate && e.Date < endDateExclusive)
            .SumAsync(e => (decimal?)e.Amount) ?? 0m;

        // ── 5. Fugas: Entregado pero con saldo pendiente. Usa BalanceDue (contempla abono legacy). ──
        var unassignedPaymentOrders = deliveredOrders
            .Where(o => o.BalanceDue > 0)
            .ToList();
        var unassignedAmount = unassignedPaymentOrders.Sum(o => o.BalanceDue);

        // ── 6. Métricas Operativas y Top ──
        var topProducts = orders
            .SelectMany(o => o.Items)
            .GroupBy(i => i.ProductName)
            .Select(g => new TopProductDto(g.Key, g.Sum(i => i.Quantity), g.Sum(i => i.LineTotal)))
            .OrderByDescending(p => p.Revenue)
            .Take(10)
            .ToList();

        var ordersByDay = orders
            .GroupBy(o => o.CreatedAt.ToString("yyyy-MM-dd"))
            .Select(g => new DailyCountDto(g.Key, g.Count(), g.Sum(o => o.Total)))
            .OrderBy(d => d.Date)
            .ToList();

        var clientsInPeriod = orders.Where(o => o.Client != null).Select(o => o.Client!).DistinctBy(c => c.Id).ToList();
        var newClients = clientsInPeriod.Count(c => c.Type == "Nueva" || string.IsNullOrEmpty(c.Type));
        var frequentClients = clientsInPeriod.Count(c => c.Type == "Frecuente");

        var topClients = orders
            .Where(o => o.Client != null && o.Status == Models.OrderStatus.Delivered)
            .GroupBy(o => new { o.Client!.Id, o.Client.Name })
            .Select(g => new TopClientDto(g.Key.Name, g.Count(), g.Sum(o => o.Total), g.Key.Id))
            .OrderByDescending(c => c.TotalSpent)
            .Take(10)
            .ToList();

        var supplierSummaries = await _db.Investments
            .Include(i => i.Supplier)
            .Where(i => i.Date >= startDate && i.Date < endDateExclusive)
            .GroupBy(i => i.Supplier.Name)
            .Select(g => new SupplierSummaryDto(
                g.Key,
                g.Sum(i => i.Amount * (i.ExchangeRate == 0 ? 1 : i.ExchangeRate)),
                g.Count()
            ))
            .ToListAsync();

        // ── 7. Performance ──
        var routes = await _db.DeliveryRoutes
            .Where(r => r.CreatedAt >= startDate && r.CreatedAt < endDateExclusive)
            .ToListAsync();

        var totalDeliveries = await _db.Deliveries
            .Where(d => d.DeliveryRoute.CreatedAt >= startDate && d.DeliveryRoute.CreatedAt < endDateExclusive)
            .CountAsync();

        var deliveredCount = await _db.Deliveries
            .Where(d => d.DeliveryRoute.CreatedAt >= startDate && d.DeliveryRoute.CreatedAt < endDateExclusive
                     && d.Status == DeliveryStatus.Delivered)
            .CountAsync();

        var successRate = totalDeliveries > 0 ? Math.Round((decimal)deliveredCount / totalDeliveries * 100, 1) : 0m;

        var deliveriesWithTime = await _db.Deliveries
            .Include(d => d.DeliveryRoute)
            .Where(d => d.Status == DeliveryStatus.Delivered && d.DeliveredAt != null && d.DeliveryRoute.StartedAt != null 
                     && d.DeliveredAt >= startDate && d.DeliveredAt < endDateExclusive)
            .Select(d => new { d.DeliveredAt, d.DeliveryRoute.StartedAt })
            .ToListAsync();

        var avgDeliveryTime = deliveriesWithTime.Any() 
            ? deliveriesWithTime.Average(d => (d.DeliveredAt!.Value - d.StartedAt!.Value).TotalMinutes) 
            : 0;

        var completedRoutes = routes.Where(r => r.Status == RouteStatus.Completed && r.StartedAt != null && r.CompletedAt != null).ToList();
        var avgRouteTime = completedRoutes.Any()
            ? completedRoutes.Average(r => (r.CompletedAt!.Value - r.StartedAt!.Value).TotalMinutes)
            : 0;

        // Door time (ArrivedAt → DeliveredAt)
        var deliveriesWithDoorTime = await _db.Deliveries
            .Where(d => d.Status == DeliveryStatus.Delivered && d.ArrivedAt != null && d.DeliveredAt != null
                     && d.DeliveredAt >= startDate && d.DeliveredAt < endDateExclusive)
            .Select(d => new { d.ArrivedAt, d.DeliveredAt })
            .ToListAsync();

        var avgDoorTime = deliveriesWithDoorTime.Any()
            ? deliveriesWithDoorTime.Average(d => (d.DeliveredAt!.Value - d.ArrivedAt!.Value).TotalMinutes)
            : 0;

        // ── 8. Comparativa con el periodo anterior ──
        var duration = endDateExclusive - startDate;
        var prevStartDate = startDate - duration;
        var prevEndDateExclusive = startDate;

        // Misma definición que 'revenue' (Delivered creados en el rango) para una comparativa justa.
        var prevPeriodRevenue = await _db.Orders
            .Where(o => o.Status == Models.OrderStatus.Delivered && o.CreatedAt >= prevStartDate && o.CreatedAt < prevEndDateExclusive)
            .SumAsync(o => (decimal?)o.Total) ?? 0m;

        var prevPeriodOrders = await _db.Orders
            .CountAsync(o => o.CreatedAt >= prevStartDate && o.CreatedAt < prevEndDateExclusive);

        return Ok(new ReportDto(
            TotalRevenue: revenue,
            TotalCollected: totalCollected,
            TotalInvestment: totalInvestment,
            TotalExpenses: driverExpenses,
            NetProfit: revenue - totalInvestment - driverExpenses,
            CashBalance: totalCollected - totalInvestment - driverExpenses, // Collected real
            TotalOrders: orders.Count(o => o.CreatedAt >= startDate && o.CreatedAt < endDateExclusive),
            PendingOrders: orders.Count(o => o.CreatedAt >= startDate && o.CreatedAt < endDateExclusive && o.Status == Models.OrderStatus.Pending),
            InRouteOrders: orders.Count(o => o.CreatedAt >= startDate && o.CreatedAt < endDateExclusive && o.Status == Models.OrderStatus.InRoute),
            DeliveredOrders: deliveredOrders.Count,
            NotDeliveredOrders: orders.Count(o => o.CreatedAt >= startDate && o.CreatedAt < endDateExclusive && o.Status == Models.OrderStatus.NotDelivered),
            CanceledOrders: orders.Count(o => o.CreatedAt >= startDate && o.CreatedAt < endDateExclusive && o.Status == Models.OrderStatus.Canceled),
            DeliveryOrders: orders.Count(o => o.CreatedAt >= startDate && o.CreatedAt < endDateExclusive && o.OrderType == OrderType.Delivery),
            PickUpOrders: orders.Count(o => o.CreatedAt >= startDate && o.CreatedAt < endDateExclusive && o.OrderType == OrderType.PickUp),
            AvgTicket: (decimal)(deliveredOrders.Count > 0 ? (double)Math.Round(deliveredOrders.Average(o => o.Total), 2) : 0),
            TopProducts: topProducts,
            OrdersByDay: ordersByDay,
            TotalRoutes: routes.Count,
            CompletedRoutes: completedRoutes.Count,
            SuccessRate: (decimal)(double)successRate,
            TotalDriverExpenses: driverExpenses,
            NewClients: newClients,
            FrequentClients: frequentClients,
            ActiveClients: clientsInPeriod.Count,
            TopClients: topClients,
            CashOrders: allPaymentsInRange.Count(p => p.Method == "Efectivo"),
            CashAmount: allPaymentsInRange.Where(p => p.Method == "Efectivo").Sum(p => p.Amount),
            TransferOrders: allPaymentsInRange.Count(p => p.Method == "Transferencia"),
            TransferAmount: allPaymentsInRange.Where(p => p.Method == "Transferencia").Sum(p => p.Amount),
            // "Otros" = todo lo que no es Efectivo ni Transferencia (Tarjeta, Depósito, OXXO, etc.).
            // Así el desglose siempre suma el total cobrado, sin importar el método.
            DepositOrders: allPaymentsInRange.Count(p => p.Method != "Efectivo" && p.Method != "Transferencia"),
            DepositAmount: allPaymentsInRange.Where(p => p.Method != "Efectivo" && p.Method != "Transferencia").Sum(p => p.Amount),
            UnassignedPaymentOrders: unassignedPaymentOrders.Count,
            UnassignedPaymentAmount: unassignedAmount,
            SupplierSummaries: supplierSummaries,
            AvgDeliveryTimeMinutes: Math.Round(avgDeliveryTime, 1),
            AvgRouteTimeMinutes: Math.Round(avgRouteTime, 1),
            AvgDoorTimeMinutes: Math.Round(avgDoorTime, 1),
            PrevPeriodRevenue: prevPeriodRevenue,
            PrevPeriodOrders: prevPeriodOrders
        ));
    }

    // ---------------------------------------------------------
    // ENDPOINTS DE TRACKING Y ACTUALIZACIÓN
    // ---------------------------------------------------------


    [HttpPatch("{id}/status")]
    public async Task<ActionResult<OrderSummaryDto>> UpdateStatus(int id, [FromBody] UpdateOrderStatusRequest req)
    {
        if (req == null) return BadRequest("No llegaron datos 😿");

        var order = await _db.Orders
            .Include(o => o.Items)
            .Include(o => o.Client)
            .Include(o => o.Payments)
            .FirstOrDefaultAsync(o => o.Id == id);

        if (order == null) return NotFound("Orden no encontrada");

        var settings = await _db.GetOrCreateTenantSettingsAsync();

        // 1. Process OrderType and ShippingCost changes FIRST
        if (!string.IsNullOrEmpty(req.OrderType) && Enum.TryParse<OrderType>(req.OrderType, true, out var newOrderType))
        {
            if (order.OrderType != newOrderType)
            {
                order.OrderType = newOrderType;
                if (newOrderType == OrderType.PickUp)
                {
                    order.ShippingCost = 0;
                }
                else if (newOrderType == OrderType.Delivery)
                {
                    // Ensure the fee is applied when switching to Delivery
                    order.ShippingCost = settings.DefaultShippingCost; 
                }
                order.Total = Math.Max(0, order.Subtotal + order.ShippingCost - order.DiscountAmount);
            }
        }

        // 2. Process Status changes
        Models.OrderStatus? parsedNewStatus = null;
        if (!string.IsNullOrEmpty(req.Status) && Enum.TryParse<Models.OrderStatus>(req.Status, true, out var parsedStatus))
        {
            parsedNewStatus = parsedStatus;
            int puntosCalculados = (int)(order.Total / 10m);

            // CASO A: Lo acaban de marcar como Entregado (+ PUNTOS)
            if (parsedNewStatus.Value == Models.OrderStatus.Delivered && order.Status != Models.OrderStatus.Delivered)
            {
                if (puntosCalculados > 0 && order.Client != null)
                {
                    _db.LoyaltyTransactions.Add(new LoyaltyTransaction
                    {
                        ClientId = order.Client.Id,
                        Points = puntosCalculados,
                        Reason = $"Compra Entregada #{order.Id}",
                        Date = DateTime.UtcNow
                    });

                    order.Client.CurrentPoints += puntosCalculados;
                    order.Client.LifetimePoints += puntosCalculados;

                    // Si la clienta era Nueva, la promovemos a Frecuente y sincronizamos caducidades
                    if (order.Client.Type != "Frecuente")
                    {
                        order.Client.Type = "Frecuente";
                        await _orderService.SyncOrderExpirationsAsync(order.Client.Id);
                    }
                }
            }
            // CASO B: Estaba Entregado y lo regresaron a Pendiente/Cancelado (- PUNTOS)
            else if (order.Status == Models.OrderStatus.Delivered && parsedNewStatus.Value != Models.OrderStatus.Delivered)
            {
                if (puntosCalculados > 0 && order.Client != null)
                {
                    _db.LoyaltyTransactions.Add(new LoyaltyTransaction
                    {
                        ClientId = order.Client.Id,
                        Points = -puntosCalculados, // Puntos Negativos
                        Reason = $"Reversión de estado de pedido #{order.Id}",
                        Date = DateTime.UtcNow
                    });

                    order.Client.CurrentPoints -= puntosCalculados;
                    order.Client.LifetimePoints -= puntosCalculados;
                }
            }

            // Al recuperar un pedido no entregado desde el cambio rápido de estado,
            // también debe soltarse de la ruta anterior para que no quede bloqueado.
            if (order.Status == Models.OrderStatus.NotDelivered
                && parsedNewStatus.Value == Models.OrderStatus.Pending)
            {
                DeliveryRetryPolicy.ReleaseForRetry(order);
            }
            else
            {
                // Aplicamos el cambio de estatus real a la orden
                order.Status = parsedNewStatus.Value;
            }
        }

        order.PostponedAt = req.PostponedAt;
        order.PostponedNote = req.PostponedNote;
        // Debe restar el descuento (premio canjeado, cumpleaños…): antes se
        // reescribía Subtotal + Envío y el descuento desaparecía en silencio
        // aunque los puntos de la clienta ya se hubieran descontado.
        order.Total = Math.Max(0, order.Subtotal + order.ShippingCost - order.DiscountAmount);

        await _db.SaveChangesAsync();

        // Enviar Push Notification basada en el nuevo estado
        if (parsedNewStatus.HasValue && parsedNewStatus.Value == EntregasApi.Models.OrderStatus.Shipped && order.Client != null)
        {
            await _pushService.SendNotificationToClientAsync(
                order.Client.Id, 
                "Tu pedido ha sido empacado 📦", 
                "Tu pedido está listo y empacado para entrega.", 
                $"/o/{order.AccessToken}");
        }
        else if (parsedNewStatus.HasValue && parsedNewStatus.Value == EntregasApi.Models.OrderStatus.Delivered && order.Client != null)
        {
            await _pushService.SendNotificationToClientAsync(
                order.Client.Id,
                "Pedido Entregado 🌸",
                $"¡Gracias por tu compra en {_currentBusiness.Current.Name}!",
                $"/o/{order.AccessToken}");
        }
        else if (parsedNewStatus.HasValue && parsedNewStatus.Value == EntregasApi.Models.OrderStatus.InRoute && order.Client != null)
        {
            await _pushService.SendNotificationToClientAsync(
                order.Client.Id, 
                "Pedido en Ruta ✨", 
                "Tu pedido ha salido y se encuentra en ruta de entrega", 
                $"/o/{order.AccessToken}");
        }

        return Ok(ExcelService.MapToSummary(order, order.Client, FrontendUrl));
    }

    /// <summary>
    /// Libera un pedido no entregado para programarlo de nuevo en otra ruta.
    /// Conserva las evidencias registradas; únicamente elimina la asociación operativa del pedido.
    /// </summary>
    [HttpPost("{id}/release-for-route")]
    public async Task<ActionResult<OrderSummaryDto>> ReleaseForRoute(int id)
    {
        var order = await _db.Orders
            .Include(o => o.Client)
            .Include(o => o.Items)
            .Include(o => o.Payments)
            .FirstOrDefaultAsync(o => o.Id == id);

        if (order == null) return NotFound("Orden no encontrada");
        if (order.Status is Models.OrderStatus.Delivered or Models.OrderStatus.Canceled)
            return BadRequest("Solo se pueden liberar pedidos pendientes de entrega.");

        var previousRouteId = order.DeliveryRouteId;
        DeliveryRetryPolicy.ReleaseForRetry(order);
        await _db.SaveChangesAsync();

        if (previousRouteId.HasValue)
        {
            var previousRoute = await _db.DeliveryRoutes.FindAsync(previousRouteId.Value);
            if (!string.IsNullOrWhiteSpace(previousRoute?.DriverToken))
            {
                await _hub.Clients.Group(SignalRGroupNames.Route(_tenant.ActiveBusinessId, previousRoute.DriverToken))
                    .SendAsync("RouteUpdated", new { id = previousRoute.Id });
            }
        }

        await _hub.Clients.Group(SignalRGroupNames.Admins(_tenant.ActiveBusinessId)).SendAsync("DeliveryUpdate", new
        {
            OrderId = order.Id,
            Status = Models.OrderStatus.Pending.ToString()
        });

        return Ok(ExcelService.MapToSummary(order, order.Client, FrontendUrl));
    }

    // -----------------------------------------------------------------------
    // NUEVOS ENDPOINTS (EDICIÓN TOTAL)
    // -----------------------------------------------------------------------

    /// <summary>PUT /api/orders/{id} - Actualiza detalles, cliente y estado</summary>
    [HttpPut("{id}")]
    public async Task<ActionResult<OrderSummaryDto>> UpdateOrderDetails(int id, [FromBody] UpdateOrderDetailsRequest req)
    {
        var order = await _db.Orders
            .Include(o => o.Client)
            .Include(o => o.Items)
            .Include(o => o.Payments)
            .FirstOrDefaultAsync(o => o.Id == id);

        if (order == null) return NotFound("Orden no encontrada");

        // Actualizamos datos del Cliente
        if (order.Client != null)
        {
            bool typeChanged = !string.IsNullOrEmpty(req.Type) && order.Client.Type != req.Type;

            // No sobrescribir datos opcionales del cliente si llegan vacíos/null:
            // la edición rápida desde el Kanban mandaba "" cuando el formulario no
            // incluía esos campos y borraba la BD.
            order.Client.Name = req.ClientName;
            order.Client.NormalizedName = TextNormalizer.NormalizeName(req.ClientName);
            if (!string.IsNullOrWhiteSpace(req.ClientAddress))
            {
                order.Client.Address = req.ClientAddress.Trim();
                order.Client.NormalizedAddress = TextNormalizer.NormalizeAddress(order.Client.Address);
            }
            if (!string.IsNullOrWhiteSpace(req.ClientPhone))
            {
                order.Client.Phone = req.ClientPhone.Trim();
                order.Client.NormalizedPhone = TextNormalizer.NormalizePhone(order.Client.Phone);
            }
            if (req.ClientFacebookProfileUrl != null)
            {
                order.Client.FacebookProfileUrl = string.IsNullOrWhiteSpace(req.ClientFacebookProfileUrl)
                    ? null
                    : req.ClientFacebookProfileUrl.Trim();
            }
            if (!string.IsNullOrEmpty(req.Type)) order.Client.Type = req.Type;

            // Si el tipo cambió, sincronizamos las caducidades de todos sus pedidos pendientes
            if (typeChanged)
            {
                await _orderService.SyncOrderExpirationsAsync(order.Client.Id);
            }
        }

        var settings = await _db.GetOrCreateTenantSettingsAsync();

        // Lógica de Tipo de Orden
        if (Enum.TryParse<OrderType>(req.OrderType, true, out var newType))
        {
            if (order.OrderType != newType)
            {
                order.OrderType = newType;
                if (newType == OrderType.PickUp) order.ShippingCost = 0;
                else order.ShippingCost = settings.DefaultShippingCost;
            }
        }

        // Edición de Shipping Cost. El "abono" legacy (AdvancePayment) ya no se escribe:
        // todos los cobros se registran como OrderPayment (libro de pagos) para que cuadren
        // con los reportes. Si llega req.AdvancePayment se ignora a propósito.
        if (req.ShippingCost.HasValue) order.ShippingCost = req.ShippingCost.Value;

        if (req.AlternativeAddress != null)
        {
            order.AlternativeAddress = ClientDataPolicy.NormalizeOptionalAddress(req.AlternativeAddress);
        }

        if (Enum.TryParse<Models.OrderStatus>(req.Status, true, out var newStatus))
        {
            order.Status = newStatus;
        }

        // SalesPeriod — permitir reasignar el corte desde edición
        if (req.SalesPeriodId.HasValue)
        {
            var periodExists = await _db.SalesPeriods.AnyAsync(p => p.Id == req.SalesPeriodId.Value);
            if (periodExists) order.SalesPeriodId = req.SalesPeriodId.Value;
        }
        else if (req.SalesPeriodId == null && order.SalesPeriodId.HasValue)
        {
            // Si mandan null explícitamente, desligar del corte
            order.SalesPeriodId = null;
        }

        order.PostponedAt = req.PostponedAt;
        order.PostponedNote = req.PostponedNote;
        order.Tags = req.Tags != null ? System.Text.Json.JsonSerializer.Serialize(req.Tags) : null;
        order.DeliveryTime = string.IsNullOrWhiteSpace(req.DeliveryTime) ? null : req.DeliveryTime.Trim();
        order.PickupDate = req.PickupDate;
        order.DeliveryInstructions = req.DeliveryInstructions;
        if (req.IsOpenDate.HasValue) order.IsOpenDate = req.IsOpenDate.Value;

        // Re-calculamos expiración si cambió la fecha de entrega o el tipo de clienta
        if (req.ClearScheduledDeliveryDate)
        {
            var autoDates = _orderService.CalculateOrderDates(order.Client?.Type ?? "Nueva", order.CreatedAt, null);
            order.ExpiresAt = autoDates.ExpiresAt;
            order.ScheduledDeliveryDate = autoDates.ScheduledDeliveryDate;
            order.IsOpenDate = false;
        }
        else if (req.ScheduledDeliveryDate.HasValue)
        {
            var manualDate = req.ScheduledDeliveryDate.Value;
            var finalDates = _orderService.CalculateOrderDates(order.Client?.Type ?? "Nueva", order.CreatedAt, manualDate);
            order.ExpiresAt = finalDates.ExpiresAt;
            // Si incluye hora específica, conservamos el instante UTC completo; si no, la fecha calculada.
            order.ScheduledDeliveryDate = manualDate.TimeOfDay != TimeSpan.Zero
                ? DateTime.SpecifyKind(manualDate.Kind == DateTimeKind.Local ? manualDate.ToUniversalTime() : manualDate, DateTimeKind.Utc)
                : finalDates.ScheduledDeliveryDate;
            order.IsOpenDate = false;
        }
        else if (!order.IsOpenDate)
        {
            var finalDates = _orderService.CalculateOrderDates(order.Client?.Type ?? "Nueva", order.CreatedAt, order.ScheduledDeliveryDate);
            order.ExpiresAt = finalDates.ExpiresAt;
            order.ScheduledDeliveryDate = finalDates.ScheduledDeliveryDate;
        }

        order.Total = Math.Max(0, order.Subtotal + order.ShippingCost - order.DiscountAmount);

        await _db.SaveChangesAsync();

        // ✨ Sincronización Admin-a-Admin
        await _hub.Clients.Group(SignalRGroupNames.Admins(_tenant.ActiveBusinessId)).SendAsync("DeliveryUpdate", new { OrderId = order.Id, Status = order.Status.ToString(), UpdatedBy = "Admin" });

        // ✨ Notificar al conductor si el pedido está en ruta activa
        if (order.DeliveryRouteId.HasValue)
        {
            var route = await _db.DeliveryRoutes.FindAsync(order.DeliveryRouteId.Value);
            if (route != null)
                await _hub.Clients.Group(SignalRGroupNames.Route(_tenant.ActiveBusinessId, route.DriverToken)).SendAsync("OrderDataChanged", new {
                    OrderId = order.Id,
                    ClientName = order.Client?.Name ?? "",
                    NewTotal = order.Total
                });
        }

        // Recargar nav prop para que MapToSummary incluya el nombre del corte
        await _db.Entry(order).Reference(o => o.SalesPeriod).LoadAsync();

        return Ok(ExcelService.MapToSummary(order, order.Client, FrontendUrl));
    }

    /// <summary>PATCH /api/orders/{id}/notified - Marca o desmarca que ya se le envió el enlace a la clienta</summary>
    [HttpPatch("{id}/notified")]
    public async Task<ActionResult<OrderSummaryDto>> SetNotified(int id, [FromBody] SetNotifiedRequest req)
    {
        var order = await _db.Orders
            .Include(o => o.Client)
            .Include(o => o.Items)
            .Include(o => o.Payments)
            .Include(o => o.SalesPeriod)
            .FirstOrDefaultAsync(o => o.Id == id);

        if (order == null) return NotFound("Orden no encontrada");

        order.NotifiedAt = req.Notified ? DateTime.UtcNow : null;
        await _db.SaveChangesAsync();

        return Ok(ExcelService.MapToSummary(order, order.Client, FrontendUrl));
    }

    /// <summary>
    /// PATCH /api/orders/{id}/packages - Declara rápidamente cuántas bolsas lleva el pedido
    /// y genera las bolsas con QR que falten (o lo marca "Sin bolsas" si TotalPackages = 0).
    /// </summary>
    [HttpPatch("{id}/packages")]
    public async Task<ActionResult<OrderSummaryDto>> SetPackages(int id, [FromBody] SetPackagesRequest req)
    {
        var order = await _db.Orders
            .Include(o => o.Client)
            .Include(o => o.Items)
            .Include(o => o.Payments)
            .Include(o => o.SalesPeriod)
            .Include(o => o.Packages)
            .AsSplitQuery()
            .FirstOrDefaultAsync(o => o.Id == id);

        if (order == null) return NotFound("Orden no encontrada");
        if (OrderPackagePolicy.ValidateTotal(req.TotalPackages) is { } packagesError)
            return BadRequest(packagesError);

        var packagesSync = OrderPackagePolicy.ApplyDeclaration(order, req.TotalPackages, req.Confirmed, DateTime.UtcNow);
        _db.OrderPackages.AddRange(packagesSync.Created);

        await _db.SaveChangesAsync();

        if (_hub != null && _tenant != null)
        {
            await _hub.Clients.Group(SignalRGroupNames.Admins(_tenant.ActiveBusinessId)).SendAsync("DeliveryUpdate", new
            {
                OrderId = order.Id,
                Status = order.Status.ToString(),
                UpdatedBy = "Admin"
            });
        }

        return Ok(ExcelService.MapToSummary(order, order.Client, FrontendUrl));
    }

    /// <summary>PUT /api/orders/{orderId}/items/{itemId} - Edita un producto específico</summary>
    [HttpPut("{orderId}/items/{itemId}")]
    public async Task<ActionResult<OrderSummaryDto>> UpdateOrderItem(int orderId, int itemId, [FromBody] UpdateOrderItemRequest req)
    {
        var order = await _db.Orders
            .Include(o => o.Items)
            .Include(o => o.Client)
            .Include(o => o.Payments)
            .FirstOrDefaultAsync(o => o.Id == orderId);

        if (order == null) return NotFound("Orden no encontrada");

        var item = order.Items.FirstOrDefault(i => i.Id == itemId);
        if (item == null) return NotFound("El producto no existe en esta orden");

        item.ProductName = req.ProductName;
        item.Quantity = req.Quantity;
        item.UnitPrice = req.UnitPrice;
        item.LineTotal = item.Quantity * item.UnitPrice;

        order.Subtotal = order.Items.Sum(i => i.LineTotal);
        order.Total = order.Subtotal + order.ShippingCost;

        await _db.SaveChangesAsync();

        // ✨ Sincronización Admin-a-Admin
        await _hub.Clients.Group(SignalRGroupNames.Admins(_tenant.ActiveBusinessId)).SendAsync("DeliveryUpdate", new { OrderId = order.Id, Status = order.Status.ToString(), UpdatedBy = "Admin" });

        // ✨ Notificar al conductor si el pedido está en ruta activa
        if (order.DeliveryRouteId.HasValue)
        {
            var route = await _db.DeliveryRoutes.FindAsync(order.DeliveryRouteId.Value);
            if (route != null)
                await _hub.Clients.Group(SignalRGroupNames.Route(_tenant.ActiveBusinessId, route.DriverToken)).SendAsync("OrderDataChanged", new {
                    OrderId = order.Id,
                    ClientName = order.Client?.Name ?? "",
                    NewTotal = order.Total
                });
        }

        return Ok(ExcelService.MapToSummary(order, order.Client, FrontendUrl));
    }

    /// <summary>POST /api/orders/{orderId}/items - Agrega un producto a un pedido existente</summary>
    [HttpPost("{orderId}/items")]
    public async Task<ActionResult<OrderSummaryDto>> AddOrderItem(int orderId, [FromBody] UpdateOrderItemRequest req)
    {
        var order = await _db.Orders
            .Include(o => o.Items)
            .Include(o => o.Client)
            .Include(o => o.Payments)
            .FirstOrDefaultAsync(o => o.Id == orderId);

        if (order == null) return NotFound("Orden no encontrada");

        var newItem = new OrderItem
        {
            ProductName = req.ProductName,
            Quantity = req.Quantity,
            UnitPrice = req.UnitPrice,
            LineTotal = req.Quantity * req.UnitPrice
        };

        order.Items.Add(newItem);
        order.Subtotal = order.Items.Sum(i => i.LineTotal);
        order.Total = order.Subtotal + order.ShippingCost;

        await _db.SaveChangesAsync();

        // ✨ Sincronización Admin-a-Admin
        await _hub.Clients.Group(SignalRGroupNames.Admins(_tenant.ActiveBusinessId)).SendAsync("DeliveryUpdate", new { OrderId = order.Id, Status = order.Status.ToString(), UpdatedBy = "Admin" });

        // ✨ Notificar al conductor si el pedido está en ruta activa
        if (order.DeliveryRouteId.HasValue)
        {
            var route = await _db.DeliveryRoutes.FindAsync(order.DeliveryRouteId.Value);
            if (route != null)
                await _hub.Clients.Group(SignalRGroupNames.Route(_tenant.ActiveBusinessId, route.DriverToken)).SendAsync("OrderDataChanged", new {
                    OrderId = order.Id,
                    ClientName = order.Client?.Name ?? "",
                    NewTotal = order.Total
                });
        }

        return Ok(ExcelService.MapToSummary(order, order.Client, FrontendUrl));
    }

    // -----------------------------------------------------------------------
    // FUSIÓN MANUAL DE PEDIDOS (misma clienta o clientas distintas)
    // -----------------------------------------------------------------------

    /// <summary>
    /// POST /api/orders/{id}/merge - Fusiona req.SourceOrderId DENTRO del pedido {id}: mueve
    /// artículos y pagos, recalcula el total del destino y deja el de origen como cascarón
    /// Cancelado (nunca se borra). Sirve tanto para dos pedidos de la misma clienta (duplicados)
    /// como para juntar el pedido de una clienta dentro del de otra (ej. "agrega lo de mi hija
    /// a mi bolsa") — en ese caso cada artículo movido queda etiquetado con su clienta original.
    /// </summary>
    [HttpPost("{id}/merge")]
    public async Task<ActionResult<OrderSummaryDto>> MergeOrders(int id, [FromBody] MergeOrdersRequest req)
    {
        var result = await _orderService.MergeOrdersAsync(
            id,
            req.SourceOrderId,
            mergeClients: req.MergeClients,
            useSourceClientName: req.UseSourceClientName);
        if (!result.Success) return BadRequest(new { message = result.Error });

        var merged = await _db.Orders
            .Include(o => o.Client)
            .Include(o => o.Items)
            .Include(o => o.Payments)
            .Include(o => o.SalesPeriod)
            .FirstOrDefaultAsync(o => o.Id == id);

        // ✨ Sincronización Admin-a-Admin
        await _hub.Clients.Group(SignalRGroupNames.Admins(_tenant.ActiveBusinessId)).SendAsync("DeliveryUpdate", new { OrderId = id, Status = merged!.Status.ToString(), UpdatedBy = "Admin" });

        return Ok(ExcelService.MapToSummary(merged!, merged!.Client, FrontendUrl));
    }

    // -----------------------------------------------------------------------
    // ENDPOINT DE LIMPIEZA DE DUPLICADOS (ADMIN)
    // -----------------------------------------------------------------------

    [HttpPost("admin/merge-duplicates")]
    public async Task<IActionResult> FixDuplicates()
    {
        // 1. Traemos TODOS los pedidos pendientes con sus clientes e items
        var allPending = await _db.Orders
            .Include(o => o.Client)
            .Include(o => o.Items)
            .Where(o => o.Status == Models.OrderStatus.Pending)
            .ToListAsync();

        // 2. Agrupamos por NOMBRE de clienta (limpiando espacios y mayúsculas)
        //    Así "Juana Perez" y "juana perez " serán la misma persona.
        var groupedByName = allPending
            .GroupBy(o => o.Client.Name.Trim().ToLower())
            .Where(g => g.Count() > 1) // Solo las que tengan duplicados
            .ToList();

        int fixedCount = 0;

        foreach (var group in groupedByName)
        {
            // Ordenamos por fecha: La más vieja será la "Maestra"
            var orders = group.OrderBy(o => o.CreatedAt).ToList();
            var masterOrder = orders.First();
            var duplicates = orders.Skip(1).ToList();

            foreach (var dup in duplicates)
            {
                // Mover items del duplicado al maestro
                foreach (var item in dup.Items.ToList()) // ToList para evitar error de modificación
                {
                    // Desligamos del pedido viejo y asignamos al nuevo
                    item.OrderId = masterOrder.Id;
                    masterOrder.Items.Add(item);
                }

                // Borramos el pedido duplicado
                _db.Orders.Remove(dup);

                // Opcional: Si el duplicado tenía un cliente diferente al maestro,
                // ese cliente se quedará "huérfano" (sin pedidos).
                // Podríamos borrarlo aquí, pero es más seguro dejarlo y limpiarlo luego.
            }

            // Recalcular totales
            masterOrder.Subtotal = masterOrder.Items.Sum(i => i.LineTotal);
            masterOrder.Total = masterOrder.Subtotal + masterOrder.ShippingCost;

            // Actualizar fecha para que suba en la lista
            masterOrder.CreatedAt = DateTime.UtcNow;

            fixedCount++;
        }

        await _db.SaveChangesAsync();
        return Ok($"¡Listo! Se fusionaron pedidos duplicados de {fixedCount} clientas por Nombre.");
    }

    // ---------------------------------------------------------
    // PAGOS (Libro de Transacciones)
    // ---------------------------------------------------------

    /// <summary>POST /api/orders/{id}/payments - Registra un pago</summary>
    [HttpPost("{id}/payments")]
    public async Task<ActionResult<OrderPaymentDto>> AddPayment(int id, [FromBody] AddPaymentRequest req)
    {
        var order = await _db.Orders
            .Include(o => o.Payments)
            .Include(o => o.Client)
            .Include(o => o.Items)
            .FirstOrDefaultAsync(o => o.Id == id);

        if (order == null) return NotFound("Orden no encontrada");
        if (req.Amount <= 0) return BadRequest("El monto debe ser mayor a 0");

        // Evita sobrepagos por dedazo (inflarían lo cobrado). Margen de 0.50 por redondeos.
        var currentBalance = order.Total - order.AmountPaid;
        if (req.Amount > currentBalance + 0.5m)
            return BadRequest($"El pago (${req.Amount:0.00}) excede el saldo pendiente (${currentBalance:0.00}).");

        // Si viene fecha de pago explícita la usamos (retroactivo); si no, usamos ahora.
        var paymentDate = req.PaymentDate.HasValue
            ? DateTime.SpecifyKind(req.PaymentDate.Value, DateTimeKind.Utc)
            : DateTime.UtcNow;

        var payment = new OrderPayment
        {
            OrderId = id,
            Amount = req.Amount,
            Method = req.Method,
            Date = paymentDate,
            RegisteredBy = req.RegisteredBy ?? "Admin",  // ✅ Default seguro
            Notes = req.Notes
        };

        _db.OrderPayments.Add(payment);

        // Si el pedido había sido entregado sin cobro y con este pago queda liquidado, limpiamos la bandera de adeudo.
        if (order.DeliveredWithoutPayment && currentBalance - req.Amount <= 0.01m)
        {
            order.DeliveredWithoutPayment = false;
            order.DeliveredWithoutPaymentAt = null;
        }

        await _db.SaveChangesAsync();

        // ✨ Sincronización Admin-a-Admin
        if (_hub != null && _tenant != null)
        {
            await _hub.Clients.Group(SignalRGroupNames.Admins(_tenant.ActiveBusinessId)).SendAsync("DeliveryUpdate", new {
                OrderId = id,
                Status = order.Status.ToString(),
                PaymentAdded = true,
                Amount = req.Amount,
                UpdatedBy = "Admin"
            });

            // ✨ Notificar al conductor: el saldo a cobrar cambió
            if (order.DeliveryRouteId.HasValue)
            {
                var route = await _db.DeliveryRoutes.FindAsync(order.DeliveryRouteId.Value);
                if (route != null)
                {
                    var totalPaid = order.Payments.Sum(p => p.Amount);
                    var balanceDue = Math.Max(0, order.Total - totalPaid);
                    await _hub.Clients.Group(SignalRGroupNames.Route(_tenant.ActiveBusinessId, route.DriverToken)).SendAsync("OrderDataChanged", new {
                        OrderId = id,
                        ClientName = order.Client?.Name ?? "",
                        NewTotal = order.Total,
                        BalanceDue = balanceDue,
                        ChangeType = "payment"
                    });
                }
            }
        }

        return Ok(new OrderPaymentDto(payment.Id, payment.OrderId, payment.Amount, payment.Method, payment.Date, payment.RegisteredBy, payment.Notes));
    }

    /// <summary>
    /// DELETE /api/orders/{orderId}/payments/{paymentId} — Quita un pago de forma segura.
    /// Bloquea pagos de cajas POS cerradas o cobros aprobados en Mercado Pago.
    /// </summary>
    [HttpDelete("{orderId}/payments/{paymentId}")]
    public async Task<IActionResult> DeletePayment(
        int orderId,
        int paymentId,
        [FromServices] IHttpClientFactory httpClientFactory)
    {
        var payment = await _db.OrderPayments
            .Include(p => p.CashRegisterSession)
            .FirstOrDefaultAsync(p => p.Id == paymentId && p.OrderId == orderId);

        if (payment == null) return NotFound("Pago no encontrado");

        string? mpStatus = null;
        var mpId = OrderPaymentPolicy.TryGetMercadoPagoId(payment.Notes);
        if (mpId.HasValue)
        {
            var lookup = await GetMercadoPagoStatusAsync(httpClientFactory, mpId.Value);
            if (lookup.Failed)
                return StatusCode(502, new { message = "No pude verificar este pago con Mercado Pago. Intenta de nuevo en un momento." });
            mpStatus = lookup.Status;
        }

        var decision = OrderPaymentPolicy.EvaluateRemoval(payment.CashRegisterSession?.Status, mpStatus);
        var blockMessage = OrderPaymentPolicy.BlockMessage(decision);
        if (blockMessage != null)
            return Conflict(new { message = blockMessage });

        _logger.LogWarning(
            "[Payments] Pago #{PaymentId} (${Amount} {Method}, por {RegisteredBy}, MP: {MpStatus}) eliminado del pedido #{OrderId}",
            payment.Id, payment.Amount, payment.Method, payment.RegisteredBy, mpStatus ?? "n/a", orderId);

        _db.OrderPayments.Remove(payment);
        await _db.SaveChangesAsync();

        var affectedOrder = await _db.Orders
            .Include(o => o.Payments)
            .Include(o => o.Client)
            .FirstOrDefaultAsync(o => o.Id == orderId);

        await _hub.Clients.Group(SignalRGroupNames.Admins(_tenant.ActiveBusinessId)).SendAsync("DeliveryUpdate", new
        {
            OrderId = orderId,
            Status = affectedOrder?.Status.ToString(),
            PaymentRemoved = true,
            Amount = payment.Amount,
            UpdatedBy = "Admin"
        });

        if (affectedOrder?.DeliveryRouteId.HasValue == true)
        {
            var route = await _db.DeliveryRoutes.FindAsync(affectedOrder.DeliveryRouteId.Value);
            if (route != null)
            {
                var totalPaid = affectedOrder.Payments.Sum(p => p.Amount);
                var balanceDue = Math.Max(0, affectedOrder.Total - totalPaid);
                await _hub.Clients.Group(SignalRGroupNames.Route(_tenant.ActiveBusinessId, route.DriverToken)).SendAsync("OrderDataChanged", new
                {
                    OrderId = orderId,
                    ClientName = affectedOrder.Client?.Name ?? "",
                    NewTotal = affectedOrder.Total,
                    BalanceDue = balanceDue,
                    ChangeType = "payment"
                });
            }
        }

        return Ok(new
        {
            message = decision == OrderPaymentPolicy.RemovalDecision.AllowButMayReturn
                ? "Pago quitado. Ojo: Mercado Pago aún lo tiene en revisión; si lo aprueba, se volverá a registrar solo."
                : "Pago quitado.",
            mercadoPagoStatus = mpStatus
        });
    }

    private async Task<(string? Status, bool Failed)> GetMercadoPagoStatusAsync(
        IHttpClientFactory httpClientFactory, long mercadoPagoPaymentId)
    {
        var mpAccessToken = _currentBusiness.Current?.MercadoPagoAccessToken;
        if (string.IsNullOrWhiteSpace(mpAccessToken))
        {
            return (null, false);
        }

        try
        {
            using var client = httpClientFactory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(10);
            client.DefaultRequestHeaders.Add("Authorization", $"Bearer {mpAccessToken}");

            var response = await client.GetAsync($"https://api.mercadopago.com/v1/payments/{mercadoPagoPaymentId}");
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                return (null, false);
            if (!response.IsSuccessStatusCode)
                return (null, true);

            using var doc = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var status = doc.RootElement.TryGetProperty("status", out var statusEl) ? statusEl.GetString() : null;
            return (status, false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Payments] Error consultando MP#{MpId}", mercadoPagoPaymentId);
            return (null, true);
        }
    }

    // ---------------------------------------------------------
    // 🕵️‍♂️ ENDPOINT DE DIAGNÓSTICO (SOLO PARA VER QUÉ PASA)
    // ---------------------------------------------------------

    [HttpGet("debug/pending")]
    public async Task<IActionResult> DebugPendingOrders()
    {
        // 1. Traer TODOS los pedidos que NO han sido entregados ni cancelados
        var activeOrders = await _db.Orders
            .Include(o => o.Client)
            .Where(o => o.Status == Models.OrderStatus.Pending)
            .OrderBy(o => o.Client.Name)
            .Select(o => new
            {
                OrderId = o.Id,
                ClientNameRaw = o.Client.Name, // Nombre tal cual está en DB
                ClientNameNormalized = o.Client.Name.Trim().ToLower(), // Nombre como lo compara el fusionador
                o.Status,
                o.CreatedAt,
                o.Total,
                ItemsCount = o.Items.Count
            })
            .ToListAsync();

        // 2. Agruparlos nosotros mismos para ver quién tiene más de 1
        var duplicates = activeOrders
            .GroupBy(x => x.ClientNameNormalized)
            .Where(g => g.Count() > 1)
            .Select(g => new
            {
                Name = g.Key,
                Count = g.Count(),
                Orders = g.ToList()
            })
            .ToList();

        return Ok(new
        {
            Message = $"Hay {activeOrders.Count} pedidos pendientes en total.",
            PotentialDuplicates = duplicates.Count, // Si esto es 0, es que no hay nada que fusionar
            DuplicateDetails = duplicates,
            AllPendingList = activeOrders // Aquí verás la lista completa
        });
    }

    /// <summary>GET /api/orders/common-products - Sugerencias inteligentes</summary>
    [HttpGet("common-products")]
    public async Task<ActionResult<List<CommonProductDto>>> GetCommonProducts()
    {
        // Optimizamos: Obtenemos los nombres y conteos con una sola agregación agrupada.
        // El UnitPrice lo promediamos o tomamos el máximo para evitar el First() masivo.
        var products = await _db.OrderItems
            .GroupBy(i => i.ProductName)
            .Select(g => new {
                Name = g.Key,
                Count = g.Count(),
                // Simplificamos para que SQL sea ultra-rápido:
                Price = g.Max(i => i.UnitPrice) 
            })
            .OrderByDescending(p => p.Count)
            .Take(50)
            .ToListAsync();

        var result = products.Select(p => new CommonProductDto(p.Name, p.Count, p.Price)).ToList();

        return Ok(result);
    }

    /// <summary>GET /api/orders/capture-settings - Configuracion para capturar pedidos.</summary>
    [HttpGet("capture-settings")]
    public async Task<ActionResult<OrderCaptureSettingsDto>> GetCaptureSettings()
    {
        var settings = await _db.GetOrCreateTenantSettingsAsync();
        return Ok(new OrderCaptureSettingsDto(settings.DefaultShippingCost));
    }

    // ---------------------------------------------------------
    // 📦 LOGÍSTICA DE BOLSAS Y ETIQUETAS (SISTEMA ANTI-PÉRDIDAS)
    // ---------------------------------------------------------

    /// <summary>GET /api/orders/{id}/packages - Lista las bolsas de un pedido</summary>
    [HttpGet("{id}/packages")]
    public async Task<ActionResult<List<OrderPackageDto>>> GetPackages(int id)
    {
        var packages = await _db.OrderPackages
            .Where(p => p.OrderId == id)
            .OrderBy(p => p.PackageNumber)
            .Select(p => new OrderPackageDto(
                p.Id,
                p.PackageNumber,
                p.QrCodeValue,
                p.Status.ToString(),
                p.CreatedAt,
                p.LoadedAt,
                p.DeliveredAt,
                p.ReturnedAt,
                p.MediaSize.ToString()))
            .ToListAsync();

        return Ok(packages);
    }

    /// <summary>POST /api/orders/{id}/packages/generate - Crea bolsas nuevas e imprime QRs</summary>
    [HttpPost("{id}/packages/generate")]
    public async Task<IActionResult> GeneratePackages(int id, [FromBody] GeneratePackagesRequest req)
    {
        if (req.Count <= 0) return BadRequest("Debe generar al menos 1 bolsa.");

        if (!TryParseLabelMediaSize(req.MediaSize, out var mediaSize))
        {
            return BadRequest("El formato de etiqueta no es válido.");
        }

        var order = await _db.Orders
            .Include(o => o.Packages)
            .FirstOrDefaultAsync(o => o.Id == id);

        if (order == null) return NotFound("Pedido no encontrado.");

        if (OrderPackagePolicy.ValidateAddition(order.Packages.Count, req.Count) is { } tooManyMessage)
            return BadRequest(tooManyMessage);

        var newPackages = OrderPackagePolicy.AddPackages(order, req.Count, DateTime.UtcNow, mediaSize).Created;
        _db.OrderPackages.AddRange(newPackages);

        await _db.SaveChangesAsync();

        if (_hub != null && _tenant != null)
        {
            await _hub.Clients.Group(SignalRGroupNames.Admins(_tenant.ActiveBusinessId)).SendAsync("DeliveryUpdate", new
            {
                OrderId = order.Id,
                Status = order.Status.ToString(),
                UpdatedBy = "Admin"
            });
        }

        var result = newPackages.Select(p => new OrderPackageDto(p.Id, p.PackageNumber, p.QrCodeValue, p.Status.ToString(), p.CreatedAt, p.LoadedAt, p.DeliveredAt, p.ReturnedAt, p.MediaSize.ToString()));
        return Ok(result);
    }

    /// <summary>
    /// DELETE /api/orders/{id}/packages/{packageId} - Borra una bolsa Packed generada por error.
    /// </summary>
    [HttpDelete("{id}/packages/{packageId}")]
    public async Task<ActionResult<List<OrderPackageDto>>> DeletePackage(int id, Guid packageId)
    {
        var order = await _db.Orders
            .Include(o => o.Packages)
            .FirstOrDefaultAsync(o => o.Id == id);

        if (order == null) return NotFound("Pedido no encontrado.");

        var package = order.Packages.FirstOrDefault(p => p.Id == packageId);
        if (package == null) return NotFound("Esa bolsa no existe en este pedido.");

        if (package.Status != PackageTrackingStatus.Packed)
            return BadRequest($"La bolsa {package.PackageNumber} ya se movió (cargada o entregada) y no se puede borrar. 🥺");

        _db.OrderPackages.Remove(package);
        order.Packages.Remove(package);

        var remaining = order.Packages.ToList();
        order.TotalPackages = remaining.Count;
        order.IsFullyPacked = remaining.Any();
        order.IsFullyLoaded = remaining.Any() && remaining.All(p =>
            p.Status is PackageTrackingStatus.Loaded or PackageTrackingStatus.Delivered);

        await _db.SaveChangesAsync();

        if (_hub != null && _tenant != null)
        {
            await _hub.Clients.Group(SignalRGroupNames.Admins(_tenant.ActiveBusinessId)).SendAsync("DeliveryUpdate", new
            {
                OrderId = order.Id,
                Status = order.Status.ToString(),
                UpdatedBy = "Admin"
            });
        }

        var result = remaining
            .OrderBy(p => p.PackageNumber)
            .Select(p => new OrderPackageDto(p.Id, p.PackageNumber, p.QrCodeValue, p.Status.ToString(), p.CreatedAt, p.LoadedAt, p.DeliveredAt, p.ReturnedAt, p.MediaSize.ToString()))
            .ToList();

        return Ok(result);
    }

    // ═══════════════════════════════════════════
    //  AVISOS DE PAGO POR CONFIRMAR (CLIENTA -> DUEÑA)
    // ═══════════════════════════════════════════

    [HttpGet("payment-reports/pending")]
    public async Task<ActionResult<List<OrderPaymentReportDto>>> GetPendingPaymentReports()
    {
        var reports = await _db.OrderPaymentReports
            .Include(r => r.Order).ThenInclude(o => o.Client)
            .Include(r => r.Order).ThenInclude(o => o.Payments)
            .Where(r => r.Status == PaymentReportStatus.Pending)
            .OrderByDescending(r => r.CreatedAt)
            .ToListAsync();

        return Ok(reports.Select(r => new OrderPaymentReportDto(
            r.Id, r.OrderId, r.Amount, r.Method, r.Reference, r.Notes,
            r.ProofImageUrl, r.Status.ToString(), r.CreatedAt, r.ReviewedAt, r.RejectionReason,
            ClientName: r.Order.Client?.Name,
            ClientPhone: r.Order.Client?.Phone,
            OrderTotal: r.Order.Total,
            OrderBalanceDue: r.Order.BalanceDue
        )).ToList());
    }

    [HttpGet("{id:int}/payment-reports")]
    public async Task<ActionResult<List<OrderPaymentReportDto>>> GetOrderPaymentReports(int id)
    {
        var reports = await _db.OrderPaymentReports
            .Where(r => r.OrderId == id)
            .OrderByDescending(r => r.CreatedAt)
            .Select(r => new OrderPaymentReportDto(
                r.Id, r.OrderId, r.Amount, r.Method, r.Reference, r.Notes,
                r.ProofImageUrl, r.Status.ToString(), r.CreatedAt, r.ReviewedAt, r.RejectionReason,
                null, null, null, null))
            .ToListAsync();

        return Ok(reports);
    }

    [HttpPost("payment-reports/{reportId:int}/confirm")]
    public async Task<IActionResult> ConfirmPaymentReport(int reportId)
    {
        var report = await _db.OrderPaymentReports
            .Include(r => r.Order).ThenInclude(o => o.Payments)
            .Include(r => r.Order).ThenInclude(o => o.Client)
            .FirstOrDefaultAsync(r => r.Id == reportId);

        if (report == null) return NotFound(new { message = "Aviso de pago no encontrado." });
        if (report.Status == PaymentReportStatus.Confirmed)
            return Ok(new { message = "Este pago ya había sido confirmado." });
        if (report.Status == PaymentReportStatus.Rejected)
            return BadRequest(new { message = "Este aviso de pago ya fue rechazado." });

        var order = report.Order;
        var noteParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(report.Reference)) noteParts.Add(report.Reference);
        if (!string.IsNullOrWhiteSpace(report.Notes)) noteParts.Add(report.Notes);

        var payment = new OrderPayment
        {
            BusinessId = order.BusinessId,
            OrderId = order.Id,
            Amount = report.Amount,
            Method = report.Method,
            Date = DateTime.UtcNow,
            RegisteredBy = "Admin (Confirmado)",
            Notes = noteParts.Count > 0 ? string.Join(" | ", noteParts) : "Confirmado por la vendedora"
        };
        var balanceBeforePayment = order.BalanceDue;
        _db.OrderPayments.Add(payment);

        if (order.DeliveredWithoutPayment && balanceBeforePayment - report.Amount <= 0.01m)
        {
            order.DeliveredWithoutPayment = false;
            order.DeliveredWithoutPaymentAt = null;
        }

        if (order.Status is Models.OrderStatus.Pending or Models.OrderStatus.Postponed)
        {
            order.Status = Models.OrderStatus.Confirmed;
        }

        await _db.SaveChangesAsync();

        report.Status = PaymentReportStatus.Confirmed;
        report.ReviewedAt = DateTime.UtcNow;
        report.ReviewedBy = User.Identity?.Name ?? "Admin";
        report.ConfirmedPaymentId = payment.Id;
        await _db.SaveChangesAsync();

        await _hub.Clients.Group(SignalRGroupNames.Admins(_tenant.ActiveBusinessId)).SendAsync("DeliveryUpdate", new
        {
            OrderId = order.Id,
            Status = order.Status.ToString(),
            ChangeType = "payment_confirmed",
            ClientName = order.Client?.Name,
            AmountPaid = report.Amount
        });

        await _hub.Clients.Group(SignalRGroupNames.Order(order.BusinessId, order.AccessToken)).SendAsync("DeliveryUpdate", new
        {
            OrderId = order.Id,
            Status = order.Status.ToString(),
            ChangeType = "payment_confirmed",
            AmountPaid = report.Amount
        });

        if (order.DeliveryRouteId.HasValue)
        {
            var route = await _db.DeliveryRoutes.FindAsync(order.DeliveryRouteId.Value);
            if (route != null)
            {
                var totalPaid = (order.Payments?.Sum(p => p.Amount) ?? 0m) + order.AdvancePayment;
                await _hub.Clients.Group(SignalRGroupNames.Route(_tenant.ActiveBusinessId, route.DriverToken)).SendAsync("OrderDataChanged", new
                {
                    OrderId = order.Id,
                    ClientName = order.Client?.Name ?? "",
                    NewTotal = order.Total,
                    BalanceDue = Math.Max(0m, order.Total - totalPaid),
                    ChangeType = "payment"
                });
            }
        }

        try
        {
            await _pushService.SendNotificationToClientAsync(
                order.ClientId,
                "💖 ¡Pago confirmado!",
                $"Confirmamos tu pago de ${report.Amount:N2} en tu pedido #{(order.OrderNumber > 0 ? order.OrderNumber : order.Id)}.",
                url: $"/pedido/{order.AccessToken}",
                tag: "payment-confirmed");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "No se pudo notificar a la clienta del pago confirmado {ReportId}", reportId);
        }

        return Ok(new
        {
            message = "Pago confirmado y aplicado al pedido 💖",
            paymentId = payment.Id,
            orderId = order.Id,
            balanceDue = order.BalanceDue
        });
    }

    [HttpPost("payment-reports/{reportId:int}/reject")]
    public async Task<IActionResult> RejectPaymentReport(int reportId, [FromBody] RejectPaymentReportRequest? req)
    {
        var report = await _db.OrderPaymentReports
            .Include(r => r.Order)
            .FirstOrDefaultAsync(r => r.Id == reportId);

        if (report == null) return NotFound(new { message = "Aviso de pago no encontrado." });
        if (report.Status != PaymentReportStatus.Pending)
            return BadRequest(new { message = "Este aviso de pago ya fue revisado." });

        report.Status = PaymentReportStatus.Rejected;
        report.ReviewedAt = DateTime.UtcNow;
        report.ReviewedBy = User.Identity?.Name ?? "Admin";
        report.RejectionReason = string.IsNullOrWhiteSpace(req?.Reason)
            ? "No se reflejó el pago en la cuenta. Por favor verifica tu comprobante."
            : req.Reason.Trim();

        await _db.SaveChangesAsync();

        await _hub.Clients.Group(SignalRGroupNames.Order(report.Order.BusinessId, report.Order.AccessToken)).SendAsync("DeliveryUpdate", new
        {
            OrderId = report.OrderId,
            ChangeType = "payment_rejected"
        });

        try
        {
            await _pushService.SendNotificationToClientAsync(
                report.Order.ClientId,
                "⚠️ Revisa tu comprobante de pago",
                report.RejectionReason,
                url: $"/pedido/{report.Order.AccessToken}",
                tag: "payment-rejected");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "No se pudo notificar a la clienta del rechazo de pago {ReportId}", reportId);
        }

        return Ok(new { message = "Aviso de pago rechazado." });
    }

    /// <summary>Convierte el formato opcional del request; null = Shipping4x6 (default).</summary>
    private static bool TryParseLabelMediaSize(string? value, out LabelMediaSize mediaSize)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            mediaSize = LabelMediaSize.Shipping4x6;
            return true;
        }

        if (Enum.TryParse(value, ignoreCase: true, out mediaSize))
        {
            return true;
        }

        mediaSize = LabelMediaSize.Shipping4x6;
        return false;
    }

    /// <summary>POST /api/orders/packages/scan - El motor del escáner nativo</summary>
    [HttpPost("packages/scan")]
    public async Task<IActionResult> ScanPackage([FromBody] ScanPackageRequest req)
    {
        // 1. Buscamos el QR en 1 milisegundo gracias al Índice Único
        var package = await _db.OrderPackages
            .Include(p => p.Order)
            .ThenInclude(o => o.Packages) // Traemos a sus hermanas para validar si ya están todas
            .FirstOrDefaultAsync(p => p.QrCodeValue == req.QrCodeValue);

        if (package == null) return NotFound(new { message = "Código QR no reconocido. Esta bolsa no es nuestra." });

        string successMessage = "";

        // 2. Máquina de Estados: ¿Qué está haciendo el chofer?
        if (req.Action.Equals("Load", StringComparison.OrdinalIgnoreCase))
        {
            if (package.Status >= PackageTrackingStatus.Loaded)
                return BadRequest(new { message = $"La bolsa {package.PackageNumber} ya estaba cargada en la camioneta." });

            package.Status = PackageTrackingStatus.Loaded;
            package.LoadedAt = DateTime.UtcNow;
            successMessage = $"Bolsa {package.PackageNumber} cargada con éxito.";
        }
        else if (req.Action.Equals("Deliver", StringComparison.OrdinalIgnoreCase))
        {
            if (package.Status == PackageTrackingStatus.Packed)
                return BadRequest(new { message = $"¡Peligro! Intentas entregar la bolsa {package.PackageNumber} pero el sistema no registra que la hayas subido a la camioneta." });

            if (package.Status == PackageTrackingStatus.Delivered)
                return BadRequest(new { message = $"La bolsa {package.PackageNumber} ya había sido entregada." });

            package.Status = PackageTrackingStatus.Delivered;
            package.DeliveredAt = DateTime.UtcNow;
            successMessage = $"Bolsa {package.PackageNumber} entregada a {package.Order.Client?.Name}.";
        }
        else
        {
            return BadRequest("Acción no válida. Usa 'Load' o 'Deliver'.");
        }

        // 3. Auditoría Maestra: ¿Ya terminamos con este pedido?
        var order = package.Order;

        // Revisa si TODAS las bolsas de este pedido ya están al menos 'Loaded'
        bool allLoaded = order.Packages.All(p => p.Status >= PackageTrackingStatus.Loaded);
        order.IsFullyLoaded = allLoaded;

        // Opcional: Si se escanean todas como Deliver, pasar la orden entera a Delivered automáticamente
        bool allDelivered = order.Packages.All(p => p.Status == PackageTrackingStatus.Delivered);
        if (allDelivered && order.Status != Models.OrderStatus.Delivered)
        {
            order.Status = Models.OrderStatus.Delivered;
            // Aquí podrías sumar puntos de lealtad llamando a tu lógica si lo deseas
        }

        await _db.SaveChangesAsync();

        return Ok(new
        {
            message = successMessage,
            orderId = order.Id,
            packageNumber = package.PackageNumber,
            totalPackages = order.TotalPackages,
            allPackagesLoaded = allLoaded,
            allPackagesDelivered = allDelivered
        });
    }

    [HttpDelete("wipe")]
    [Authorize]
    public async Task<IActionResult> WipeAllOrders()
    {
        await _db.OrderPayments.ExecuteDeleteAsync();
        await _db.OrderItems.ExecuteDeleteAsync();
        await _db.Deliveries.ExecuteDeleteAsync();
        await _db.Orders.ExecuteDeleteAsync();
        return NoContent();
    }
}
