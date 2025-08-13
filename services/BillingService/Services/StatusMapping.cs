using Billing.Grpc;

public static class StatusMapping
{
    public static InvoiceStatus ToInvoiceStatus(this string status) => status.ToUpperInvariant() switch
    {
        "DRAFT" => InvoiceStatus.Draft,
        "OPEN" => InvoiceStatus.Open,
        "PARTIALLY_PAID" => InvoiceStatus.PartiallyPaid,
        "PAID" => InvoiceStatus.Paid,
        "VOID" => InvoiceStatus.Void,
        _ => InvoiceStatus.Unspecified
    };

    public static PaymentStatus ToPaymentStatus(this string status) => status.ToUpperInvariant() switch
    {
        "PENDING" => PaymentStatus.Pending,
        "SUCCEEDED" => PaymentStatus.Succeeded,
        "FAILED" => PaymentStatus.Failed,
        "CANCELED" => PaymentStatus.Canceled,
        _ => PaymentStatus.Unspecified
    };
}
