using Npgsql;

public interface IConnectionPsql
{
    string Name { get; }
    NpgsqlConnection Create();
    Task<NpgsqlConnection> OpenAsync(CancellationToken ct = default);
}