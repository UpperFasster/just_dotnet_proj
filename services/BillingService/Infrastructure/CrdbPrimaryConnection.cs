using DbConnectionLib;
using Npgsql;

public sealed class CrdbPrimaryConnection : PsqlConnectionFactoryBase, IConnectionPsql
{
    public CrdbPrimaryConnection(IConfiguration cfg)
        : base("crdb-primary",
               cfg.GetConnectionString("CrdbPrimary")
               ?? throw new InvalidOperationException("ConnectionStrings:CrdbPrimary is missing")) { }

    public new NpgsqlConnection Create() => base.Create();
}