using EntregasApi.Services;
using Xunit;

namespace EntregasApi.Tests;

public class TandaPaymentOcrServiceTests
{
    [Theory]
    [InlineData("Transferencia exitosa\nImporte: $1,250.50 MXN\nFecha: 15/10/2026 14:30", 1250.50)]
    [InlineData("Pago recibido por $200", 200)]
    [InlineData("Monto total MX$ 350.00", 350)]
    public void ExtractAmount_ParsesCommonMexicanBankReceipts(string ocrText, decimal expected)
    {
        var amount = TandaPaymentOcrService.ExtractAmount(ocrText);
        Assert.Equal(expected, amount);
    }

    [Fact]
    public void ExtractAmount_ReturnsNullWhenNoAmountPresent()
    {
        Assert.Null(TandaPaymentOcrService.ExtractAmount("Comprobante sin cantidades"));
    }

    [Fact]
    public void ExtractDepositDate_ParsesDateAndTimeInUtc()
    {
        var result = TandaPaymentOcrService.ExtractDepositDate("Operación realizada el 15/10/2026 14:30 hrs");
        Assert.NotNull(result);
        Assert.Equal(DateTimeKind.Utc, result!.Value.Kind);
    }
}
