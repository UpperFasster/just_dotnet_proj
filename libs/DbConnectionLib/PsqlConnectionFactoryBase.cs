using Npgsql;

namespace DbConnectionLib;

public abstract class PsqlConnectionFactoryBase : DbConnectionFactoryBase<NpgsqlConnection>
{
    protected PsqlConnectionFactoryBase(string name, string connectionString)
        : base(name, connectionString) { }
}
