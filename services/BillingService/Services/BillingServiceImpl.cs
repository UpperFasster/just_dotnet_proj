using System.Data;
using Billing.Grpc;
using Dapper;
using Grpc.Core;
using Microsoft.Data.SqlClient;
using Npgsql;

namespace BillingService.Services;

public sealed class BillingServiceImpl : Billing.Grpc.BillingService.BillingServiceBase
{
    private readonly IConnectionMssql _mssql;
    private readonly IConnectionPsql _psql;
    private readonly ILogger<BillingServiceImpl> _log;

    public BillingServiceImpl(IConnectionMssql mssql, IConnectionPsql psql, ILogger<BillingServiceImpl> log)
    {
        _mssql = mssql;
        _psql = psql;
        _log = log;
    }

    private static (decimal subtotal, decimal tax, decimal total, string currency) ComputeTotals(IEnumerable<InvoiceItem> items)
    {
        string? currency = null;
        decimal subtotal = 0m;

        foreach (var it in items)
        {
            currency ??= it.UnitPrice.Currency;
            if (!string.Equals(currency, it.UnitPrice.Currency, StringComparison.OrdinalIgnoreCase))
                throw new RpcException(new Status(StatusCode.InvalidArgument, "Mixed currencies in one invoice are not supported"));

            var line = it.UnitPrice.ToDecimal() * it.Quantity;
            subtotal += decimal.Round(line, 2, MidpointRounding.ToEven);
        }

        var tax = 0m;
        var total = subtotal + tax;
        return (subtotal, tax, total, currency ?? "USD");
    }

    private static bool IsUniqueViolation(Exception ex) => ex switch
    {
        SqlException sqlEx when sqlEx.Number is 2627 or 2601 => true,
        PostgresException pgEx when pgEx.SqlState == "23505" => true,
        _ => false
    };

    public override async Task<CreateInvoiceResponse> CreateInvoice(CreateInvoiceRequest request, ServerCallContext ctx)
    {
        if (request.Items.Count == 0)
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Invoice must contain at least one item"));
        if (!Guid.TryParse(request.TenantId, out var tenantId))
            throw new RpcException(new Status(StatusCode.InvalidArgument, "tenant_id is invalid UUID"));
        if (!Guid.TryParse(request.AccountId, out var accountId))
            throw new RpcException(new Status(StatusCode.InvalidArgument, "account_id is invalid UUID"));

        var (subtotal, tax, total, currency) = ComputeTotals(request.Items);
        var now = DateTime.UtcNow;
        var invoiceId = Guid.NewGuid();
        var number = $"INV-{now:yyyyMMdd}-{invoiceId.ToString()[..8].ToUpperInvariant()}";

        var store = StoreSelector.ChooseForTenant(request.TenantId);

        if (store == Store.Mssql)
        {
            await using var db = await _mssql.OpenAsync(ctx.CancellationToken);
            await using var tx = await db.BeginTransactionAsync(ctx.CancellationToken);
            try
            {
                await InsertInvoiceAsync(db, tx, ctx.CancellationToken, invoiceId, tenantId, accountId, number, subtotal, tax, total, request.MetadataJson, now);
                await InsertItemsAsync(db, tx, ctx.CancellationToken, invoiceId, request.Items, now);
                await tx.CommitAsync(ctx.CancellationToken);
            }
            catch
            {
                await tx.RollbackAsync();
                throw;
            }
        }
        else
        {
            await using var db = await _psql.OpenAsync(ctx.CancellationToken);
            await using var tx = await db.BeginTransactionAsync(ctx.CancellationToken);
            try
            {
                await InsertInvoiceAsync(db, tx, ctx.CancellationToken, invoiceId, tenantId, accountId, number, subtotal, tax, total, request.MetadataJson, now);
                await InsertItemsAsync(db, tx, ctx.CancellationToken, invoiceId, request.Items, now);
                await tx.CommitAsync(ctx.CancellationToken);
            }
            catch
            {
                await tx.RollbackAsync();
                throw;
            }
        }

        var proto = new Invoice
        {
            Id = invoiceId.ToString("D"),
            Number = number,
            TenantId = request.TenantId,
            AccountId = request.AccountId,
            Status = InvoiceStatus.Open,
            Subtotal = MoneyExtensions.FromDecimal(subtotal, currency),
            Tax = MoneyExtensions.FromDecimal(tax, currency),
            Total = MoneyExtensions.FromDecimal(total, currency),
            CreatedAtUtc = new DateTimeOffset(now).ToUnixTimeSeconds(),
            UpdatedAtUtc = new DateTimeOffset(now).ToUnixTimeSeconds(),
            MetadataJson = request.MetadataJson ?? ""
        };
        proto.Items.AddRange(request.Items.Select(x => new InvoiceItem
        {
            Id = Guid.NewGuid().ToString("D"),
            Sku = x.Sku ?? "",
            Description = x.Description ?? "",
            UnitPrice = x.UnitPrice,
            Quantity = x.Quantity,
            Amount = MoneyExtensions.FromDecimal(x.UnitPrice.ToDecimal() * x.Quantity, currency)
        }));

        _log.LogInformation("Invoice {InvoiceId} created for tenant {TenantId} number {Number} in {Store}", invoiceId, tenantId, number, store);
        return new CreateInvoiceResponse { Invoice = proto };
    }

