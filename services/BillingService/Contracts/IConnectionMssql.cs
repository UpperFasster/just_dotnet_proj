using Microsoft.Data.SqlClient;

public interface IConnectionMssql
{
    string Name { get; }
    SqlConnection Create();
    Task<SqlConnection> OpenAsync(CancellationToken ct = default);
}