using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Net.Mail;
using System.Text.Encodings.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Sagrisa.Application.DTOs.Microsoft365;
using Sagrisa.Application.Interfaces.Services;
using Sagrisa.Infrastructure.Configuration;
using Sagrisa.Infrastructure.Persistence;

namespace Sagrisa.Infrastructure.Services;

public sealed class CobroEmailNotifier(
    SagrisaDbContext db,
    IOptions<MicrosoftGraphSettings> graphSettings,
    IOptions<Microsoft365Options> microsoft365Options,
    ILogger<CobroEmailNotifier> logger,
    IGraphEmailSender? graphEmailSender = null,
    IOutlookEmailSender? outlookEmailSender = null) : ICobroEmailNotifier
{
    private const string SenderEmail = "iabot@sagrisa.com";
    private const string ClaimMarker = "ENVIO_EN_PROCESO";

    public async Task<CobroEmailDeliveryResult> SendPendingAsync(
        CobroEmailReceipt receipt,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(receipt);

        if (!TryGetNumPedido(receipt.Correlativo, out var numPedido))
        {
            logger.LogWarning("No se pudo procesar el correo del cobro {Correlativo}: NumPedido no es numeric(18,0).", receipt.Correlativo);
            return new(false, false, "El correlativo no es compatible con la bitácora de cobros.");
        }

        (bool Claimed, string? Recipient, string? Country) claim;
        try
        {
            claim = await TryClaimPendingAsync(numPedido, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "No se pudo reclamar la intención de correo del cobro {Correlativo}.", receipt.Correlativo);
            return new(false, false, $"No se pudo reclamar la intención pendiente: {ex}");
        }

        if (!claim.Claimed)
            return new(false, false, "No hay una intención pendiente para este cobro.");

        var sent = false;
        string? error = null;
        try
        {
            if (!MailAddress.TryCreate(claim.Recipient?.Trim(), out var recipient))
                throw new InvalidOperationException("El correo registrado del cliente y el alternativo están vacíos o no son válidos.");

            var activeSender = ResolveSenderEmail();
            if (!string.Equals(activeSender, SenderEmail, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("El remitente configurado para cobros debe ser iabot@sagrisa.com.");

            var approvedReceipt = receipt with { Recipient = recipient.Address, Country = claim.Country };
            var subject = $"Comprobante de cobro {receipt.Correlativo}";
            var htmlBody = BuildReceiptHtml(approvedReceipt);
            var m365 = microsoft365Options.Value;

            if (m365.Graph.Enabled && m365.Outlook.Enabled)
            {
                if (outlookEmailSender is null)
                    throw new InvalidOperationException("El remitente Outlook no está registrado.");

                await outlookEmailSender.SendAsync(
                    new OutlookEmailRequest([recipient.Address], subject, htmlBody, IsHtml: true),
                    cancellationToken);
            }
            else if (graphSettings.Value.Enabled && graphSettings.Value.HasCredentials)
            {
                if (graphEmailSender is null)
                    throw new InvalidOperationException("El remitente Microsoft Graph no está registrado.");

                await graphEmailSender.SendHtmlEmailAsync(
                    recipient.Address,
                    graphSettings.Value.BccRecipients,
                    subject,
                    htmlBody,
                    cancellationToken);
            }
            else
            {
                throw new InvalidOperationException("No hay un remitente Microsoft 365 habilitado para comprobantes de cobro.");
            }

            sent = true;
        }
        catch (Exception ex)
        {
            error = TruncateNullable(ex.Message, 500) ?? "Error desconocido al enviar el comprobante.";
            logger.LogWarning(ex, "No se pudo enviar el comprobante del cobro {Correlativo}; queda cerrado para revisión manual.", receipt.Correlativo);
        }

        var logRecorded = await TryCloseClaimAsync(numPedido, sent ? null : error, cancellationToken);
        if (!logRecorded)
            logger.LogError("El correo del cobro {Correlativo} terminó, pero no se pudo cerrar la intención reclamada.", receipt.Correlativo);

        return new CobroEmailDeliveryResult(
            sent,
            logRecorded,
            sent ? "Correo enviado y cerrado en la bitácora de cobros." : "Falló el envío; el resultado quedó cerrado para revisión manual.");
    }

    private async Task<(bool Claimed, string? Recipient, string? Country)> TryClaimPendingAsync(decimal numPedido, CancellationToken cancellationToken)
    {
        var connection = db.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
            await connection.OpenAsync(cancellationToken);

        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        await AcquireApplicationLockAsync(connection, transaction, numPedido, cancellationToken);

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = @"
UPDATE dbo.BitacoraCorreosEnviadosCobros
SET MensajeError = @ClaimMarker
OUTPUT inserted.CorreoDestino, inserted.Pais
WHERE NumPedido = @NumPedido
  AND FechaProcesado IS NULL
  AND MensajeError IS NULL
  AND UPPER(RTRIM(LTRIM(Pais))) IN (N'GT', N'GUATEMALA', N'SV', N'EL SALVADOR');";
        AddParameter(command, "@ClaimMarker", ClaimMarker, DbType.String, 500);
        AddNumPedidoParameter(command, numPedido);

        string? recipient = null;
        string? country = null;
        var claimed = false;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                if (!claimed && !reader.IsDBNull(0))
                    recipient = reader.GetString(0);
                if (!claimed && !reader.IsDBNull(1))
                    country = reader.GetString(1);
                claimed = true;
            }
        }

        await transaction.CommitAsync(cancellationToken);
        return (claimed, recipient, country);
    }

    private async Task<bool> TryCloseClaimAsync(decimal numPedido, string? error, CancellationToken cancellationToken)
    {
        try
        {
            var connection = db.Database.GetDbConnection();
            if (connection.State != ConnectionState.Open)
                await connection.OpenAsync(cancellationToken);

            await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
            await AcquireApplicationLockAsync(connection, transaction, numPedido, cancellationToken);

            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = @"
UPDATE dbo.BitacoraCorreosEnviadosCobros
SET FechaProcesado = GETDATE(), MensajeError = @MensajeError
WHERE NumPedido = @NumPedido
  AND FechaProcesado IS NULL
  AND MensajeError = @ClaimMarker;";
            AddParameter(command, "@MensajeError", TruncateNullable(error, 500), DbType.String, 500);
            AddParameter(command, "@ClaimMarker", ClaimMarker, DbType.String, 500);
            AddNumPedidoParameter(command, numPedido);

            var rows = await command.ExecuteNonQueryAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return rows > 0;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "No se pudo cerrar la intención de correo del cobro NumPedido={NumPedido}.", numPedido);
            return false;
        }
    }

    private string ResolveSenderEmail()
    {
        var m365 = microsoft365Options.Value;
        return m365.Graph.Enabled && m365.Outlook.Enabled
            ? m365.Outlook.SenderUserId.Trim()
            : graphSettings.Value.SenderEmail.Trim();
    }

    private static async Task AcquireApplicationLockAsync(
        DbConnection connection,
        DbTransaction transaction,
        decimal numPedido,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = @"
DECLARE @result int;
EXEC @result = sys.sp_getapplock
    @Resource = @Resource,
    @LockMode = 'Exclusive',
    @LockOwner = 'Transaction',
    @LockTimeout = 10000;
SELECT @result;";
        AddParameter(command, "@Resource", GetApplicationLockResource(numPedido), DbType.String, 255);
        var result = await command.ExecuteScalarAsync(cancellationToken);
        var returnCode = result is null || result == DBNull.Value
            ? -999
            : Convert.ToInt32(result, CultureInfo.InvariantCulture);
        if (returnCode < 0)
            throw new InvalidOperationException($"No se pudo bloquear el correo del cobro (sp_getapplock={returnCode}).");
    }

    private static string GetApplicationLockResource(decimal numPedido) =>
        $"sagrisa:cobro-email:{numPedido.ToString("0", CultureInfo.InvariantCulture)}";

    private static void AddNumPedidoParameter(DbCommand command, decimal numPedido)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = "@NumPedido";
        parameter.DbType = DbType.Decimal;
        parameter.Precision = 18;
        parameter.Scale = 0;
        parameter.Value = numPedido;
        command.Parameters.Add(parameter);
    }

    private static void AddParameter(DbCommand command, string name, object? value, DbType type, int? size = null)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.DbType = type;
        if (size.HasValue)
            parameter.Size = size.Value;
        parameter.Value = value ?? DBNull.Value;
        command.Parameters.Add(parameter);
    }

    private static bool TryGetNumPedido(string correlativo, out decimal numPedido)
    {
        numPedido = 0;
        var digits = correlativo.StartsWith("CI", StringComparison.OrdinalIgnoreCase)
            ? correlativo[2..]
            : correlativo;
        return digits.Length is >= 1 and <= 18
            && digits.All(char.IsAsciiDigit)
            && decimal.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out numPedido)
            && numPedido > 0
            && numPedido <= 999999999999999999m;
    }

    private static string BuildReceiptHtml(CobroEmailReceipt receipt)
    {
        var encoder = HtmlEncoder.Default;
        var invoices = string.Join(
            Environment.NewLine,
            receipt.Invoices.Select(invoice =>
                $"<tr><td>{encoder.Encode(invoice.InvoiceNumber)}</td><td style=\"text-align:right\">{invoice.Amount.ToString("N2", CultureInfo.InvariantCulture)}</td></tr>"));
        var country = string.IsNullOrWhiteSpace(receipt.Country)
            ? string.Empty
            : $"<p><strong>País:</strong> {encoder.Encode(receipt.Country)}</p>";

        return $"""
            <html>
            <body>
                <h2>Comprobante de cobro aplicado</h2>
                <p><strong>Correlativo:</strong> {encoder.Encode(receipt.Correlativo)}</p>
                <p><strong>Cliente:</strong> {encoder.Encode(receipt.CustomerName)}</p>
                <p><strong>Monto:</strong> {receipt.Amount.ToString("N2", CultureInfo.InvariantCulture)}</p>
                <p><strong>Monto en letras:</strong> {encoder.Encode(receipt.AmountInWords)}</p>
                <p><strong>Fecha:</strong> {encoder.Encode(receipt.RegisteredAt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture))}</p>
                {country}
                <table>
                    <thead><tr><th>Factura</th><th>Monto abonado</th></tr></thead>
                    <tbody>{invoices}</tbody>
                </table>
            </body>
            </html>
            """;
    }

    private static string? TruncateNullable(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var normalized = value.Trim();
        return normalized.Length > maxLength ? normalized[..maxLength] : normalized;
    }
}