    public override async Task<GetInvoiceResponse> GetInvoice(GetInvoiceRequest request, ServerCallContext ctx)
    {
        if (!Guid.TryParse(request.Id, out var id))
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Invalid invoice id"));

        await using (var m = await _mssql.OpenAsync(ctx.CancellationToken))
        {
            var inv = await TryLoadInvoiceFrom(m, id, ctx.CancellationToken);
            if (inv is not null) return new GetInvoiceResponse { Invoice = inv };
        }
        await using (var p = await _psql.OpenAsync(ctx.CancellationToken))
        {
            var inv = await TryLoadInvoiceFrom(p, id, ctx.CancellationToken);
            if (inv is not null) return new GetInvoiceResponse { Invoice = inv };
        }

        throw new RpcException(new Status(StatusCode.NotFound, "Invoice not found"));
    }

    public override async Task<AddPaymentResponse> AddPayment(AddPaymentRequest request, ServerCallContext ctx)
    {
        if (!Guid.TryParse(request.InvoiceId, out var invoiceId))
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Invalid invoice id"));
        if (request.Amount is null)
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Amount is required"));
        if (string.IsNullOrWhiteSpace(request.IdemKey?.Value))
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Idempotency key is required"));

        var amount = decimal.Round(request.Amount.ToDecimal(), 2, MidpointRounding.ToEven);
        var currency = request.Amount.Currency ?? "USD";
        var now = DateTime.UtcNow;

        var store = await LocateInvoiceStore(invoiceId, ctx.CancellationToken);
        if (store is null)
            throw new RpcException(new Status(StatusCode.NotFound, "Invoice not found"));

        if (store == Store.Mssql)
        {
            await using var db = await _mssql.OpenAsync(ctx.CancellationToken);
            await using var tx = await db.BeginTransactionAsync(ctx.CancellationToken);
            try
            {
                var inv = await db.QuerySingleAsync(
                    new CommandDefinition(@"
                        SELECT id, status, total
                        FROM invoices
                        WHERE id = @id;",
                    new
                    {
                        id = invoiceId
                    }, tx,
                    cancellationToken: ctx.CancellationToken
                ));

                var status = ((string)inv.status).ToUpperInvariant();
                if (status is "VOID" or "PAID")
                    throw new RpcException(new Status(StatusCode.FailedPrecondition, $"Invoice status does not allow payments: {status}"));

                const string msMerge = @"
                    MERGE payments WITH (HOLDLOCK) AS target
                    USING (SELECT @invoice AS invoice_id, @key AS idem_key) AS src
                    ON (target.invoice_id = src.invoice_id AND target.idem_key = src.idem_key)
                    WHEN NOT MATCHED THEN
                        INSERT (id, invoice_id, amount, currency, status, method, external_id, metadata_json, idem_key, created_at)
                        VALUES (@id, @invoice, @amount, @currency, 'SUCCEEDED', @method, @external, @meta, @key, @now)
                    OUTPUT inserted.id;";

                var tentativeId = Guid.NewGuid();
                var paymentId = await db.ExecuteScalarAsync<Guid>(
                    new CommandDefinition(
                        msMerge,
                        new
                        {
                            id = tentativeId,
                            invoice = invoiceId,
                            amount,
                            currency,
                            method = request.Method ?? "unknown",
                            external = (object?)request.ExternalId ?? DBNull.Value,
                            meta = (object?)request.MetadataJson ?? DBNull.Value,
                            key = request.IdemKey!.Value,
                            now
                        },
                        tx,
                        cancellationToken: ctx.CancellationToken));

                var resp = await AfterPaymentUpdateAndReturnAsync(db, tx, ctx, invoiceId, amount, currency, now, paymentId, request);
                await tx.CommitAsync(ctx.CancellationToken);
                return resp;
            }
            catch
            {
                await tx.RollbackAsync();
                throw;
            }
        }
        else
        {
            await using var db = await _psql.OpenAsync(ctx.CancellationToken);
            await using var tx = await db.BeginTransactionAsync(ctx.CancellationToken);
            try
            {
                var inv = await db.QuerySingleAsync(
                    new CommandDefinition(@"
                        SELECT id, status, total
                        FROM invoices
                        WHERE id = @id;",
                        new { id = invoiceId }, tx, cancellationToken: ctx.CancellationToken));

                var status = ((string)inv.status).ToUpperInvariant();
                if (status is "VOID" or "PAID")
                    throw new RpcException(new Status(StatusCode.FailedPrecondition, $"Invoice status does not allow payments: {status}"));

                const string pgUpsert = @"
                    INSERT INTO payments (
                        id, invoice_id, amount, currency, status, method,
                        external_id, metadata_json, idem_key, created_at
                    ) VALUES (
                        @id, @invoice, @amount, @currency, 'SUCCEEDED', @method,
                        @external, @meta, @key, @now
                    )
                    ON CONFLICT (invoice_id, idem_key)
                    DO NOTHING
                    RETURNING id;";

                var tentativeId = Guid.NewGuid();
                var insertedId = await db.ExecuteScalarAsync<Guid?>(
                    new CommandDefinition(
                        pgUpsert,
                        new
                        {
                            id = tentativeId,
                            invoice = invoiceId,
                            amount,
                            currency,
                            method = request.Method ?? "unknown",
                            external = (object?)request.ExternalId ?? DBNull.Value,
                            meta = (object?)request.MetadataJson ?? DBNull.Value,
                            key = request.IdemKey!.Value,
                            now
                        },
                        tx,
                        cancellationToken: ctx.CancellationToken
                    ));

                Guid paymentId;
                if (insertedId is Guid g)
                {
                    paymentId = g;
                }
                else
                {
                    paymentId = await db.ExecuteScalarAsync<Guid>(
                        new CommandDefinition(@"
                            SELECT id
                            FROM payments
                            WHERE invoice_id = @invoice AND idem_key = @key;",
                        new
                        {
                            invoice = invoiceId,
                            key = request.IdemKey!.Value
                        }, tx,
                        cancellationToken: ctx.CancellationToken
                    ));
                }

                var resp = await AfterPaymentUpdateAndReturnAsync(db, tx, ctx, invoiceId, amount, currency, now, paymentId, request);
                await tx.CommitAsync(ctx.CancellationToken);
                return resp;
            }
            catch
            {
                await tx.RollbackAsync();
                throw;
            }
        }
    }

