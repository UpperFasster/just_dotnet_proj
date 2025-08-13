using Microsoft.Data.SqlClient;

namespace DbConnectionLib;

public abstract class MssqlConnectionFactoryBase : DbConnectionFactoryBase<SqlConnection>
{
    protected MssqlConnectionFactoryBase(string name, string connectionString)
        : base(name, connectionString) { }
}
