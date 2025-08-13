using BillingService.Services;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddGrpc();

builder.Services.AddScoped<IConnectionMssql, MssqlPrimaryConnection>();
builder.Services.AddScoped<IConnectionPsql,  CrdbPrimaryConnection>();

var app = builder.Build();

app.MapGrpcService<BillingServiceImpl>();
app.MapGet("/", () => "Communication with gRPC endpoints must be made through a gRPC client. To learn how to create a client, visit: https://go.microsoft.com/fwlink/?linkid=2086909");

app.Run();
