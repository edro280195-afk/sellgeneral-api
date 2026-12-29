using EntregasApi.Models;

namespace EntregasApi.Services;

/// <summary>Una parada genérica que puede ser una Order o un TandaParticipant.</summary>
public record RouteStop(
    string Id,           // identificador único, puede ser "order:42", "bag:7" o "tanda:guid"
    double? Latitude,
    double? Longitude
);

public record OptimizedRoute(
    /// <summary>Los IDs de stops en el orden óptimo (incluye stops sin coords al final).</summary>
    List<string> OrderedStopIds,
    /// <summary>Distancia total en metros (0 si no se pudo calcular).</summary>
    int DistanceMeters,
    /// <summary>Duración total estimada en segundos (0 si no se pudo calcular).</summary>
    int DurationSeconds,
    /// <summary>Origen real usado por el optimizador (sirve para mostrar al usuario).</summary>
    string Source,
    /// <summary>Polyline encoded (siguiendo calles reales). Null si fallback Haversine.</summary>
    string? PolylineEncoded = null,
    /// <summary>Mensaje explicativo opcional (ej. motivo de fallback al motor local).</summary>
    string? Message = null
);

public interface IRouteOptimizerService
{
    /// <summary>
    /// Calcula el orden óptimo de paradas. Básico/Pro usan heurística local;
    /// Elite intenta Google Routes si hay llave configurada y cae a heurística si falla.
    /// </summary>
    Task<OptimizedRoute> OptimizeAsync(
        List<RouteStop> stops,
        double startLat,
        double startLng,
        CancellationToken ct = default);

    /// <summary>
    /// Calcula el orden óptimo por red vial usando OpenRouteService (VROOM).
    /// Si ORS no está configurado o falla, conserva todas las paradas y cae al motor local.
    /// </summary>
    Task<OptimizedRoute> OptimizeWithRoadNetworkAsync(
        List<RouteStop> stops,
        double startLat,
        double startLng,
        CancellationToken ct = default);

    /// <summary>
    /// Calcula solo la geometria vial respetando el orden actual de las paradas.
    /// No cambia el orden ni aplica reglas de optimizacion del plan.
    /// </summary>
    Task<OptimizedRoute> GetRoadGeometryAsync(
        List<RouteStop> stops,
        double startLat,
        double startLng,
        CancellationToken ct = default);

    // Legacy sync API — usada por CamiService y por consumidores que aún no migran.
    List<Order> OptimizeRoute(List<Order> orders, double startLat, double startLng);
}