    private static async Task InsertInvoiceAsync(IDbConnection db, IDbTransaction tx, CancellationToken ct,
        Guid id, Guid tenant, Guid account, string number, decimal subtotal, decimal tax, decimal total, string? meta, DateTime now)
    {
        const string sql = @"
            INSERT INTO invoices (
                id, tenant_id, account_id,
                number, status, subtotal,
                tax, total, metadata_json,
                created_at, updated_at
            ) VALUES (
                @id, @tenant, @account,
                @number, @status, @subtotal,
                @tax, @total, @meta,
                @now, @now
            );";

        var cmd = new CommandDefinition(sql, new
        {
            id,
            tenant,
            account,
            number,
            status = "OPEN",
            subtotal,
            tax,
            total,
            meta = (object?)meta ?? DBNull.Value,
            now
        }, tx, cancellationToken: ct);

        await db.ExecuteAsync(cmd);
    }

    private static async Task InsertItemsAsync(IDbConnection db, IDbTransaction tx, CancellationToken ct,
        Guid invoiceId, IEnumerable<InvoiceItem> items, DateTime now)
    {
        const string sql = @"
            INSERT INTO invoice_items (
                id, invoice_id, sku,
                description, unit_price, quantity,
                amount, created_at
            ) VALUES (
                @id, @invoice_id, @sku,
                @desc, @unit_price, @qty,
                @amount, @now
            );";

        foreach (var it in items)
        {
            var lineAmount = decimal.Round(it.UnitPrice.ToDecimal() * it.Quantity, 2, MidpointRounding.ToEven);
            var cmd = new CommandDefinition(sql, new
            {
                id = Guid.NewGuid(),
                invoice_id = invoiceId,
                sku = (object?)it.Sku ?? DBNull.Value,
                desc = (object?)it.Description ?? DBNull.Value,
                unit_price = it.UnitPrice.ToDecimal(),
                qty = it.Quantity,
                amount = lineAmount,
                now
            }, tx, cancellationToken: ct);

            await db.ExecuteAsync(cmd);
        }
    }

