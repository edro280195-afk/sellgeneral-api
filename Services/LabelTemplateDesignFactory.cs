using System.Text.Json;
using EntregasApi.Models;

namespace EntregasApi.Services;

/// <summary>Diseños seguros de arranque para cualquier tamaño físico. La marca de la tienda se resuelve como dato.</summary>
public static class LabelTemplateDesignFactory
{
    public static string CreateDefaultDesign(LabelTemplateKind kind, LabelMediaSize mediaSize) =>
        CreateDefaultDesign(kind, mediaSize, null, null);

    public static string CreateDefaultDesign(
        LabelTemplateKind kind,
        LabelMediaSize mediaSize,
        double? customWidthMm,
        double? customHeightMm)
    {
        var (defaultW, defaultH) = LabelTemplateProfilePolicy.GetDimensions(mediaSize);
        var width = mediaSize == LabelMediaSize.Custom && customWidthMm.HasValue
            ? Math.Round(customWidthMm.Value, 2)
            : defaultW;
        var height = mediaSize == LabelMediaSize.Custom && customHeightMm.HasValue
            ? Math.Round(customHeightMm.Value, 2)
            : defaultH;

        return kind switch
        {
            LabelTemplateKind.OrderPackage => CreateOrderPackageDesign(mediaSize, width, height),
            LabelTemplateKind.InventoryBox => CreateInventoryBoxDesign(mediaSize, width, height),
            LabelTemplateKind.InventoryItem => CreateInventoryItemDesign(mediaSize, width, height),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
    }

    private static string CreateOrderPackageDesign(LabelMediaSize mediaSize, double width, double height)
    {
        if (mediaSize == LabelMediaSize.Square50x50)
        {
            return Serialize(width, height,
            [
                Data("business-name", "business.name", 3, 3, 44, 5, 13, 700, "center"),
                Text("recipient-kicker", "ENTREGAR A", 3, 10, 25, 3, 6, 700, "left"),
                Data("client-name", "order.clientName", 3, 14, 25, 10, 13, 800, "left", wrap: true),
                Data("package-number", "package.number", 30, 11, 17, 8, 18, 800, "center", prefix: "#"),
                Qr("package-qr", "package.qrCodeValue", 28, 21, 20),
                Data("package-total", "package.total", 29, 40, 18, 3, 6, 600, "center", suffix: " BOLSAS"),
                Data("address", "order.address", 3, 27, 24, 15, 7, 600, "left", wrap: true)
            ]);
        }

        if (mediaSize == LabelMediaSize.Shipping4x6)
        {
            return Serialize(width, height,
            [
                Data("business-name", "business.name", 6, 6, 89.6, 8, 24, 800, "center"),
                Text("recipient-kicker", "ENTREGAR A", 6, 20, 54, 4, 9, 700, "left"),
                Data("client-name", "order.clientName", 6, 26, 54, 12, 21, 800, "left", wrap: true),
                Data("client-phone", "order.phone", 6, 40, 54, 5, 10, 600, "left", prefix: "Tel. "),
                Data("address", "order.address", 6, 49, 54, 28, 12, 600, "left", wrap: true),
                Text("package-kicker", "BOLSA", 67, 20, 28.6, 4, 9, 700, "center"),
                Data("package-number", "package.number", 67, 26, 28.6, 14, 36, 800, "center", prefix: "#"),
                Qr("package-qr", "package.qrCodeValue", 67, 48, 28),
                Data("package-total", "package.total", 67, 79, 28.6, 4, 8, 600, "center", suffix: " BOLSAS"),
                Text("items-kicker", "CONTENIDO", 6, 86, 54, 4, 9, 700, "left"),
                Data("items", "order.itemSummary", 6, 92, 54, 34, 10, 500, "left", wrap: true),
                Data("delivery-note", "order.deliveryInstructions", 6, 130, 89.6, 9, 8, 600, "left", wrap: true, prefix: "Nota: ")
            ]);
        }

        // Diseño adaptativo para cualquier medida personalizada (desde mini 30×20 mm hasta grandes)
        var (minQr, _, _) = LabelTemplateProfilePolicy.GetMinimumReadableSizes(mediaSize, width, height);
        var pad = Math.Round(Math.Clamp(Math.Min(width, height) * 0.05, 1.5, 5), 1);
        var innerW = Math.Round(width - pad * 2, 2);
        var innerH = Math.Round(height - pad * 2, 2);

        if (height >= 95)
        {
            // Vertical grande (ej. 100×120, 100×150, A6, etc.)
            var qrSize = Math.Round(Math.Clamp(Math.Min(innerW * 0.34, innerH * 0.25), minQr, 34), 1);
            var leftW = Math.Round(innerW - qrSize - 4, 2);
            var rightX = Math.Round(pad + leftW + 4, 2);
            return Serialize(width, height,
            [
                Data("business-name", "business.name", pad, pad, innerW, 8, 20, 800, "center"),
                Line("header-line", pad, pad + 10, innerW),
                Text("recipient-kicker", "ENTREGAR A", pad, pad + 13, leftW, 4, 8, 700, "left"),
                Data("client-name", "order.clientName", pad, pad + 18, leftW, 13, 18, 800, "left", wrap: true),
                Data("client-phone", "order.phone", pad, pad + 32, leftW, 5, 9, 600, "left", prefix: "Tel. "),
                Data("address", "order.address", pad, pad + 39, leftW, Math.Max(14, innerH * 0.24), 10, 600, "left", wrap: true),
                Text("package-kicker", "BOLSA", rightX, pad + 13, qrSize, 4, 8, 700, "center"),
                Data("package-number", "package.number", rightX, pad + 18, qrSize, 12, 28, 800, "center", prefix: "#"),
                Qr("package-qr", "package.qrCodeValue", rightX, pad + 32, qrSize),
                Data("package-total", "package.total", rightX, Math.Min(height - pad - 5, pad + 33 + qrSize), qrSize, 4, 7, 600, "center", suffix: " BOLSAS"),
                Data("items", "order.itemSummary", pad, Math.Min(height - pad - 20, pad + innerH * 0.68), innerW, Math.Max(12, innerH * 0.24), 9, 500, "left", wrap: true)
            ]);
        }

        // Horizontal / compacta / mediana (ej. 50×30, 70×40, 80×50, 100×50, 100×75, 100×100)
        var maxQrByHeight = Math.Max(minQr, innerH - 7);
        var maxQrByWidth = Math.Max(minQr, innerW * 0.40);
        var compactQr = Math.Round(Math.Clamp(Math.Min(maxQrByHeight, maxQrByWidth), minQr, 30), 1);
        var infoW = Math.Round(Math.Max(10, innerW - compactQr - 2.5), 2);
        var qrX = Math.Round(width - pad - compactQr, 2);
        var qrY = Math.Round(Math.Min(height - pad - compactQr, pad + Math.Max(0, (innerH - compactQr) / 2)), 2);
        var headerH = Math.Round(Math.Clamp(innerH * 0.16, 3.5, 6), 1);
        var titleFont = height < 35 ? 8 : height < 55 ? 11 : 14;
        var nameFont = height < 35 ? 10 : height < 55 ? 13 : 16;
        var detailFont = height < 35 ? 6 : 8;

        var items = new List<object>
        {
            Data("business-name", "business.name", pad, pad, infoW, headerH, titleFont, 800, "left"),
            Data("client-name", "order.clientName", pad, pad + headerH + 1, infoW, Math.Round(Math.Max(6, innerH * 0.34), 1), nameFont, 800, "left", wrap: true),
            Qr("package-qr", "package.qrCodeValue", qrX, qrY, compactQr),
            Data("package-number", "package.number", pad, Math.Round(height - pad - Math.Clamp(innerH * 0.22, 4, 7), 1), infoW, Math.Round(Math.Clamp(innerH * 0.22, 4, 7), 1), Math.Max(8, titleFont), 800, "left", prefix: "Bolsa #")
        };

        if (height >= 42)
        {
            var addrY = Math.Round(pad + headerH + 1 + innerH * 0.35, 1);
            var addrH = Math.Round(Math.Max(6, height - pad - 8 - addrY), 1);
            if (addrH >= 6)
            {
                items.Add(Data("address", "order.address", pad, addrY, infoW, addrH, detailFont, 600, "left", wrap: true));
            }
        }

        return Serialize(width, height, items.ToArray());
    }

    private static string CreateInventoryBoxDesign(LabelMediaSize mediaSize, double width, double height)
    {
        var (minQr, _, _) = LabelTemplateProfilePolicy.GetMinimumReadableSizes(mediaSize, width, height);
        var pad = Math.Round(Math.Clamp(Math.Min(width, height) * 0.06, 2, 4), 1);
        var qrSize = Math.Round(Math.Clamp(Math.Min(width * 0.40, height - pad * 2 - 6), minQr, 34), 1);
        var textW = Math.Round(Math.Max(10, width - qrSize - pad * 2 - 2), 2);
        return Serialize(width, height,
        [
            Data("business-name", "business.name", pad, pad, width - pad * 2, 5, height < 35 ? 9 : 13, 700, "center"),
            Data("box-code", "box.code", pad, pad + 7, textW, 8, height < 35 ? 12 : 17, 800, "left"),
            Data("box-name", "box.name", pad, pad + 16, textW, Math.Max(6, height - pad * 2 - 17), height < 35 ? 8 : 11, 700, "left", wrap: true),
            Qr("box-qr", "box.nfcUrl", Math.Round(width - qrSize - pad, 2), Math.Round(Math.Max(pad + 6, height - qrSize - pad), 2), qrSize)
        ]);
    }

    private static string CreateInventoryItemDesign(LabelMediaSize mediaSize, double width, double height)
    {
        var (_, minBarcodeW, minBarcodeH) = LabelTemplateProfilePolicy.GetMinimumReadableSizes(mediaSize, width, height);
        var pad = Math.Round(Math.Clamp(Math.Min(width, height) * 0.06, 1.5, 4), 1);
        var innerW = Math.Round(Math.Max(minBarcodeW, width - pad * 2), 2);
        var barcodeH = Math.Round(Math.Clamp(height * 0.30, minBarcodeH, 16), 1);
        var codeH = 3.5;
        var barcodeY = Math.Round(Math.Max(pad + 8, height - pad - codeH - barcodeH - 1), 1);
        var nameY = Math.Round(pad + (height < 28 ? 0 : 5), 1);
        var nameH = Math.Round(Math.Max(5, barcodeY - nameY - 1), 1);

        var elements = new List<object>();
        if (height >= 28)
        {
            elements.Add(Data("business-name", "business.name", pad, pad, innerW, 4.5, 10, 700, "center"));
        }
        elements.Add(Data("item-name", "item.name", pad, nameY, innerW, nameH, height < 30 ? 9 : 13, 800, "left", wrap: true));
        elements.Add(Barcode("item-barcode", "item.scannableCode", pad, barcodeY, innerW, barcodeH));
        elements.Add(Data("item-code", "item.scannableCode", pad, Math.Round(height - pad - codeH, 1), innerW, codeH, 7, 600, "center"));
        return Serialize(width, height, elements.ToArray());
    }

    private static string Serialize(double width, double height, object[] elements) => JsonSerializer.Serialize(new
    {
        schemaVersion = 1,
        canvas = new { widthMm = width, heightMm = height, background = "#FFFFFF" },
        elements
    });

    private static object Text(string id, string text, double x, double y, double width, double height, int fontSize, int fontWeight, string align) =>
        new { id, type = "text", x, y, width, height, rotation = 0, visible = true, zIndex = 1, properties = new { text, fontSize, fontWeight, align } };

    private static object Data(string id, string binding, double x, double y, double width, double height, int fontSize, int fontWeight, string align, bool wrap = false, string? prefix = null, string? suffix = null) =>
        new { id, type = "data", x, y, width, height, rotation = 0, visible = true, zIndex = 2, properties = new { binding, fontSize, fontWeight, align, wrap, prefix, suffix } };

    private static object Qr(string id, string binding, double x, double y, double size) =>
        new { id, type = "qr", x, y, width = size, height = size, rotation = 0, visible = true, zIndex = 3, properties = new { binding, errorCorrection = "M" } };

    private static object Barcode(string id, string binding, double x, double y, double width, double height) =>
        new { id, type = "barcode", x, y, width, height, rotation = 0, visible = true, zIndex = 3, properties = new { binding, format = "CODE128", displayValue = false } };

    private static object Line(string id, double x, double y, double width) =>
        new { id, type = "line", x, y, width, height = 0.5, rotation = 0, visible = true, zIndex = 1, properties = new { stroke = "#111111", strokeWidth = 0.4 } };
}
