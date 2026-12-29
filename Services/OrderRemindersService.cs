using EntregasApi.Data;
using EntregasApi.Models;
using Microsoft.EntityFrameworkCore;

namespace EntregasApi.Services;

/// <summary>
/// Dispara las "campanitas" de pedidos (<see cref="OrderReminder"/>) en todos los negocios:
/// cuando llega <see cref="OrderReminder.RemindAt"/>, envía un aviso a las dueñas/administradoras
/// de ESE negocio mediante <see cref="IPushNotificationService.SendNotificationToBusinessOwnersAsync"/>.
/// </summary>
public class OrderRemindersService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IConfiguration _config;
    private readonly ILogger<OrderRemindersService> _logger;

    public OrderRemindersService(
        IServiceScopeFactory scopeFactory,
        IConfiguration config,
        ILogger<OrderRemindersService> logger)
    {
        _scopeFactory = scopeFactory;
        _config = config;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_config.GetValue("OrderReminders:Enabled", true))
        {
            _logger.LogInformation("OrderRemindersService deshabilitado por configuración.");
            return;
        }

        var interval = TimeSpan.FromSeconds(Math.Max(15, _config.GetValue("OrderReminders:IntervalSeconds", 60)));

        try { await Task.Delay(TimeSpan.FromSeconds(20), stoppingToken); }
        catch (TaskCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunOnceAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Error en la corrida de campanitas de pedidos.");
            }

            try { await Task.Delay(interval, stoppingToken); }
            catch (TaskCanceledException) { break; }
        }
    }

    public async Task RunOnceAsync(CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var maxLate = TimeSpan.FromHours(_config.GetValue("OrderReminders:MaxLateHours", 12.0));
        var zone = ResolveBusinessZone();

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var push = scope.ServiceProvider.GetRequiredService<IPushNotificationService>();

        var due = await db.OrderReminders
            .IgnoreQueryFilters()
            .Include(r => r.Order).ThenInclude(o => o.Client)
            .Where(r => r.SentAt == null
                        && r.RemindAt <= now
                        && r.Order.Status != OrderStatus.Delivered
                        && r.Order.Status != OrderStatus.Canceled)
            .OrderBy(r => r.RemindAt)
            .Take(50)
            .ToListAsync(ct);

        foreach (var reminder in due)
        {
            if (now - reminder.RemindAt > maxLate)
            {
                _logger.LogWarning(
                    "Campanita {ReminderId} (pedido {OrderId}, negocio {BusinessId}) llevaba {Late} vencida; se descarta.",
                    reminder.Id, reminder.OrderId, reminder.BusinessId, now - reminder.RemindAt);
            }
            else
            {
                var (title, body) = OrderReminderPolicy.BuildMessage(
                    reminder.Order.Client?.Name ?? string.Empty,
                    reminder.TargetAt,
                    reminder.Note,
                    now,
                    zone);

                try
                {
                    await push.SendNotificationToBusinessOwnersAsync(
                        reminder.BusinessId,
                        title,
                        body,
                        url: $"/admin/orders?focusOrder={reminder.OrderId}",
                        tag: $"order-reminder-{reminder.Id}");
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(
                        ex,
                        "No se pudo enviar la campanita {ReminderId} (pedido {OrderId}, negocio {BusinessId}).",
                        reminder.Id, reminder.OrderId, reminder.BusinessId);
                    continue;
                }
            }

            reminder.SentAt = now;
            await db.SaveChangesAsync(ct);
        }
    }

    private static TimeZoneInfo ResolveBusinessZone()
    {
        try { return BackendExtensions.GetMexicoZone(); }
        catch (Exception)
        {
            return TimeZoneInfo.CreateCustomTimeZone("MX-fallback", TimeSpan.FromHours(-6), "MX", "MX");
        }
    }
}