    private async Task<Invoice?> TryLoadInvoiceFrom(IDbConnection db, Guid id, CancellationToken ct)
    {
        var row = await db.QuerySingleOrDefaultAsync(
            new CommandDefinition(@"
                SELECT 
                    id, tenant_id, account_id,
                    number, status, subtotal,
                    tax, total, metadata_json,
                    created_at, updated_at
                FROM invoices
                WHERE id = @id;",
                new
                {
                    id
                },
                cancellationToken: ct
            ));

        if (row is null) return null;

        var items = (await db.QueryAsync(
            new CommandDefinition(@"
                SELECT 
                    id, sku, description,
                    unit_price, quantity, amount
                FROM invoice_items
                WHERE invoice_id = @id
                ORDER BY created_at ASC;",
                new
                {
                    id
                },
                cancellationToken: ct
            ))).ToList();

        const string currency = "USD";

        var proto = new Invoice
        {
            Id = ((Guid)row.id).ToString("D"),
            Number = (string)row.number,
            TenantId = ((Guid)row.tenant_id).ToString("D"),
            AccountId = ((Guid)row.account_id).ToString("D"),
            Status = ((string)row.status).ToInvoiceStatus(),
            Subtotal = MoneyExtensions.FromDecimal((decimal)row.subtotal, currency),
            Tax = MoneyExtensions.FromDecimal((decimal)row.tax, currency),
            Total = MoneyExtensions.FromDecimal((decimal)row.total, currency),
            CreatedAtUtc = new DateTimeOffset(((DateTime)row.created_at), TimeSpan.Zero).ToUnixTimeSeconds(),
            UpdatedAtUtc = new DateTimeOffset(((DateTime)row.updated_at), TimeSpan.Zero).ToUnixTimeSeconds(),
            MetadataJson = row.metadata_json is string s ? s : ""
        };

        proto.Items.AddRange(items.Select(it => new InvoiceItem
        {
            Id = ((Guid)it.id).ToString("D"),
            Sku = it.sku is string ss ? ss : "",
            Description = it.description is string ds ? ds : "",
            UnitPrice = MoneyExtensions.FromDecimal((decimal)it.unit_price, currency),
            Quantity = (int)it.quantity,
            Amount = MoneyExtensions.FromDecimal((decimal)it.amount, currency)
        }));

        return proto;
    }

    private async Task<AddPaymentResponse> AfterPaymentUpdateAndReturnAsync(
        IDbConnection db,
        IDbTransaction tx,
        ServerCallContext ctx,
        Guid invoiceId,
        decimal amount,
        string currency,
        DateTime now,
        Guid paymentId,
        AddPaymentRequest request)
    {
        var paid = await db.ExecuteScalarAsync<decimal>(
            new CommandDefinition(@"
                SELECT COALESCE(SUM(amount), 0)
                FROM payments
                WHERE invoice_id = @id AND status = 'SUCCEEDED';",
                new
                {
                    id = invoiceId
                },
                tx,
                cancellationToken: ctx.CancellationToken
            ));

        var inv = await db.QuerySingleAsync(
            new CommandDefinition(@"
                SELECT total
                FROM invoices
                WHERE id = @id;",
                new
                {
                    id = invoiceId
                },
                tx,
                cancellationToken: ctx.CancellationToken
            ));

        var invTotal = (decimal)inv.total;
        var newStatus = paid >= invTotal ? "PAID" : (paid > 0 ? "PARTIALLY_PAID" : "OPEN");

        await db.ExecuteAsync(
            new CommandDefinition(@"
                UPDATE invoices
                SET status = @s, updated_at = @now
                WHERE id = @id;",
                new
                {
                    s = newStatus,
                    now,
                    id = invoiceId
                },
                tx,
                cancellationToken: ctx.CancellationToken
            ));

        var paymentProto = new Payment
        {
            Id = paymentId.ToString("D"),
            InvoiceId = invoiceId.ToString("D"),
            Amount = MoneyExtensions.FromDecimal(amount, currency),
            Status = "SUCCEEDED".ToPaymentStatus(),
            Method = request.Method ?? "unknown",
            ExternalId = request.ExternalId ?? "",
            MetadataJson = request.MetadataJson ?? "",
            CreatedAtUtc = new DateTimeOffset(now).ToUnixTimeSeconds()
        };

        var invoiceProto = await GetInvoice(new GetInvoiceRequest { Id = invoiceId.ToString("D") }, ctx);
        return new AddPaymentResponse { Payment = paymentProto, Invoice = invoiceProto.Invoice };
    }

    private async Task<Store?> LocateInvoiceStore(Guid invoiceId, CancellationToken ct)
    {
        await using (var m = await _mssql.OpenAsync(ct))
        {
            var exists = await m.ExecuteScalarAsync<int>(
                new CommandDefinition(@"
                    SELECT 1 
                    FROM invoices 
                    WHERE id = @id;",
                    new
                    {
                        id = invoiceId
                    },
                    cancellationToken: ct
                ));
            if (exists == 1) return Store.Mssql;
        }
        await using (var p = await _psql.OpenAsync(ct))
        {
            var exists = await p.ExecuteScalarAsync<int>(
                new CommandDefinition(@"
                    SELECT 1 
                    FROM invoices 
                    WHERE id = @id;",
                    new
                    {
                        id = invoiceId
                    },
                    cancellationToken: ct
                ));
            if (exists == 1) return Store.Psql;
        }
        return null;
    }
}
