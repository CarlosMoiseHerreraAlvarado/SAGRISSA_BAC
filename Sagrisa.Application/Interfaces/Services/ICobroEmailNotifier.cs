namespace Sagrisa.Application.Interfaces.Services;

public sealed record CobroEmailReceiptLine(string InvoiceNumber, decimal Amount);

public sealed record CobroEmailReceipt(
    string Correlativo,
    string Recipient,
    string CustomerName,
    decimal Amount,
    string AmountInWords,
    IReadOnlyList<CobroEmailReceiptLine> Invoices,
    string? Country,
    DateTime RegisteredAt);

public sealed record CobroEmailDeliveryResult(bool Sent, bool LogRecorded, string Message);

public interface ICobroEmailNotifier
{
    Task<CobroEmailDeliveryResult> SendPendingAsync(
        CobroEmailReceipt receipt,
        CancellationToken cancellationToken = default);
}
