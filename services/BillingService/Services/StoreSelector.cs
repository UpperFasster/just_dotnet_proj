namespace BillingService.Services;

public enum Store { Mssql, Psql }

public static class StoreSelector
{
    public static Store ChooseForTenant(string tenantId) =>
        tenantId.StartsWith("eu", StringComparison.OrdinalIgnoreCase) ? Store.Psql : Store.Mssql;
}
