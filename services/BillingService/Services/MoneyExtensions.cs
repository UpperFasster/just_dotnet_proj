using Billing.Grpc;

namespace BillingService.Services;

public static class MoneyExtensions
{
    public static decimal ToDecimal(this Money m) =>
        m.Units + (m.Nanos / 1_000_000_000m);

    public static Money FromDecimal(decimal amount, string currency)
    {
        var units = decimal.ToInt64(decimal.Truncate(amount));
        var nanos = decimal.ToInt32(decimal.Round((amount - units) * 1_000_000_000m, 0, MidpointRounding.AwayFromZero));
        return new Money { Currency = currency, Units = units, Nanos = nanos };
    }
}
