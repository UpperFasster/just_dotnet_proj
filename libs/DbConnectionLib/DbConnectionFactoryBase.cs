using System.Data.Common;

namespace DbConnectionLib;

public abstract class DbConnectionFactoryBase<TConnection> where TConnection : DbConnection, new()
{
    public string Name { get; }
    protected string ConnectionString { get; }

    protected DbConnectionFactoryBase(string name, string connectionString)
    {
        Name = string.IsNullOrWhiteSpace(name) ? throw new ArgumentNullException(nameof(name)) : name;
        ConnectionString = string.IsNullOrWhiteSpace(connectionString) ? throw new ArgumentNullException(nameof(connectionString)) : connectionString;
    }

    public virtual TConnection Create()
    {
        var conn = new TConnection { ConnectionString = ConnectionString };
        return conn;
    }

    public virtual async Task<TConnection> OpenAsync(CancellationToken ct = default)
    {
        var conn = Create();
        await conn.OpenAsync(ct);
        return conn;
    }
}
