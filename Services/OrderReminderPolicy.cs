using EntregasApi.Models;

namespace EntregasApi.Services;

/// <summary>
/// Reglas puras de la "campanita" de pedidos (validación, hora del aviso y texto del push).
/// Sin base de datos ni reloj propio, para poder probarlas aisladas.
/// </summary>
public static class OrderReminderPolicy
{
    public const int MaxNoteLength = 500;
    public const int MaxLeadMinutes = 720;
    public static readonly TimeSpan PastTolerance = TimeSpan.FromMinutes(2);

    public static DateTime NormalizeUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
    };

    public static string? Validate(DateTime targetAtUtc, int leadMinutes, string? note, DateTime nowUtc)
    {
        if (leadMinutes < 0 || leadMinutes > MaxLeadMinutes)
            return $"La anticipación debe estar entre 0 y {MaxLeadMinutes} minutos.";

        if (note != null && note.Trim().Length > MaxNoteLength)
            return $"La nota no puede exceder {MaxNoteLength} caracteres.";

        if (targetAtUtc == default)
            return "Falta la hora que pidió la clienta.";

        if (targetAtUtc < nowUtc - PastTolerance)
            return "La hora de la clienta ya pasó. Elige una hora futura.";

        return null;
    }

    public static DateTime ComputeRemindAt(DateTime targetAtUtc, int leadMinutes)
        => targetAtUtc.AddMinutes(-leadMinutes);

    public static bool IsOrderActionable(OrderStatus status)
        => status != OrderStatus.Delivered && status != OrderStatus.Canceled;

    public static string? CleanNote(string? note)
        => string.IsNullOrWhiteSpace(note) ? null : note.Trim();

    public static (string Title, string Body) BuildMessage(
        string clientName, DateTime targetAtUtc, string? note, DateTime nowUtc, TimeZoneInfo zone)
    {
        var name = string.IsNullOrWhiteSpace(clientName) ? "una clienta" : clientName.Trim();
        var title = $"Entrega de {name}";

        var targetLocal = TimeZoneInfo.ConvertTimeFromUtc(targetAtUtc, zone);
        var nowLocal = TimeZoneInfo.ConvertTimeFromUtc(nowUtc, zone);

        var body = $"Hora acordada: {DayLabel(targetLocal, nowLocal)} {FormatClock(targetLocal)} ({Relative(targetAtUtc - nowUtc)}).";

        var cleanNote = CleanNote(note);
        if (cleanNote != null)
            body += $" Nota: {cleanNote}";

        return (title, body);
    }

    public static string FormatClock(DateTime local)
    {
        var hour12 = local.Hour % 12 == 0 ? 12 : local.Hour % 12;
        var suffix = local.Hour < 12 ? "am" : "pm";
        return $"{hour12}:{local.Minute:00} {suffix}";
    }

    public static string DayLabel(DateTime targetLocal, DateTime nowLocal)
    {
        var days = (targetLocal.Date - nowLocal.Date).Days;
        return days switch
        {
            0 => "hoy",
            1 => "mañana",
            -1 => "ayer",
            _ => targetLocal.ToString("dd/MM")
        };
    }

    public static string Relative(TimeSpan delta)
    {
        var minutes = (int)Math.Round(Math.Abs(delta.TotalMinutes));
        if (minutes < 1) return "ahora";

        var text = minutes < 60
            ? $"{minutes} min"
            : minutes % 60 == 0
                ? $"{minutes / 60} h"
                : $"{minutes / 60} h {minutes % 60} min";

        return delta > TimeSpan.Zero ? $"en {text}" : $"hace {text}";
    }
}
