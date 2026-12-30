using System.Text.Json;
using EntregasApi.Models;

namespace EntregasApi.Services;

public static class LabelTemplateProfilePolicy
{
    public const double MinCustomWidthMm = 20;
    public const double MaxCustomWidthMm = 216;
    public const double MinCustomHeightMm = 15;
    public const double MaxCustomHeightMm = 297;

    public static (double Width, double Height) GetDimensions(LabelMediaSize mediaSize) => mediaSize switch
    {
        LabelMediaSize.Square50x50 => (50, 50),
        LabelMediaSize.Shipping4x6 => (101.6, 152.4),
        LabelMediaSize.Custom => (80, 50),
        _ => throw new ArgumentOutOfRangeException(nameof(mediaSize))
    };

    public static bool IsValidCustomDimensions(double widthMm, double heightMm) =>
        double.IsFinite(widthMm) &&
        double.IsFinite(heightMm) &&
        widthMm >= MinCustomWidthMm &&
        widthMm <= MaxCustomWidthMm &&
        heightMm >= MinCustomHeightMm &&
        heightMm <= MaxCustomHeightMm;

    public static (double MinimumQr, double MinimumBarcodeWidth) GetMinimumReadableSizes(LabelMediaSize mediaSize)
    {
        var (qr, barcodeWidth, _) = GetMinimumReadableSizes(mediaSize, GetDimensions(mediaSize).Width, GetDimensions(mediaSize).Height);
        return (qr, barcodeWidth);
    }

    public static (double MinimumQr, double MinimumBarcodeWidth, double MinimumBarcodeHeight) GetMinimumReadableSizes(
        LabelMediaSize mediaSize,
        double canvasWidthMm,
        double canvasHeightMm)
    {
        if (mediaSize == LabelMediaSize.Square50x50)
        {
            return (20, 30, 10);
        }
        if (mediaSize == LabelMediaSize.Shipping4x6)
        {
            return (28, 45, 10);
        }

        var minSide = Math.Min(canvasWidthMm, canvasHeightMm);
        var minQr = Math.Clamp(Math.Floor(minSide * 0.30), 10, 24);
        var minBarcodeWidth = Math.Clamp(Math.Floor(canvasWidthMm * 0.45), 18, 42);
        var minBarcodeHeight = minSide < 35 ? 6 : 8;
        return (minQr, minBarcodeWidth, minBarcodeHeight);
    }

    public static (double Width, double Height) ExtractCanvasDimensions(string? designJson, LabelMediaSize fallbackMediaSize)
    {
        if (!string.IsNullOrWhiteSpace(designJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(designJson);
                if (doc.RootElement.TryGetProperty("canvas", out var canvas) &&
                    canvas.ValueKind == JsonValueKind.Object &&
                    canvas.TryGetProperty("widthMm", out var w) && w.TryGetDouble(out var width) &&
                    canvas.TryGetProperty("heightMm", out var h) && h.TryGetDouble(out var height) &&
                    IsValidCustomDimensions(width, height))
                {
                    return (Math.Round(width, 2), Math.Round(height, 2));
                }
            }
            catch
            {
                // fallback
            }
        }
        return GetDimensions(fallbackMediaSize);
    }
}
