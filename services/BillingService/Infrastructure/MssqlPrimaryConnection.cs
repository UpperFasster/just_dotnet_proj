using DbConnectionLib;
using Microsoft.Data.SqlClient;

public sealed class MssqlPrimaryConnection : MssqlConnectionFactoryBase, IConnectionMssql
{
    public MssqlPrimaryConnection(IConfiguration cfg)
        : base("mssql-primary",
               cfg.GetConnectionString("MssqlPrimary")
               ?? throw new InvalidOperationException("ConnectionStrings:MssqlPrimary is missing")) { }

    public new SqlConnection Create() => base.Create();
}