using EntregasApi.DTOs;
using EntregasApi.Models;

namespace EntregasApi.Services;

public static class PublicPayoutAccountMapper
{
    public static PublicPayoutAccountDto ToDto(PayoutAccount account)
    {
        return new PublicPayoutAccountDto(
            account.Id,
            account.Kind switch
            {
                PayoutAccountKind.Clabe => "clabe",
                PayoutAccountKind.DebitCard => "debitCard",
                PayoutAccountKind.BankAccount => "bankAccount",
                PayoutAccountKind.Phone => "phone",
                _ => "bankAccount"
            },
            account.Kind switch
            {
                PayoutAccountKind.Clabe => "CLABE interbancaria",
                PayoutAccountKind.DebitCard => "Tarjeta de débito",
                PayoutAccountKind.BankAccount => "Cuenta bancaria",
                PayoutAccountKind.Phone => "Celular SPEI",
                _ => "Cuenta bancaria"
            },
            account.HolderName,
            account.BankName,
            account.Alias,
            account.AccountNumber,
            account.Notes,
            account.IsDefault);
    }
}
