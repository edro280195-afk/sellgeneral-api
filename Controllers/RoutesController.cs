using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using EntregasApi.Data;
using EntregasApi.DTOs;
using EntregasApi.Models;
using EntregasApi.Hubs; // <--- Importante
using EntregasApi.Services;

namespace EntregasApi.Controllers;

[ApiController]
[Route("api/[controller]")]
[Authorize(Policy = AuthorizationPolicies.RoutesAccess)]
public class RoutesController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly ITokenService _tokenService;
    private readonly IConfiguration _config;
    private readonly IHubContext<DeliveryHub> _hub;
    private readonly IPushNotificationService _push;
    private readonly IGeminiService _geminiService;
    private readonly IElevenLabsTtsService _tts;
    private readonly IRouteOptimizerService _optimizer;
    private readonly ILogger<RoutesController> _logger;
    private readonly ICurrentTenant _tenant;
    private readonly ICurrentBusiness _currentBusiness;
    private readonly IEntitlementService _entitlements;

    public RoutesController(AppDbContext db, ITokenService tokenService, IConfiguration config, IHubContext<DeliveryHub> hub, IPushNotificationService push, IGeminiService geminiService, IElevenLabsTtsService tts, IRouteOptimizerService optimizer, ILogger<RoutesController> logger, ICurrentTenant tenant, ICurrentBusiness currentBusiness, IEntitlementService entitlements)
    {
        _db = db;
        _tokenService = tokenService;
        _config = config;
        _hub = hub;
        _push = push;
        _geminiService = geminiService;
        _tts = tts;
        _optimizer = optimizer;
        _logger = logger;
        _tenant = tenant;
        _currentBusiness = currentBusiness;
        _entitlements = entitlements;
    }

    /// <summary>
    /// Avisa SOLO al chofer de esa ruta (por el token de su ruta). Antes los cambios
    /// de una ruta se mandaban a todos los choferes del negocio, y un chofer recibía
    /// avisos de rutas que no eran suyas.
    /// </summary>
    private Task NotifyRouteDriverAsync(DeliveryRoute route, string title, string body, Dictionary<string, string>? data = null)
    {
        return string.IsNullOrEmpty(route.DriverToken)
            ? Task.CompletedTask
            : _push.NotifyDriverFcmAsync(route.DriverToken, title, body, data);
    }

    /// <summary>Dominio público del negocio activo (antes el fijo App:FrontendUrl).</summary>
    private async Task<string> FrontendUrlAsync()
    {
        var business = await _currentBusiness.GetAsync();
        return PublicLinkUrlResolver.ResolveTenantBaseUrl(business, _config);
    }

    /// <summary>Depot/centro de ruta del negocio activo (antes el fijo Cami:RouteCenter).</summary>
    private async Task<(double lat, double lng)> DepotCenterAsync()
    {
        var b = await _currentBusiness.GetAsync();
        var lat = b.DepotLat != 0 ? b.DepotLat : _config.GetValue<double>("Cami:RouteCenterLat", 27.4861);
        var lng = b.DepotLng != 0 ? b.DepotLng : _config.GetValue<double>("Cami:RouteCenterLng", -99.5069);
        return (lat, lng);
    }

    /// <summary>POST /api/routes - Crear ruta con órdenes y/o tandas seleccionadas. Optimiza localmente por coordenadas.</summary>
    [HttpPost]
    public async Task<ActionResult<CreateRouteResponse>> Create(CreateRouteRequest req)
    {
        var distinctOrderIds = (req.OrderIds ?? new List<int>()).Distinct().ToList();
        var distinctTandaIds = (req.TandaParticipantIds ?? new List<Guid>()).Distinct().ToList();

        if (distinctOrderIds.Count == 0 && distinctTandaIds.Count == 0)
            return BadRequest("Selecciona al menos un pedido o una tanda.");

        var (orders, tandas, skipped) = await ValidateAndPartitionAsync(distinctOrderIds, distinctTandaIds);

        if (orders.Count == 0 && tandas.Count == 0)
        {
            return BadRequest(new
            {
                message = "Ningún pedido ni tanda es válido para esta ruta.",
                skipped
            });
        }

        if (!req.Force)
        {
            var withoutPackages = orders.Where(o => !o.PackagesConfirmed && !o.TotalPackages.HasValue).ToList();
            if (withoutPackages.Count > 0)
            {
                return BadRequest(new
                {
                    code = "PACKAGES_REQUIRED",
                    message = withoutPackages.Count == 1
                        ? $"El pedido de {withoutPackages[0].Client?.Name ?? "esta clienta"} no tiene bolsas capturadas. Agrégalas antes de mandarlo a ruta 🛍️"
                        : $"{withoutPackages.Count} pedidos no tienen bolsas capturadas. Agrégalas antes de mandarlos a ruta 🛍️",
                    orders = withoutPackages.Select(o => new
                    {
                        id = o.Id,
                        clientName = o.Client?.Name ?? $"#{o.Id}",
                        totalPackages = o.TotalPackages
                    }).ToList()
                });
            }
        }

        var activeDriverCount = await _db.DeliveryRoutes.CountAsync(r =>
            r.Status == RouteStatus.Pending || r.Status == RouteStatus.Active);
        try
        {
            await _entitlements.EnsureWithinLimitAsync(LimitKey.MaxDrivers, activeDriverCount);
        }
        catch (EntitlementLimitExceededException ex)
        {
            return EntitlementPaymentRequired(ex);
        }

        // Resolver coordenadas: stops para el optimizer
        var allStops = BuildOrderRouteStops(orders);
        foreach (var p in tandas)
            allStops.Add(new RouteStop($"tanda:{p.Id}", p.Client?.Latitude, p.Client?.Longitude));

        // Si el frontend ya optimizó, respetamos su orden. Si no, llamamos a Google Routes.
        List<string> orderedIds;
        if (req.PreOptimized)
        {
            // OrderedStopIds conserva también el intercalado entre pedidos y
            // tandas. Si un cliente anterior no lo envía, mantenemos el orden
            // legado (pedidos y después tandas) sin romper compatibilidad.
            var preferredOrder = req.OrderedStopIds is { Count: > 0 }
                ? req.OrderedStopIds
                : orders.Where(order => distinctOrderIds.Contains(order.Id))
                    .Select(StopIdForOrder)
                    .Concat(distinctTandaIds.Select(g => $"tanda:{g}"));
            orderedIds = RouteStopOrderResolver.Resolve(allStops, preferredOrder);
        }
        else
        {
            var center = await DepotCenterAsync();
            var optimized = await _optimizer.OptimizeAsync(allStops, center.lat, center.lng);
            orderedIds = optimized.OrderedStopIds;
        }

        var strategy = _db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await _db.Database.BeginTransactionAsync();
            try
            {
            var customName = req.Name?.Trim();
            if (customName is { Length: > 100 }) customName = customName[..100];

            var route = new DeliveryRoute
            {
                DriverToken = _tokenService.GenerateAccessToken(),
                Status = RouteStatus.Pending,
                CreatedAt = DateTime.UtcNow,
                Name = !string.IsNullOrWhiteSpace(customName) ? customName : $"Ruta {DateTime.Now:dd/MM HH:mm}",
                ScheduledDate = DateTime.SpecifyKind(DateTime.Today, DateTimeKind.Utc)
            };
            _db.DeliveryRoutes.Add(route);

            int sortOrder = 1;

            foreach (var stopId in orderedIds)
            {
                if (stopId.StartsWith("bag:"))
                {
                    var consolidationId = int.Parse(stopId.Substring(4));
                    var members = orders.Where(order => order.OrderConsolidationId == consolidationId).ToList();
                    if (members.Count == 0) continue;

                    foreach (var order in members)
                        _db.Deliveries.Add(DeliveryRetryPolicy.CreateForRoute(order, route, sortOrder));

                    sortOrder++;
                }
                else if (stopId.StartsWith("order:"))
                {
                    var orderId = int.Parse(stopId.Substring(6));
                    var order = orders.FirstOrDefault(o => o.Id == orderId);
                    if (order == null) continue;

                    _db.Deliveries.Add(DeliveryRetryPolicy.CreateForRoute(order, route, sortOrder++));
                }
                else if (stopId.StartsWith("tanda:"))
                {
                    var tandaId = Guid.Parse(stopId.Substring(6));
                    var participant = tandas.FirstOrDefault(p => p.Id == tandaId);
                    if (participant == null) continue;

                    _db.Deliveries.Add(new Delivery
                    {
                        TandaParticipantId = participant.Id,
                        Kind = DeliveryKind.Tanda,
                        DeliveryRoute = route,
                        SortOrder = sortOrder++,
                        Status = DeliveryStatus.Pending
                    });
                }
            }

            await _db.SaveChangesAsync();
            await transaction.CommitAsync();

            // 🔔 Aviso al chofer (después de commit). A las clientas NO se les avisa aquí: el
            // "va en camino" le llega a cada una cuando de verdad es la siguiente de la lista
            // (DriverController: al iniciar la ruta, al avanzar a la siguiente parada, al
            // reordenar o al marcar en tránsito), no a todas a la vez al crear la ruta.
            int totalStops = sortOrder - 1;
            try { await _push.NotifyDriversNewRouteAsync(route.Name ?? "Nueva ruta", route.DriverToken, totalStops); }
            catch (Exception ex) { _logger.LogError(ex, "Error enviando FCM a repartidores"); }

            var routeDto = await MapRouteDto(route.Id);
            return Ok(new CreateRouteResponse(routeDto, skipped));
        }
            catch (Exception ex)
            {
                await transaction.RollbackAsync();
                var innerMsg = ex.InnerException != null ? ex.InnerException.Message : "";
                _logger.LogError(ex, "[RoutesController.Create] ERROR: {Message} | INNER: {Inner}", ex.Message, innerMsg);
                return StatusCode(500, new {
                    message = "Error interno al crear la ruta.",
                    detail = ex.Message,
                    innerDetail = innerMsg
                });
            }
        });
    }

    /// <summary>POST /api/routes/preview - Calcula ruta óptima sin guardar. Usado por el builder.</summary>
    [HttpPost("preview")]
    public async Task<ActionResult<PreviewRouteResponse>> PreviewRoute([FromBody] PreviewRouteRequest req)
    {
        var orderIds = (req.OrderIds ?? new List<int>()).Distinct().ToList();
        var tandaIds = (req.TandaParticipantIds ?? new List<Guid>()).Distinct().ToList();

        if (orderIds.Count == 0 && tandaIds.Count == 0)
            return Ok(new PreviewRouteResponse(new List<PreviewStopDto>(), 0, 0, "empty", new List<SkippedStopDto>(), 0));

        var (orders, tandas, skipped) = await ValidateAndPartitionAsync(orderIds, tandaIds, req.RouteId);

        var allStops = BuildOrderRouteStops(orders);
        foreach (var p in tandas)
            allStops.Add(new RouteStop($"tanda:{p.Id}", p.Client?.Latitude, p.Client?.Longitude));

        var depot = await DepotCenterAsync();
        var centerLat = req.StartLat ?? depot.lat;
        var centerLng = req.StartLng ?? depot.lng;

        var optimized = req.UseRoadOptimizer
            ? await _optimizer.OptimizeWithRoadNetworkAsync(allStops, centerLat, centerLng, HttpContext.RequestAborted)
            : await _optimizer.OptimizeAsync(allStops, centerLat, centerLng, HttpContext.RequestAborted);

        var stopsDto = new List<PreviewStopDto>();
        int idx = 1;
        foreach (var stopId in optimized.OrderedStopIds)
        {
            if (stopId.StartsWith("bag:"))
            {
                var consolidationId = int.Parse(stopId.Substring(4));
                var members = orders.Where(order => order.OrderConsolidationId == consolidationId).ToList();
                var consolidation = members.FirstOrDefault()?.OrderConsolidation;
                if (members.Count == 0 || consolidation == null) continue;

                var primaryOrder = members.FirstOrDefault(order => order.Id == consolidation.PrimaryOrderId) ?? members[0];
                var owners = members
                    .GroupBy(order => order.ConsolidationOwnerClientId ?? order.ClientId)
                    .Select(group => new ConsolidationOwnerSummaryDto(
                        group.Key,
                        group.First().ConsolidationOwnerNameSnapshot ?? group.First().Client?.Name ?? "Clienta",
                        group.Select(order => order.Id).ToList(),
                        group.Sum(order => order.Total),
                        group.Sum(order => order.BalanceDue)))
                    .ToList();

                stopsDto.Add(new PreviewStopDto(
                    Kind: "Order",
                    OrderId: primaryOrder.Id,
                    TandaParticipantId: null,
                    SortOrder: idx++,
                    ClientName: consolidation.PrimaryClientNameSnapshot,
                    ClientAddress: consolidation.PrimaryAddressSnapshot,
                    Latitude: consolidation.PrimaryLatitude,
                    Longitude: consolidation.PrimaryLongitude,
                    Total: members.Sum(order => order.Total),
                    HasCoords: consolidation.PrimaryLatitude.HasValue && consolidation.PrimaryLongitude.HasValue,
                    TandaName: null,
                    TandaWeek: null,
                    ConsolidationId: consolidation.Id,
                    ConsolidationOrderIds: members.Select(order => order.Id).ToList(),
                    ConsolidationOwners: owners));
            }
            else if (stopId.StartsWith("order:"))
            {
                var orderId = int.Parse(stopId.Substring(6));
                var o = orders.FirstOrDefault(x => x.Id == orderId);
                if (o == null) continue;
                stopsDto.Add(new PreviewStopDto(
                    Kind: "Order",
                    OrderId: o.Id,
                    TandaParticipantId: null,
                    SortOrder: idx++,
                    ClientName: o.Client?.Name ?? "Cliente",
                    ClientAddress: ClientDataPolicy.ResolveDeliveryAddress(
                        o.Client?.Address,
                        o.AlternativeAddress),
                    Latitude: o.Client?.Latitude,
                    Longitude: o.Client?.Longitude,
                    Total: o.Total,
                    HasCoords: o.Client?.Latitude.HasValue == true && o.Client?.Longitude.HasValue == true,
                    TandaName: null,
                    TandaWeek: null
                ));
            }
            else if (stopId.StartsWith("tanda:"))
            {
                var tandaId = Guid.Parse(stopId.Substring(6));
                var p = tandas.FirstOrDefault(x => x.Id == tandaId);
                if (p == null) continue;
                int? currentWeek = null;
                if (p.Tanda != null)
                {
                    currentWeek = TandaWeekCalculator.CalculateCurrentWeek(
                        p.Tanda.StartDate);
                }
                stopsDto.Add(new PreviewStopDto(
                    Kind: "Tanda",
                    OrderId: null,
                    TandaParticipantId: p.Id,
                    SortOrder: idx++,
                    ClientName: p.Client?.Name ?? p.CustomerName ?? "Tanda",
                    ClientAddress: p.Client?.Address,
                    Latitude: p.Client?.Latitude,
                    Longitude: p.Client?.Longitude,
                    Total: 0m,
                    HasCoords: p.Client?.Latitude.HasValue == true && p.Client?.Longitude.HasValue == true,
                    TandaName: p.Tanda?.Name,
                    TandaWeek: currentWeek
                ));
            }
        }

        int withoutCoords = stopsDto.Count(s => !s.HasCoords);
        return Ok(new PreviewRouteResponse(
            Stops: stopsDto,
            TotalDistanceMeters: optimized.DistanceMeters,
            TotalDurationSeconds: optimized.DurationSeconds,
            OptimizerSource: optimized.Source,
            Skipped: skipped,
            StopsWithoutCoords: withoutCoords,
            PolylineEncoded: optimized.PolylineEncoded,
            DepotLatitude: centerLat,
            DepotLongitude: centerLng,
            OptimizerMessage: optimized.Message
        ));
    }

    /// <summary>
    /// Valida los IDs recibidos y los separa entre los aptos (devueltos como entidades cargadas)
    /// y los rechazados (devueltos con razón específica).
    /// </summary>
    private async Task<(List<Order> orders, List<TandaParticipant> tandas, List<SkippedStopDto> skipped)>
        ValidateAndPartitionAsync(List<int> orderIds, List<Guid> tandaIds, int? currentRouteId = null)
    {
        var skipped = new List<SkippedStopDto>();

        var selectedOrders = orderIds.Count > 0
            ? await _db.Orders
                .Where(order => orderIds.Contains(order.Id))
                .ToListAsync()
            : new List<Order>();
        var consolidationIds = selectedOrders
            .Where(order => order.OrderConsolidationId.HasValue)
            .Select(order => order.OrderConsolidationId!.Value)
            .Distinct()
            .ToList();
        var memberIds = consolidationIds.Count > 0
            ? await _db.Orders
                .Where(order => order.OrderConsolidationId.HasValue
                    && consolidationIds.Contains(order.OrderConsolidationId.Value)
                    && (currentRouteId == null
                        || (order.DeliveryRouteId == currentRouteId
                            && order.Status != Models.OrderStatus.Delivered
                            && order.Status != Models.OrderStatus.NotDelivered
                            && order.Status != Models.OrderStatus.Canceled)))
                .Select(order => order.Id)
                .ToListAsync()
            : new List<int>();
        var expandedOrderIds = orderIds.Concat(memberIds).Distinct().ToList();

        var ordersInDb = expandedOrderIds.Count > 0
            ? await _db.Orders
                .Include(o => o.Client)
                .Include(o => o.Packages)
                .Include(o => o.OrderConsolidation)
                .Where(o => expandedOrderIds.Contains(o.Id))
                .ToListAsync()
            : new List<Order>();

        // IDs faltantes (no existen en BD)
        foreach (var id in orderIds.Where(id => ordersInDb.All(o => o.Id != id)))
            skipped.Add(new SkippedStopDto("Order", id.ToString(), $"Pedido #{id}", "No existe"));

        var validOrders = new List<Order>();
        var orderReasons = new Dictionary<int, string>();
        foreach (var o in ordersInDb)
        {
            string? reason = null;
            if (o.Status == Models.OrderStatus.Canceled) reason = "Cancelado";
            else if (o.Status == Models.OrderStatus.Delivered) reason = "Ya entregado";
            else if (o.DeliveryRouteId != null && o.DeliveryRouteId != currentRouteId) reason = "Ya en otra ruta";
            else if (o.OrderType != OrderType.Delivery) reason = "No es entrega a domicilio";
            else if (o.MergedIntoOrderId != null) reason = "Pedido fusionado con otro";
            else if (o.Packages.Any(package => package.Status == PackageTrackingStatus.Loaded)) reason = "Sus bolsas siguen cargadas en una ruta anterior";

            if (reason != null)
                orderReasons[o.Id] = reason;
        }

        // Una bolsa física entra completa o queda fuera si alguno de sus pedidos está bloqueado.
        foreach (var group in ordersInDb.Where(order => order.OrderConsolidationId.HasValue)
            .GroupBy(order => order.OrderConsolidationId!.Value))
        {
            var blockedMember = group.FirstOrDefault(order => orderReasons.ContainsKey(order.Id));
            if (blockedMember is null) continue;

            var blockedReason = orderReasons[blockedMember.Id];
            var groupReason = $"La bolsa #{group.Key} debe viajar completa; el pedido de {blockedMember.ConsolidationOwnerNameSnapshot ?? blockedMember.Client?.Name ?? $"#{blockedMember.Id}"} no puede agregarse ({blockedReason})";
            foreach (var member in group)
                orderReasons.TryAdd(member.Id, groupReason);
        }

        foreach (var order in ordersInDb.Where(order => orderReasons.ContainsKey(order.Id)))
            skipped.Add(new SkippedStopDto(
                "Order",
                order.Id.ToString(),
                order.ConsolidationOwnerNameSnapshot ?? order.Client?.Name ?? $"#{order.Id}",
                orderReasons[order.Id]));

        validOrders = ordersInDb.Where(order => !orderReasons.ContainsKey(order.Id)).ToList();

        var tandasInDb = tandaIds.Count > 0
            ? await _db.TandaParticipants
                .Include(p => p.Client)
                .Include(p => p.Tanda)
                    .ThenInclude(t => t!.Product)
                .Where(p => tandaIds.Contains(p.Id))
                .ToListAsync()
            : new List<TandaParticipant>();

        foreach (var id in tandaIds.Where(id => tandasInDb.All(p => p.Id != id)))
            skipped.Add(new SkippedStopDto("Tanda", id.ToString(), "Tanda", "No existe"));

        var tandasInActiveRoute = tandaIds.Count > 0
            ? await _db.Deliveries
                .Where(d => d.TandaParticipantId != null
                            && tandaIds.Contains(d.TandaParticipantId!.Value)
                            && (d.DeliveryRoute.Status == RouteStatus.Pending || d.DeliveryRoute.Status == RouteStatus.Active))
                .Select(d => d.TandaParticipantId!.Value)
                .ToListAsync()
            : new List<Guid>();

        var validTandas = new List<TandaParticipant>();
        foreach (var p in tandasInDb)
        {
            string? reason = null;
            if (p.IsDelivered) reason = "Tanda ya entregada";
            else if (tandasInActiveRoute.Contains(p.Id)) reason = "Ya en otra ruta activa";

            if (reason != null)
                skipped.Add(new SkippedStopDto("Tanda", p.Id.ToString(), p.Client?.Name ?? p.CustomerName ?? "Tanda", reason));
            else
                validTandas.Add(p);
        }

        return (validOrders, validTandas, skipped);
    }

    private static List<RouteStop> BuildOrderRouteStops(IEnumerable<Order> orders)
    {
        var orderList = orders.ToList();
        var stops = orderList
            .Where(order => !order.OrderConsolidationId.HasValue)
            .Select(order => new RouteStop($"order:{order.Id}", order.Client?.Latitude, order.Client?.Longitude))
            .ToList();

        foreach (var group in orderList.Where(order => order.OrderConsolidationId.HasValue)
            .GroupBy(order => order.OrderConsolidationId!.Value))
        {
            var members = group.ToList();
            var consolidation = members[0].OrderConsolidation;
            stops.Add(new RouteStop(
                $"bag:{group.Key}",
                consolidation?.PrimaryLatitude,
                consolidation?.PrimaryLongitude));
        }

        return stops;
    }

    private static string StopIdForOrder(Order order) => order.OrderConsolidationId.HasValue
        ? $"bag:{order.OrderConsolidationId.Value}"
        : $"order:{order.Id}";

    /// <summary>POST /api/routes/ai-select - Gemini elige rutas por voz</summary>
    [HttpPost("ai-select")]
    public async Task<ActionResult<AiRouteSelectionResponse>> AiSelectRoute([FromBody] AiRouteSelectionRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.VoiceCommand) || request.AvailableOrders == null)
            return BadRequest("Faltan datos de voz o las órdenes disponibles.");

        try
        {
            var response = await _geminiService.SelectOrdersForRouteAsync(request);
            
            // Sintetizamos la confirmación por voz
            string? audioBase64 = null;
            try
            {
                audioBase64 = await _tts.SynthesizeAsync(response.AiConfirmationMessage);
            }
            catch (Exception ttsEx)
            {
                // No bloqueamos la respuesta si falla el audio
            }

            return Ok(response with { AudioBase64 = audioBase64 });
        }
        catch (Exception ex)
        {
            return StatusCode(500, new { message = "Error al procesar la instrucción de voz.", detail = ex.Message });
        }
    }

    /// <summary>GET /api/routes/overview - Pulso operativo para la pantalla de rutas.</summary>
    [HttpGet("overview")]
    public async Task<ActionResult<RoutesOverviewDto>> GetOverview()
    {
        var openDeliveryOrderIds = (await _db.Deliveries
            .Where(d => d.OrderId != null
                && (d.Status == DeliveryStatus.Pending || d.Status == DeliveryStatus.InTransit)
                && (d.DeliveryRoute.Status == RouteStatus.Pending || d.DeliveryRoute.Status == RouteStatus.Active))
            .Select(d => d.OrderId!.Value)
            .Distinct()
            .ToListAsync())
            .ToHashSet();

        var readyOrders = await _db.Orders
            .Include(o => o.Client)
            .Where(o => o.OrderType != OrderType.PickUp
                && o.Status != Models.OrderStatus.Delivered
                && o.Status != Models.OrderStatus.Canceled)
            .Select(o => new
            {
                o.Id,
                HasCoords = o.Client != null && o.Client.Latitude.HasValue && o.Client.Longitude.HasValue
            })
            .ToListAsync();

        var availableOrders = readyOrders.Where(o => !openDeliveryOrderIds.Contains(o.Id)).ToList();
        var readyOrdersCount = availableOrders.Count;
        var readyOrdersWithoutCoords = availableOrders.Count(o => !o.HasCoords);

        var assignedTandaIds = await _db.Deliveries
            .Where(d => d.TandaParticipantId != null
                && (d.DeliveryRoute.Status == RouteStatus.Pending || d.DeliveryRoute.Status == RouteStatus.Active))
            .Select(d => d.TandaParticipantId!.Value)
            .ToListAsync();

        var readyTandasCount = await _db.TandaParticipants
            .Where(p => !p.IsDelivered
                && p.Tanda != null
                && p.Tanda.Status == "Active"
                && !assignedTandaIds.Contains(p.Id))
            .CountAsync();

        var unsettledCompletedCount = await _db.DeliveryRoutes
            .Where(r => r.Status == RouteStatus.Completed && r.LiquidatedAt == null)
            .CountAsync();

        return Ok(new RoutesOverviewDto(
            ReadyOrdersCount: readyOrdersCount,
            ReadyOrdersWithoutCoords: readyOrdersWithoutCoords,
            ReadyTandasCount: readyTandasCount,
            UnsettledCompletedRoutesCount: unsettledCompletedCount
        ));
    }

    /// <summary>GET /api/routes - Listar rutas optimizado</summary>
    [HttpGet]
    public async Task<ActionResult<List<RouteDto>>> GetAll()
    {
        // 1. Traer las últimas 50 rutas con sus relaciones principales en una sola consulta
        var routes = await _db.DeliveryRoutes
            .Include(r => r.Deliveries).ThenInclude(d => d.Order).ThenInclude(o => o!.OrderConsolidation)
            .Include(r => r.Deliveries).ThenInclude(d => d.Order).ThenInclude(o => o!.Client)
            .Include(r => r.Deliveries).ThenInclude(d => d.Order).ThenInclude(o => o!.Payments)
            .Include(r => r.Deliveries).ThenInclude(d => d.Order).ThenInclude(o => o!.Items)
            .Include(r => r.Deliveries).ThenInclude(d => d.Order).ThenInclude(o => o!.Packages)
            .Include(r => r.Deliveries).ThenInclude(d => d.TandaParticipant).ThenInclude(p => p!.Client)
            .Include(r => r.Deliveries).ThenInclude(d => d.TandaParticipant).ThenInclude(p => p!.Tanda)
                .ThenInclude(t => t!.Product)
            .Include(r => r.Deliveries).ThenInclude(d => d.Evidences)
            .OrderByDescending(r => r.CreatedAt)
            .Take(50)
            .ToListAsync();

        // 2. Traer todos los gastos de estas rutas de golpe
        var routeIds = routes.Select(r => r.Id).ToList();
        var allExpenses = await _db.DriverExpenses
            .Where(e => routeIds.Contains((int)e.DeliveryRouteId))
            .ToListAsync();

        // 3. Mapear a DTOs en memoria sin más llamadas a DB
        var frontendUrl = await FrontendUrlAsync();
        var result = routes.Select(route => new RouteDto(
            Id: route.Id,
            DriverToken: route.DriverToken,
            DriverLink: $"{frontendUrl}/repartidor/{route.DriverToken}",
            Status: route.Status.ToString(),
            CreatedAt: route.CreatedAt,
            StartedAt: route.StartedAt,
            LiquidatedAt: route.LiquidatedAt,
            Name: string.IsNullOrWhiteSpace(route.Name) ? null : route.Name,
            Deliveries: route.Deliveries.OrderBy(d => d.SortOrder).Select(MapDeliveryToDto).ToList(),
            Expenses: allExpenses
                .Where(e => e.DeliveryRouteId == route.Id)
                .Select(e => new DriverExpenseDto(
                    e.Id,
                    e.DeliveryRouteId,
                    null,
                    e.Amount,
                    e.ExpenseType,
                    e.Date,
                    e.Notes,
                    e.EvidencePath,
                    e.CreatedAt
                )).ToList()
        )).ToList();

        return Ok(result);
    }

    /// <summary>
    /// Mapea una Delivery a su DTO, soportando tanto pedidos regulares como entregas de tanda.
    /// </summary>
    private RouteDeliveryDto MapDeliveryToDto(Delivery d)
    {
        if (d.Kind == DeliveryKind.Tanda && d.TandaParticipant != null)
        {
            var participant = d.TandaParticipant;
            var tanda = participant.Tanda;
            var client = participant.Client;

            // Semana actual de la tanda (mismo cálculo que TandaService.CalculateCurrentWeek)
            int? currentWeek = null;
            if (tanda != null)
            {
                currentWeek = TandaWeekCalculator.CalculateCurrentWeek(
                    tanda.StartDate);
            }

            return new RouteDeliveryDto(
                DeliveryId: d.Id,
                OrderId: null,
                SortOrder: d.SortOrder,
                ClientName: client?.Name ?? participant.CustomerName ?? "Tanda",
                ClientAddress: client?.Address,
                Latitude: client?.Latitude,
                Longitude: client?.Longitude,
                Status: d.Status.ToString(),
                Total: 0m,
                DeliveredAt: d.DeliveredAt,
                Notes: d.Notes,
                FailureReason: d.FailureReason,
                EvidenceUrls: d.Evidences.Select(e => e.ImagePath).ToList(),
                ClientPhone: client?.Phone,
                PaymentMethod: null,
                Payments: new List<OrderPaymentDto>(),
                Items: new List<OrderItemDto>(),
                AmountPaid: 0m,
                BalanceDue: 0m,
                DeliveryInstructions: client?.DeliveryInstructions,
                ArrivedAt: d.ArrivedAt,
                Packages: new List<OrderPackageDto>(),
                AlternativeAddress: null,
                ClientTag: client?.Tag.ToString(),
                ClientType: client?.Type,
                Kind: "Tanda",
                TandaParticipantId: participant.Id,
                TandaId: participant.TandaId,
                TandaName: tanda?.Name,
                TandaProductName: tanda?.Product?.Name,
                TandaWeek: currentWeek,
                TandaTotalWeeks: tanda?.TotalWeeks,
                TandaVariant: participant.Variant
            );
        }

        // Default: pedido regular (Order)
        var order = d.Order!;
        return new RouteDeliveryDto(
            DeliveryId: d.Id,
            OrderId: d.OrderId,
            SortOrder: d.SortOrder,
            ClientName: order.ConsolidationOwnerNameSnapshot ?? order.Client.Name,
            ClientAddress: order.OrderConsolidation?.PrimaryAddressSnapshot ?? ClientDataPolicy.ResolveDeliveryAddress(order.Client.Address, order.AlternativeAddress),
            Latitude: order.OrderConsolidation is null ? order.Client.Latitude : order.OrderConsolidation.PrimaryLatitude,
            Longitude: order.OrderConsolidation is null ? order.Client.Longitude : order.OrderConsolidation.PrimaryLongitude,
            Status: d.Status.ToString(),
            Total: order.Total,
            DeliveredAt: d.DeliveredAt,
            Notes: d.Notes,
            FailureReason: d.FailureReason,
            EvidenceUrls: d.Evidences.Select(e => e.ImagePath).ToList(),
            ClientPhone: order.Client.Phone,
            PaymentMethod: order.PaymentMethod,
            Payments: (order.Payments ?? new List<OrderPayment>())
                .Select(p => new OrderPaymentDto(p.Id, p.OrderId, p.Amount, p.Method, p.Date, p.RegisteredBy, p.Notes)).ToList(),
            Items: (order.Items ?? new List<OrderItem>())
                .Select(i => new OrderItemDto(i.Id, i.ProductName, i.Quantity, i.UnitPrice, i.LineTotal)).ToList(),
            AmountPaid: order.AmountPaid,
            BalanceDue: order.BalanceDue,
            DeliveryInstructions: order.OrderConsolidation is null
                ? order.DeliveryInstructions ?? order.Client.DeliveryInstructions
                : order.OrderConsolidation.DeliveryInstructionsSnapshot,
            ArrivedAt: d.ArrivedAt,
            Packages: order.Packages.Select(p => new OrderPackageDto(p.Id, p.PackageNumber, p.QrCodeValue, p.Status.ToString(), p.CreatedAt, p.LoadedAt, p.DeliveredAt, p.ReturnedAt)).ToList(),
            AlternativeAddress: order.OrderConsolidation is null ? order.AlternativeAddress : null,
            ClientTag: order.Client.Tag.ToString(),
            ClientType: order.Client.Type,
            Kind: "Order",
            ConsolidationId: order.OrderConsolidationId,
            ConsolidationOwnerName: order.ConsolidationOwnerNameSnapshot ?? order.Client.Name,
            ConsolidationPrimaryClientName: order.OrderConsolidation?.PrimaryClientNameSnapshot,
            IsConsolidationPrimaryOrder: order.OrderConsolidation?.PrimaryOrderId == order.Id
        );
    }

    /// <summary>GET /api/routes/{id}</summary>
    [HttpGet("{id}")]
    public async Task<ActionResult<RouteDto>> Get(int id)
    {
        var route = await _db.DeliveryRoutes.FindAsync(id);
        if (route == null) return NotFound();
        return Ok(await MapRouteDto(id));
    }

    /// <summary>PATCH /api/routes/{id}/name - Renombra una ruta desde el panel web.</summary>
    [HttpPatch("{id}/name")]
    public async Task<IActionResult> RenameRoute(int id, [FromBody] RenameRouteRequest req)
    {
        var route = await _db.DeliveryRoutes.FirstOrDefaultAsync(r => r.Id == id);
        if (route == null) return NotFound("Ruta no encontrada");

        var trimmed = req.Name?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
            return BadRequest(new { message = "El nombre de la ruta no puede estar vacío." });
        if (trimmed.Length > 100)
            return BadRequest(new { message = "El nombre de la ruta no puede exceder 100 caracteres." });

        route.Name = trimmed;
        await _db.SaveChangesAsync();

        if (!string.IsNullOrEmpty(route.DriverToken))
        {
            await _hub.Clients.Group(SignalRGroupNames.Route(_tenant.ActiveBusinessId, route.DriverToken))
                .SendAsync("RouteUpdated", new { id = route.Id });
        }

        return Ok(new { route.Id, route.Name });
    }

    [HttpGet("{id}/geometry")]
    public async Task<ActionResult<RouteGeometryResponse>> GetGeometry(
        int id,
        CancellationToken cancellationToken)
    {
        var deliveries = await _db.Deliveries
            .Include(d => d.Order).ThenInclude(o => o!.OrderConsolidation)
            .Include(d => d.Order).ThenInclude(o => o!.Client)
            .Include(d => d.TandaParticipant).ThenInclude(p => p!.Client)
            .Where(d => d.DeliveryRouteId == id)
            .OrderBy(d => d.SortOrder)
            .ToListAsync(cancellationToken);

        if (deliveries.Count == 0) return NotFound();

        var depot = await DepotCenterAsync();
        var stops = deliveries
            .GroupBy(StopIdFor)
            .Select(group =>
            {
                var delivery = group.First();
                var consolidation = delivery.Order?.OrderConsolidation;
                var primaryOrder = consolidation is null
                    ? delivery.Order
                    : group.Select(item => item.Order).FirstOrDefault(order => order?.Id == consolidation.PrimaryOrderId);
                var client = delivery.Kind == DeliveryKind.Tanda
                    ? delivery.TandaParticipant?.Client
                    : primaryOrder?.Client;
                return new RouteStop(
                    group.Key,
                    consolidation is null ? client?.Latitude : consolidation.PrimaryLatitude,
                    consolidation is null ? client?.Longitude : consolidation.PrimaryLongitude);
            })
            .ToList();

        var geometry = await _optimizer.GetRoadGeometryAsync(
            stops,
            depot.lat,
            depot.lng,
            cancellationToken);
        return Ok(new RouteGeometryResponse(
            geometry.PolylineEncoded,
            depot.lat,
            depot.lng,
            geometry.Source,
            geometry.DistanceMeters,
            geometry.DurationSeconds));
    }

    [HttpGet("{id}/chat")]
    public async Task<IActionResult> GetRouteChat(int id)
    {
        var msgs = await _db.ChatMessages
            .Where(m => m.DeliveryRouteId == id && m.DeliveryId == null)
            .OrderBy(m => m.Timestamp)
            .Select(m => new {
                id = m.Id,
                sender = m.Sender,
                text = m.Text,
                timestamp = m.Timestamp,
                deliveryRouteId = m.DeliveryRouteId
            })
            .ToListAsync();

        return Ok(msgs);
    }

    [HttpPost("{id}/chat")]
    public async Task<IActionResult> SendAdminMessage(int id, [FromBody] SendMessageRequest req)
    {
        var route = await _db.DeliveryRoutes.FindAsync(id);
        if (route == null) return NotFound("Ruta no encontrada");

        var msg = new ChatMessage
        {
            DeliveryRouteId = route.Id,
            Sender = "Admin",
            Text = req.Text,
            Timestamp = DateTime.UtcNow,
            DeliveryId = null
        };

        _db.ChatMessages.Add(msg);
        await _db.SaveChangesAsync();

        var msgDto = new
        {
            id = msg.Id,
            sender = msg.Sender,
            text = msg.Text,
            timestamp = msg.Timestamp,
            deliveryRouteId = msg.DeliveryRouteId
        };

        await _hub.Clients.Group(SignalRGroupNames.Route(_tenant.ActiveBusinessId, route.DriverToken))
            .SendAsync("ReceiveChatMessage", msgDto);

        return Ok(msgDto);
    }

    [HttpGet("{id}/deliveries/{deliveryId}/chat")]
    public async Task<IActionResult> GetDeliveryChat(int id, int deliveryId)
    {
        var msgs = await _db.ChatMessages
            .Where(m => m.DeliveryRouteId == id && m.DeliveryId == deliveryId)
            .OrderBy(m => m.Timestamp)
            .Select(m => new {
                id = m.Id,
                sender = m.Sender,
                text = m.Text,
                timestamp = m.Timestamp,
                deliveryRouteId = m.DeliveryRouteId,
                deliveryId = m.DeliveryId
            })
            .ToListAsync();

        return Ok(msgs);
    }

    [HttpPost("{id}/deliveries/{deliveryId}/chat")]
    public async Task<IActionResult> SendAdminDeliveryMessage(int id, int deliveryId, [FromBody] SendMessageRequest req)
    {
        var route = await _db.DeliveryRoutes.FindAsync(id);
        if (route == null) return NotFound("Ruta no encontrada");

        var delivery = await _db.Deliveries.Include(d => d.Order)
            .FirstOrDefaultAsync(d => d.Id == deliveryId && d.DeliveryRouteId == id);

        if (delivery == null) return NotFound("Entrega no encontrada");

        if (delivery.Order == null)
            return BadRequest("Esta entrega es una tanda y no admite chat con la clienta.");

        var msg = new ChatMessage
        {
            DeliveryRouteId = route.Id,
            DeliveryId = delivery.Id,
            Sender = "Admin",
            Text = req.Text,
            Timestamp = DateTime.UtcNow
        };

        _db.ChatMessages.Add(msg);
        await _db.SaveChangesAsync();

        var msgDto = new
        {
            id = msg.Id,
            sender = msg.Sender,
            text = msg.Text,
            timestamp = msg.Timestamp,
            deliveryRouteId = msg.DeliveryRouteId,
            deliveryId = msg.DeliveryId
        };

        await _hub.Clients.Group(SignalRGroupNames.Order(_tenant.ActiveBusinessId, delivery.Order.AccessToken))
            .SendAsync("ReceiveClientChatMessage", msgDto);
        await _hub.Clients.Group(SignalRGroupNames.Route(_tenant.ActiveBusinessId, route.DriverToken))
            .SendAsync("ReceiveClientChatMessage", msgDto);
        await _hub.Clients.Group(SignalRGroupNames.Admins(_tenant.ActiveBusinessId))
            .SendAsync("ReceiveClientChatMessage", msgDto);

        return Ok(msgDto);
    }

    // ═══════════════════════════════════════════
    //  REORDENAMIENTO MANUAL (DRAG & DROP)
    // ═══════════════════════════════════════════
    [HttpPut("{id}/reorder")]
    public async Task<IActionResult> ReorderDeliveries(int id, [FromBody] List<int> deliveryIdsInOrder)
    {
        var route = await _db.DeliveryRoutes
            .Include(r => r.Deliveries)
                .ThenInclude(delivery => delivery.Order)
                    .ThenInclude(order => order!.OrderConsolidation)
            .FirstOrDefaultAsync(r => r.Id == id);

        if (route == null) return NotFound("Ruta no encontrada");

        var normalizedDeliveries = KeepConsolidatedDeliveriesTogether(route.Deliveries, deliveryIdsInOrder);
        int newOrder = 1;
        foreach (var delivery in normalizedDeliveries)
        {
            delivery.SortOrder = newOrder++;
        }

        await _db.SaveChangesAsync();

        await _hub.Clients.Group(SignalRGroupNames.Route(_tenant.ActiveBusinessId, route.DriverToken)).SendAsync("RouteUpdated");
        await NotifyRouteDriverAsync(route, "🔄 Ruta reordenada", $"El orden de entregas de {route.Name} fue actualizado.");

        return Ok(new { Message = "Orden actualizado correctamente" });
    }

    /// <summary>PATCH /api/routes/{id}/deliveries/{deliveryId}/notes - Edita la nota de una entrega para el chofer.</summary>
    [HttpPatch("{id}/deliveries/{deliveryId}/notes")]
    public async Task<IActionResult> UpdateDeliveryNotes(int id, int deliveryId, [FromBody] UpdateDeliveryNotesRequest req)
    {
        var route = await _db.DeliveryRoutes.FirstOrDefaultAsync(r => r.Id == id);
        if (route == null) return NotFound("Ruta no encontrada");

        var delivery = await _db.Deliveries.FirstOrDefaultAsync(d => d.Id == deliveryId && d.DeliveryRouteId == id);
        if (delivery == null) return NotFound("Entrega no encontrada en esta ruta");

        var notes = req.Notes?.Trim();
        if (notes is { Length: > 500 })
            return BadRequest(new { message = "La nota no puede exceder 500 caracteres." });

        delivery.Notes = string.IsNullOrWhiteSpace(notes) ? null : notes;
        await _db.SaveChangesAsync();

        if (!string.IsNullOrEmpty(route.DriverToken))
        {
            await _hub.Clients.Group(SignalRGroupNames.Route(_tenant.ActiveBusinessId, route.DriverToken))
                .SendAsync("RouteUpdated", new { id = route.Id });
        }

        return Ok(new { Message = "Nota actualizada", delivery.Notes });
    }

    // ═══════════════════════════════════════════
    //  MUTACIÓN ATÓMICA DE RUTA 🛠️
    // ═══════════════════════════════════════════

    [HttpPost("{id}/add-order")]
    public async Task<IActionResult> AddOrderToRoute(int id, [FromBody] int orderId, [FromQuery] double? lat = null, [FromQuery] double? lng = null)
    {
        var route = await _db.DeliveryRoutes.Include(r => r.Deliveries).FirstOrDefaultAsync(r => r.Id == id);
        if (route == null) return NotFound("Ruta no encontrada");
        if (route.Status != RouteStatus.Pending && route.Status != RouteStatus.Active)
            return Conflict(new { message = "Solo puedes agregar paradas a una ruta pendiente o en camino." });

        var order = await _db.Orders
            .Include(candidate => candidate.Client)
            .Include(candidate => candidate.Packages)
            .Include(candidate => candidate.OrderConsolidation)
            .FirstOrDefaultAsync(candidate => candidate.Id == orderId);
        if (order == null) return NotFound("Orden no encontrada");
        if (order.Status != Models.OrderStatus.Pending && order.Status != Models.OrderStatus.Confirmed && order.Status != Models.OrderStatus.Postponed)
            return Conflict(new { message = "El pedido ya no está disponible para agregarlo a una ruta." });

        if (order.DeliveryRouteId != null) return BadRequest("La orden ya tiene una ruta asignada.");

        var orderIds = order.OrderConsolidationId is int consolidationId
            ? await _db.Orders
                .Where(candidate => candidate.OrderConsolidationId == consolidationId)
                .Select(candidate => candidate.Id)
                .ToListAsync()
            : new List<int> { order.Id };
        var members = await _db.Orders
            .Where(candidate => orderIds.Contains(candidate.Id))
            .Include(candidate => candidate.Client)
            .Include(candidate => candidate.Packages)
            .Include(candidate => candidate.OrderConsolidation)
            .ToListAsync();

        var unavailableMember = members.FirstOrDefault(member =>
            member.DeliveryRouteId != null
            || member.MergedIntoOrderId != null
            || (member.Status != Models.OrderStatus.Pending
                && member.Status != Models.OrderStatus.Confirmed
                && member.Status != Models.OrderStatus.Postponed));
        if (unavailableMember is not null)
            return Conflict(new { message = $"La bolsa debe agregarse completa. El pedido #{unavailableMember.Id} ya no está disponible." });

        if (members.Any(member => !member.TotalPackages.HasValue))
        {
            return BadRequest(new
            {
                code = "PACKAGES_REQUIRED",
                message = "La bolsa debe tener resueltas las bolsas de todos sus pedidos. Completa el armado antes de agregarla a la ruta."
            });
        }

        var sortOrder = route.Deliveries.Count == 0 ? 1 : route.Deliveries.Max(delivery => delivery.SortOrder) + 1;
        foreach (var member in members)
            _db.Deliveries.Add(DeliveryRetryPolicy.CreateForRoute(member, route, sortOrder));
        await _db.SaveChangesAsync();

        if (!string.IsNullOrEmpty(route.DriverToken))
        {
            var stopCount = await _db.Deliveries.Where(delivery => delivery.DeliveryRouteId == id)
                .Select(delivery => delivery.Order != null && delivery.Order.OrderConsolidationId.HasValue
                    ? $"bag:{delivery.Order.OrderConsolidationId.Value}"
                    : delivery.Kind == DeliveryKind.Tanda
                        ? $"tanda:{delivery.TandaParticipantId}"
                        : $"order:{delivery.OrderId}")
                .Distinct()
                .CountAsync();
            await _push.NotifyDriverFcmAsync(route.DriverToken, route.Name ?? "Ruta actualizada", $"Se agregó una parada. Total: {stopCount}", new Dictionary<string, string> { { "action", "REFRESH_ROUTE" } });
            await _hub.Clients.Group(SignalRGroupNames.Route(_tenant.ActiveBusinessId, route.DriverToken)).SendAsync("RouteUpdated", new { id = route.Id });
        }

        await OptimizeRouteInternal(id, lat, lng);

        return Ok(new { Message = "Orden agregada y ruta optimizada correctamente" });
    }

    /// <summary>POST /api/routes/{id}/add-tanda - Añade un TandaParticipant a la ruta como entrega.</summary>
    [HttpPost("{id}/add-tanda")]
    public async Task<IActionResult> AddTandaParticipantToRoute(int id, [FromBody] Guid tandaParticipantId, [FromQuery] double? lat = null, [FromQuery] double? lng = null)
    {
        var route = await _db.DeliveryRoutes.Include(r => r.Deliveries).FirstOrDefaultAsync(r => r.Id == id);
        if (route == null) return NotFound("Ruta no encontrada");
        if (route.Status != RouteStatus.Pending && route.Status != RouteStatus.Active)
            return Conflict(new { message = "Solo puedes agregar paradas a una ruta pendiente o en camino." });

        var participant = await _db.TandaParticipants
            .Include(p => p.Client)
            .FirstOrDefaultAsync(p => p.Id == tandaParticipantId);
        if (participant == null) return NotFound("Participante de tanda no encontrado");

        if (participant.IsDelivered) return BadRequest("La tanda ya fue entregada.");

        var alreadyInActiveRoute = await _db.Deliveries.AnyAsync(d =>
            d.TandaParticipantId == tandaParticipantId
            && (d.DeliveryRoute.Status == RouteStatus.Pending || d.DeliveryRoute.Status == RouteStatus.Active));
        if (alreadyInActiveRoute) return BadRequest("La tanda ya está asignada a otra ruta activa.");

        var delivery = new Delivery
        {
            TandaParticipantId = tandaParticipantId,
            Kind = DeliveryKind.Tanda,
            DeliveryRouteId = id,
            SortOrder = route.Deliveries.Count + 1,
            Status = DeliveryStatus.Pending
        };
        _db.Deliveries.Add(delivery);
        await _db.SaveChangesAsync();

        if (!string.IsNullOrEmpty(route.DriverToken))
        {
            await _push.NotifyDriverFcmAsync(route.DriverToken, route.Name ?? "Ruta actualizada",
                $"Se agregó una tanda. Nueva cuenta: {route.Deliveries.Count + 1}",
                new Dictionary<string, string> { { "action", "REFRESH_ROUTE" } });
            await _hub.Clients.Group(SignalRGroupNames.Route(_tenant.ActiveBusinessId, route.DriverToken)).SendAsync("RouteUpdated", new { id = route.Id });
        }

        await OptimizeRouteInternal(id, lat, lng);

        return Ok(new { Message = "Tanda agregada y ruta optimizada correctamente" });
    }

    [HttpPost("{id}/optimize")]
    public async Task<IActionResult> OptimizeRoute(
        int id,
        [FromQuery] double? lat = null,
        [FromQuery] double? lng = null,
        [FromQuery] bool useRoadOptimizer = false)
    {
        var optimized = await OptimizeRouteInternal(id, lat, lng, useRoadOptimizer, HttpContext.RequestAborted);
        return Ok(new
        {
            Message = optimized?.Message ?? "Ruta optimizada correctamente",
            OptimizerSource = optimized?.Source
        });
    }

    private async Task<OptimizedRoute?> OptimizeRouteInternal(
        int routeId,
        double? startLat = null,
        double? startLng = null,
        bool useRoadOptimizer = false,
        CancellationToken cancellationToken = default)
    {
        var route = await _db.DeliveryRoutes
            .Include(r => r.Deliveries)
                .ThenInclude(d => d.Order)
                    .ThenInclude(o => o!.Client)
            .Include(r => r.Deliveries)
                .ThenInclude(d => d.Order)
                    .ThenInclude(o => o!.OrderConsolidation)
            .Include(r => r.Deliveries)
                .ThenInclude(d => d.TandaParticipant)
                    .ThenInclude(p => p!.Client)
            .FirstOrDefaultAsync(r => r.Id == routeId);

        if (route == null) return null;

        var ordersInRoute = await _db.Orders.Where(o => o.DeliveryRouteId == routeId).ToListAsync();

        bool fixedAny = false;
        foreach (var order in ordersInRoute)
        {
            if (!route.Deliveries.Any(d => d.OrderId == order.Id))
            {
                var newDelivery = new Delivery
                {
                    OrderId = order.Id,
                    Kind = DeliveryKind.Order,
                    DeliveryRouteId = routeId,
                    SortOrder = route.Deliveries.Count + 1,
                    Status = DeliveryStatus.Pending
                };
                _db.Deliveries.Add(newDelivery);
                route.Deliveries.Add(newDelivery);
                fixedAny = true;
            }
        }
        if (fixedAny) await _db.SaveChangesAsync();

        if (!route.Deliveries.Any()) return null;
        if (route.Status == RouteStatus.Completed) return null;

        var depot = await DepotCenterAsync();
        var lat = startLat ?? depot.lat;
        var lng = startLng ?? depot.lng;

        var deliveriesByStop = route.Deliveries
            .GroupBy(StopIdFor)
            .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.OrdinalIgnoreCase);
        var stops = deliveriesByStop.Select(group =>
        {
            var delivery = group.Value[0];
            var consolidation = delivery.Order?.OrderConsolidation;
            var primaryOrder = consolidation is null
                ? delivery.Order
                : group.Value.Select(item => item.Order).FirstOrDefault(candidate => candidate?.Id == consolidation.PrimaryOrderId);
            var client = delivery.Kind == DeliveryKind.Tanda ? delivery.TandaParticipant?.Client : primaryOrder?.Client;
            return new RouteStop(
                group.Key,
                consolidation is null ? client?.Latitude : consolidation.PrimaryLatitude,
                consolidation is null ? client?.Longitude : consolidation.PrimaryLongitude);
        }).ToList();

        var optimized = useRoadOptimizer
            ? await _optimizer.OptimizeWithRoadNetworkAsync(stops, lat, lng, cancellationToken)
            : await _optimizer.OptimizeAsync(stops, lat, lng, cancellationToken);

        for (int i = 0; i < optimized.OrderedStopIds.Count; i++)
        {
            if (deliveriesByStop.TryGetValue(optimized.OrderedStopIds[i], out var groupedDeliveries))
                foreach (var delivery in groupedDeliveries)
                    delivery.SortOrder = i + 1;
        }

        await _db.SaveChangesAsync();
        await _hub.Clients.Group(SignalRGroupNames.Route(_tenant.ActiveBusinessId, route.DriverToken)).SendAsync("RouteUpdated", new { id = route.Id });
        return optimized;
    }

    private static string StopIdFor(Delivery d) =>
        d.Kind == DeliveryKind.Tanda
            ? $"tanda:{d.TandaParticipantId}"
            : d.Order?.OrderConsolidationId is int consolidationId
                ? $"bag:{consolidationId}"
                : $"order:{d.OrderId}";

    private static List<Delivery> KeepConsolidatedDeliveriesTogether(
        IEnumerable<Delivery> source,
        IReadOnlyList<int> requestedOrder)
    {
        var deliveries = source.ToList();
        var byId = deliveries.ToDictionary(delivery => delivery.Id);
        var includedDeliveryIds = new HashSet<int>();
        var includedConsolidationIds = new HashSet<int>();
        var ordered = new List<Delivery>(deliveries.Count);

        foreach (var deliveryId in requestedOrder)
        {
            if (!byId.TryGetValue(deliveryId, out var delivery) || includedDeliveryIds.Contains(delivery.Id))
                continue;

            var consolidationId = delivery.Order?.OrderConsolidationId;
            if (consolidationId is not int groupId)
            {
                if (includedDeliveryIds.Add(delivery.Id)) ordered.Add(delivery);
                continue;
            }

            if (!includedConsolidationIds.Add(groupId)) continue;
            foreach (var memberDelivery in deliveries
                .Where(candidate => candidate.Order?.OrderConsolidationId == groupId)
                .OrderBy(candidate => candidate.SortOrder)
                .ThenBy(candidate => candidate.Id))
            {
                if (includedDeliveryIds.Add(memberDelivery.Id)) ordered.Add(memberDelivery);
            }
        }

        foreach (var delivery in deliveries.OrderBy(candidate => candidate.SortOrder).ThenBy(candidate => candidate.Id))
        {
            if (includedDeliveryIds.Add(delivery.Id)) ordered.Add(delivery);
        }

        return ordered;
    }

    private static ObjectResult EntitlementPaymentRequired(EntitlementLimitExceededException ex)
    {
        return new ObjectResult(new
        {
            error = "feature_locked",
            feature = ex.LimitKey.ToString(),
            requiredPlan = ex.RequiredPlan,
            limit = ex.Limit
        })
        {
            StatusCode = StatusCodes.Status402PaymentRequired
        };
    }

    [HttpDelete("{id}/remove-order/{orderId}")]
    public async Task<IActionResult> RemoveOrderFromRoute(int id, int orderId)
    {
        var route = await _db.DeliveryRoutes.Include(r => r.Deliveries).FirstOrDefaultAsync(r => r.Id == id);
        if (route == null) return NotFound("Ruta no encontrada");

        var order = await _db.Orders.FirstOrDefaultAsync(candidate => candidate.Id == orderId);
        if (order is null) return NotFound("Pedido no encontrado.");

        var memberIds = order.OrderConsolidationId is int consolidationId
            ? await _db.Orders
                .Where(candidate => candidate.OrderConsolidationId == consolidationId)
                .Select(candidate => candidate.Id)
                .ToListAsync()
            : new List<int> { orderId };
        var deliveries = await _db.Deliveries
            .Include(delivery => delivery.Order)
            .Where(delivery => delivery.DeliveryRouteId == id
                && delivery.OrderId.HasValue
                && memberIds.Contains(delivery.OrderId.Value))
            .ToListAsync();
        if (deliveries.Count == 0) return NotFound("La entrega no se encontró en esta ruta.");

        if (deliveries.Any(delivery => delivery.Status is DeliveryStatus.Delivered or DeliveryStatus.NotDelivered))
            return Conflict("La bolsa ya tiene pedidos cerrados en esta ruta y no se puede retirar parcialmente.");

        foreach (var delivery in deliveries)
        {
            if (delivery.Order is not null)
            {
                delivery.Order.DeliveryRouteId = null;
                delivery.Order.Status = Models.OrderStatus.Pending;
            }
        }

        _db.Deliveries.RemoveRange(deliveries);
        await _db.SaveChangesAsync();

        await _hub.Clients.Group(SignalRGroupNames.Route(_tenant.ActiveBusinessId, route.DriverToken)).SendAsync("RouteUpdated", new { id = route.Id });
        await NotifyRouteDriverAsync(route, "📦 Parada eliminada de ruta",
            order.OrderConsolidationId is int removedConsolidationId
                ? $"Se eliminó la bolsa #{removedConsolidationId} completa de {route.Name}."
                : $"Se eliminó un pedido de {route.Name}.",
            new Dictionary<string, string> { { "action", "REFRESH_ROUTE" } });

        return Ok(new
        {
            Message = order.OrderConsolidationId is int removedId
                ? $"Bolsa #{removedId} y sus pedidos devueltos a pendientes."
                : "Pedido eliminado de la ruta correctamente"
        });
    }

    [HttpDelete("{id}/remove-tanda/{tandaParticipantId}")]
    public async Task<IActionResult> RemoveTandaFromRoute(int id, Guid tandaParticipantId)
    {
        var route = await _db.DeliveryRoutes.FirstOrDefaultAsync(r => r.Id == id);
        if (route == null) return NotFound("Ruta no encontrada");

        var delivery = await _db.Deliveries.FirstOrDefaultAsync(d =>
            d.DeliveryRouteId == id && d.TandaParticipantId == tandaParticipantId);
        if (delivery == null) return NotFound("Entrega de tanda no encontrada en esta ruta.");

        _db.Deliveries.Remove(delivery);
        await _db.SaveChangesAsync();

        await _hub.Clients.Group(SignalRGroupNames.Route(_tenant.ActiveBusinessId, route.DriverToken)).SendAsync("RouteUpdated", new { id = route.Id });
        await NotifyRouteDriverAsync(route, "✨ Tanda eliminada de ruta",
            $"Se eliminó una tanda de {route.Name}.",
            new Dictionary<string, string> { { "action", "REFRESH_ROUTE" } });

        return Ok(new { Message = "Tanda eliminada de la ruta correctamente" });
    }

    /// <summary>GET /api/routes/available-tandas - Lista todas las tandas activas no entregadas ni asignadas.</summary>
    [HttpGet("available-tandas")]
    public async Task<ActionResult<List<AvailableTandaDto>>> GetAvailableTandas()
    {
        var participants = await _db.TandaParticipants
            .Include(p => p.Client)
            .Include(p => p.Tanda)
                .ThenInclude(t => t!.Product)
            .Where(p => !p.IsDelivered && p.Tanda != null && p.Tanda.Status == "Active")
            .ToListAsync();

        // ID de participantes que ya están en una ruta activa
        var assignedIds = await _db.Deliveries
            .Where(d => d.TandaParticipantId != null
                        && (d.DeliveryRoute.Status == RouteStatus.Pending || d.DeliveryRoute.Status == RouteStatus.Active))
            .Select(d => d.TandaParticipantId!.Value)
            .ToListAsync();

        var nowUtc = DateTime.UtcNow.Date;
        var result = participants
            .Where(p => !assignedIds.Contains(p.Id))
            .Select(p =>
            {
                var startDate = p.Tanda!.StartDate.Date;
                int currentWeek = TandaWeekCalculator.CalculateCurrentWeek(
                    startDate,
                    nowUtc);
                return new AvailableTandaDto(
                    TandaParticipantId: p.Id,
                    TandaId: p.TandaId,
                    TandaName: p.Tanda!.Name,
                    TandaProductName: p.Tanda.Product?.Name,
                    Week: currentWeek,
                    TotalWeeks: p.Tanda.TotalWeeks,
                    Variant: p.Variant,
                    ClientId: p.CustomerId,
                    ClientName: p.Client?.Name ?? p.CustomerName ?? "Tanda",
                    ClientAddress: p.Client?.Address,
                    ClientPhone: p.Client?.Phone,
                    ClientLatitude: p.Client?.Latitude,
                    ClientLongitude: p.Client?.Longitude,
                    DeliveryInstructions: p.Client?.DeliveryInstructions
                );
            })
            .OrderBy(t => t.TandaName)
            .ThenBy(t => t.ClientName)
            .ToList();

        return Ok(result);
    }

    // ═══════════════════════════════════════════
    //  RE-ARMADO DE RUTA EXISTENTE
    // ═══════════════════════════════════════════

    /// <summary>
    /// PUT /api/routes/{id}/recompose — Rehace las paradas pendientes de una ruta existente.
    /// Las entregas ya Delivered o Failed quedan bloqueadas. Solo se re-optimizan las Pending.
    /// </summary>
    [HttpPut("{id}/recompose")]
    public async Task<ActionResult<RecomposeRouteResponse>> Recompose(int id, [FromBody] RecomposeRouteRequest req)
    {
        var route = await _db.DeliveryRoutes
            .Include(r => r.Deliveries)
            .FirstOrDefaultAsync(r => r.Id == id);

        if (route == null) return NotFound("Ruta no encontrada.");
        if (route.Status == RouteStatus.Completed)
            return BadRequest("La ruta ya está completada y no se puede recomponer.");

        var distinctOrderIds = (req.OrderIds ?? new List<int>()).Distinct().ToList();
        var distinctTandaIds = (req.TandaParticipantIds ?? new List<Guid>()).Distinct().ToList();
        var skipped = new List<SkippedStopDto>();

        var ordersInDb = distinctOrderIds.Count > 0
            ? await _db.Orders.Include(o => o.Client)
                .Where(o => distinctOrderIds.Contains(o.Id))
                .ToListAsync()
            : new List<Order>();

        foreach (var oid in distinctOrderIds.Where(i => ordersInDb.All(o => o.Id != i)))
            skipped.Add(new SkippedStopDto("Order", oid.ToString(), $"Pedido #{oid}", "No existe"));

        var validOrders = new List<Order>();
        foreach (var o in ordersInDb)
        {
            string? reason = null;
            if (o.Status == Models.OrderStatus.Canceled) reason = "Cancelado";
            else if (o.Status == Models.OrderStatus.Delivered) reason = "Ya entregado";
            else if (o.OrderType == OrderType.PickUp) reason = "Es pickup, no delivery";
            else if (o.DeliveryRouteId != null && o.DeliveryRouteId != id) reason = "En otra ruta";
            if (reason != null)
                skipped.Add(new SkippedStopDto("Order", o.Id.ToString(), o.Client?.Name ?? $"#{o.Id}", reason));
            else
                validOrders.Add(o);
        }

        var tandasInDb = distinctTandaIds.Count > 0
            ? await _db.TandaParticipants
                .Include(p => p.Client)
                .Include(p => p.Tanda).ThenInclude(t => t!.Product)
                .Where(p => distinctTandaIds.Contains(p.Id))
                .ToListAsync()
            : new List<TandaParticipant>();

        foreach (var tid in distinctTandaIds.Where(g => tandasInDb.All(p => p.Id != g)))
            skipped.Add(new SkippedStopDto("Tanda", tid.ToString(), "Tanda", "No existe"));

        var tandasInOtherRoutes = distinctTandaIds.Count > 0
            ? await _db.Deliveries
                .Where(d => d.TandaParticipantId != null
                            && distinctTandaIds.Contains(d.TandaParticipantId!.Value)
                            && d.DeliveryRouteId != id
                            && (d.DeliveryRoute.Status == RouteStatus.Pending || d.DeliveryRoute.Status == RouteStatus.Active))
                .Select(d => d.TandaParticipantId!.Value)
                .ToListAsync()
            : new List<Guid>();

        var validTandas = new List<TandaParticipant>();
        foreach (var p in tandasInDb)
        {
            string? reason = null;
            if (p.IsDelivered) reason = "Tanda ya entregada";
            else if (tandasInOtherRoutes.Contains(p.Id)) reason = "Ya en otra ruta activa";
            if (reason != null)
                skipped.Add(new SkippedStopDto("Tanda", p.Id.ToString(), p.Client?.Name ?? p.CustomerName ?? "Tanda", reason));
            else
                validTandas.Add(p);
        }

        var existingDeliveries = await _db.Deliveries
            .Include(d => d.Order)
            .Where(d => d.DeliveryRouteId == id)
            .ToListAsync();

        var currentPendingDeliveries = existingDeliveries
            .Where(d => d.Status != DeliveryStatus.Delivered && d.Status != DeliveryStatus.NotDelivered)
            .ToList();

        var strategy = _db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await _db.Database.BeginTransactionAsync();
            try
            {
            var newOrderIdSet = new HashSet<int>(validOrders.Select(o => o.Id));
            var newTandaIdSet = new HashSet<Guid>(validTandas.Select(p => p.Id));

            foreach (var d in currentPendingDeliveries)
            {
                bool stillWanted = (d.Kind == DeliveryKind.Order && d.OrderId != null && newOrderIdSet.Contains(d.OrderId.Value))
                                || (d.Kind == DeliveryKind.Tanda && d.TandaParticipantId != null && newTandaIdSet.Contains(d.TandaParticipantId.Value));
                if (!stillWanted)
                {
                    if (d.Kind == DeliveryKind.Order && d.Order != null)
                    {
                        d.Order.DeliveryRouteId = null;
                        if (d.Order.Status == Models.OrderStatus.InRoute) d.Order.Status = Models.OrderStatus.Pending;
                    }
                    _db.Deliveries.Remove(d);
                }
            }
            await _db.SaveChangesAsync();

            var existingOrderIds = currentPendingDeliveries
                .Where(d => d.Kind == DeliveryKind.Order && d.OrderId != null)
                .Select(d => d.OrderId!.Value).ToHashSet();
            var existingTandaIds = currentPendingDeliveries
                .Where(d => d.Kind == DeliveryKind.Tanda && d.TandaParticipantId != null)
                .Select(d => d.TandaParticipantId!.Value).ToHashSet();

            foreach (var o in validOrders.Where(o => !existingOrderIds.Contains(o.Id)))
            {
                o.DeliveryRouteId = id;
                o.Status = Models.OrderStatus.InRoute;
                _db.Deliveries.Add(new Delivery { Order = o, Kind = DeliveryKind.Order, DeliveryRouteId = id, SortOrder = 999, Status = DeliveryStatus.Pending });
            }
            foreach (var p in validTandas.Where(p => !existingTandaIds.Contains(p.Id)))
                _db.Deliveries.Add(new Delivery { TandaParticipantId = p.Id, Kind = DeliveryKind.Tanda, DeliveryRouteId = id, SortOrder = 999, Status = DeliveryStatus.Pending });

            await _db.SaveChangesAsync();

            var allCurrent = await _db.Deliveries
                .Include(d => d.Order).ThenInclude(o => o!.OrderConsolidation)
                .Include(d => d.Order).ThenInclude(o => o!.Client)
                .Include(d => d.TandaParticipant).ThenInclude(p => p!.Client)
                .Where(d => d.DeliveryRouteId == id)
                .ToListAsync();

            var locked = allCurrent
                .Where(d => d.Status == DeliveryStatus.Delivered || d.Status == DeliveryStatus.NotDelivered)
                .OrderBy(d => d.SortOrder).ToList();
            var pendingToOptimize = allCurrent
                .Where(d => d.Status != DeliveryStatus.Delivered && d.Status != DeliveryStatus.NotDelivered)
                .ToList();

            var lockedGroups = locked
                .GroupBy(StopIdFor)
                .OrderBy(group => group.Min(delivery => delivery.SortOrder))
                .ToList();
            for (int i = 0; i < lockedGroups.Count; i++)
                foreach (var delivery in lockedGroups[i])
                    delivery.SortOrder = i + 1;
            int offsetForPending = lockedGroups.Count + 1;

            if (pendingToOptimize.Count > 0)
            {
                var depot = await DepotCenterAsync();
                var centerLat = depot.lat;
                var centerLng = depot.lng;
                var pendingGroups = pendingToOptimize
                    .GroupBy(StopIdFor)
                    .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.OrdinalIgnoreCase);
                var stops = pendingGroups.Select(group =>
                {
                    var delivery = group.Value[0];
                    var consolidation = delivery.Order?.OrderConsolidation;
                    var primaryOrder = consolidation is null
                        ? delivery.Order
                        : group.Value.Select(item => item.Order).FirstOrDefault(order => order?.Id == consolidation.PrimaryOrderId);
                    var client = delivery.Kind == DeliveryKind.Tanda ? delivery.TandaParticipant?.Client : primaryOrder?.Client;
                    return new RouteStop(
                        group.Key,
                        consolidation is null ? client?.Latitude : consolidation.PrimaryLatitude,
                        consolidation is null ? client?.Longitude : consolidation.PrimaryLongitude);
                }).ToList();
                var optimized = TryUseRequestedStopOrder(stops, req.OrderedStopIds)
                    ?? (req.UseRoadOptimizer
                        ? await _optimizer.OptimizeWithRoadNetworkAsync(stops, centerLat, centerLng, HttpContext.RequestAborted)
                        : await _optimizer.OptimizeAsync(stops, centerLat, centerLng, HttpContext.RequestAborted));
                for (int i = 0; i < optimized.OrderedStopIds.Count; i++)
                    if (pendingGroups.TryGetValue(optimized.OrderedStopIds[i], out var groupedDeliveries))
                        foreach (var delivery in groupedDeliveries)
                            delivery.SortOrder = offsetForPending + i;
            }

            await _db.SaveChangesAsync();
            await transaction.CommitAsync();

            try
            {
                await _hub.Clients.Group(SignalRGroupNames.Route(_tenant.ActiveBusinessId, route.DriverToken)).SendAsync("RouteUpdated", new { id = route.Id });
                await NotifyRouteDriverAsync(route, "🔄 Ruta actualizada", $"{route.Name} fue recompuesta.", new Dictionary<string, string> { { "action", "REFRESH_ROUTE" } });
            }
            catch (Exception ex) { _logger.LogWarning(ex, "Error notificando recompose"); }

            var routeDto = await MapRouteDto(id);
            return Ok(new RecomposeRouteResponse(routeDto, skipped));
        }
            catch (Exception ex)
            {
                await transaction.RollbackAsync();
                _logger.LogError(ex, "[Recompose] ERROR: {Message} | INNER: {Inner}", ex.Message, ex.InnerException?.Message ?? "");
                return StatusCode(500, new { message = "Error al recomponer la ruta.", detail = ex.Message });
            }
        });
    }

    // ═══════════════════════════════════════════
    //  HELPERS & DELETE
    // ═══════════════════════════════════════════

    private async Task<RouteDto> MapRouteDto(int routeId)
    {
        var route = await _db.DeliveryRoutes.FirstAsync(r => r.Id == routeId);

        var deliveries = await _db.Deliveries
            .Include(d => d.Order).ThenInclude(o => o!.Client)
            .Include(d => d.Order).ThenInclude(o => o!.OrderConsolidation)
            .Include(d => d.Order).ThenInclude(o => o!.Payments)
            .Include(d => d.Order).ThenInclude(o => o!.Items)
            .Include(d => d.Order).ThenInclude(o => o!.Packages)
            .Include(d => d.TandaParticipant).ThenInclude(p => p!.Client)
            .Include(d => d.TandaParticipant).ThenInclude(p => p!.Tanda).ThenInclude(t => t!.Product)
            .Include(d => d.Evidences)
            .Where(d => d.DeliveryRouteId == routeId)
            .OrderBy(d => d.SortOrder)
            .ToListAsync();

        var expenses = await _db.DriverExpenses
            .Where(e => e.DeliveryRouteId == routeId)
            .Select(e => new DriverExpenseDto(e.Id, e.DeliveryRouteId, null, e.Amount, e.ExpenseType, e.Date, e.Notes, e.EvidencePath, e.CreatedAt))
            .ToListAsync();

        var frontendUrl = await FrontendUrlAsync();
        return new RouteDto(
            Id: route.Id,
            DriverToken: route.DriverToken,
            DriverLink: $"{frontendUrl}/repartidor/{route.DriverToken}",
            Status: route.Status.ToString(),
            CreatedAt: route.CreatedAt,
            StartedAt: route.StartedAt,
            LiquidatedAt: route.LiquidatedAt,
            Name: string.IsNullOrWhiteSpace(route.Name) ? null : route.Name,
            Deliveries: deliveries.Select(MapDeliveryToDto).ToList(),
            Expenses: expenses
        );
    }

    private static OptimizedRoute? TryUseRequestedStopOrder(
        IReadOnlyCollection<RouteStop> stops,
        IReadOnlyCollection<string>? requestedStopIds)
    {
        if (requestedStopIds == null) return null;

        var expectedIds = stops.Select(stop => stop.Id).ToHashSet(StringComparer.Ordinal);
        var requestedIds = requestedStopIds.ToList();
        if (requestedIds.Count != expectedIds.Count
            || requestedIds.Distinct(StringComparer.Ordinal).Count() != expectedIds.Count
            || requestedIds.Any(stopId => !expectedIds.Contains(stopId)))
        {
            return null;
        }

        return new OptimizedRoute(requestedIds, 0, 0, "confirmed-preview");
    }

    [HttpDelete("{id}")]
    public async Task<IActionResult> Delete(int id)
    {
        var strategy = _db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync<IActionResult>(async () =>
        {
            await using var transaction = await _db.Database.BeginTransactionAsync();
            try
            {
            var route = await _db.DeliveryRoutes
                .Include(r => r.Deliveries)
                .Include(r => r.ChatMessages)
                .Include(r => r.Orders)
                .FirstOrDefaultAsync(r => r.Id == id);

            if (route == null) return NotFound(new { message = "Ruta no encontrada" });

            string routeName = route.Name ?? $"Ruta #{id}";
            string driverToken = route.DriverToken;

            var linkedOrders = await _db.Orders.Where(o => o.DeliveryRouteId == id).ToListAsync();
            foreach (var order in linkedOrders)
            {
                order.DeliveryRouteId = null;
                if (order.Status == OrderStatus.InRoute) order.Status = OrderStatus.Pending;
            }

            var deliveryIds = route.Deliveries.Select(d => d.Id).ToList();

            var chats = await _db.ChatMessages
                .Where(c => c.DeliveryRouteId == id || (c.DeliveryId != null && deliveryIds.Contains(c.DeliveryId.Value)))
                .ToListAsync();
            if (chats.Any()) _db.ChatMessages.RemoveRange(chats);

            var expenses = await _db.DriverExpenses.Where(e => e.DeliveryRouteId == id).ToListAsync();
            if (expenses.Any()) _db.DriverExpenses.RemoveRange(expenses);

            var evidences = await _db.DeliveryEvidences.Where(e => deliveryIds.Contains(e.DeliveryId)).ToListAsync();
            if (evidences.Any()) _db.DeliveryEvidences.RemoveRange(evidences);

            if (route.Deliveries.Any()) _db.Deliveries.RemoveRange(route.Deliveries);
            _db.DeliveryRoutes.Remove(route);

            await _db.SaveChangesAsync();
            await transaction.CommitAsync();

            try
            {
                await _hub.Clients.Group(SignalRGroupNames.Route(_tenant.ActiveBusinessId, driverToken)).SendAsync("RouteDeleted", new { Message = $"La ruta '{routeName}' fue eliminada por el administrador." });
                if (!string.IsNullOrEmpty(driverToken))
                    await _push.NotifyDriverFcmAsync(driverToken, "🚫 Ruta cancelada", $"La ruta {routeName} fue eliminada.");
            }
            catch { }

            return Ok(new { message = "Ruta eliminada correctamente y pedidos liberados." });
        }
            catch (Exception ex)
            {
                await transaction.RollbackAsync();
                return BadRequest(new { message = $"Error al eliminar la ruta: {ex.Message}" });
            }
        });
    }

    // ═══════════════════════════════════════════
    //  LIQUIDACIÓN DE RUTA (CORTE DE CAJA)
    // ═══════════════════════════════════════════
    [HttpPost("{id}/liquidate")]
    public async Task<IActionResult> LiquidateRoute(int id)
    {
        var route = await _db.DeliveryRoutes.FirstOrDefaultAsync(r => r.Id == id);
        if (route == null) return NotFound("Ruta no encontrada");
        if (route.Status == RouteStatus.Canceled)
            return Conflict(new { message = "No se puede liquidar una ruta cancelada." });
        if (route.LiquidatedAt != null)
            return Ok(new { Message = "La ruta ya estaba liquidada.", route.LiquidatedAt });

        var deliveries = await _db.Deliveries
            .Include(d => d.Order)
            .Include(d => d.TandaParticipant)
            .Where(d => d.DeliveryRouteId == id)
            .ToListAsync();

        if (deliveries.Count == 0)
            return Conflict(new { message = "La ruta no tiene paradas para liquidar." });

        var unresolvedCount = deliveries.Count(d =>
            d.Status != DeliveryStatus.Delivered && d.Status != DeliveryStatus.NotDelivered);
        if (unresolvedCount > 0)
            return Conflict(new
            {
                message = $"No se puede liquidar: quedan {unresolvedCount} parada(s) sin resolver.",
                unresolvedCount
            });

        var now = DateTime.UtcNow;
        foreach (var delivery in deliveries)
        {
            if (delivery.Order != null)
            {
                delivery.Order.Status = delivery.Status == DeliveryStatus.Delivered
                    ? Models.OrderStatus.Delivered
                    : Models.OrderStatus.NotDelivered;
            }

            if (delivery.Status == DeliveryStatus.Delivered && delivery.TandaParticipant != null)
            {
                delivery.TandaParticipant.IsDelivered = true;
                delivery.TandaParticipant.DeliveryDate ??= delivery.DeliveredAt ?? now;
            }
        }

        route.Status = RouteStatus.Completed;
        route.CompletedAt ??= now;
        route.LiquidatedAt = now;
        await _db.SaveChangesAsync();

        return Ok(new { Message = "Ruta liquidada exitosamente.", route.LiquidatedAt });
    }

    /// <summary>GET /api/routes/exchange-rate - Tipo de cambio diario del negocio</summary>
    [HttpGet("exchange-rate")]
    public async Task<ActionResult<DailyExchangeRateDto>> GetDailyExchangeRate()
    {
        var settings = await _db.GetOrCreateTenantSettingsAsync();
        return Ok(new DailyExchangeRateDto(settings.DailyExchangeRate, settings.ExchangeRateUpdatedAt));
    }

    /// <summary>POST /api/routes/exchange-rate - Actualiza tipo de cambio diario del negocio</summary>
    [HttpPost("exchange-rate")]
    public async Task<ActionResult<DailyExchangeRateDto>> SetDailyExchangeRate([FromBody] SetExchangeRateRequest req)
    {
        if (req.ExchangeRate <= 0 || req.ExchangeRate > 200)
            return BadRequest(new { message = "El tipo de cambio debe ser mayor a 0." });

        var settings = await _db.GetOrCreateTenantSettingsAsync();
        settings.DailyExchangeRate = req.ExchangeRate;
        settings.ExchangeRateUpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();

        await _hub.Clients.Group(SignalRGroupNames.Admins(_tenant.ActiveBusinessId)).SendAsync("ExchangeRateUpdated", new
        {
            ExchangeRate = settings.DailyExchangeRate,
            UpdatedAt = settings.ExchangeRateUpdatedAt
        });

        return Ok(new DailyExchangeRateDto(settings.DailyExchangeRate, settings.ExchangeRateUpdatedAt));
    }
}
