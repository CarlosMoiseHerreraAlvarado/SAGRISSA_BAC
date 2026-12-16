using System.Data;
using System.Globalization;
using System.Net;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Sagrisa.Application.DTOs.Microsoft365;
using Sagrisa.Application.Interfaces.Services;
using Sagrisa.Infrastructure.Configuration;
using Sagrisa.Infrastructure.Persistence;

namespace Sagrisa.Infrastructure.Services;

public sealed record PedidoCorreoRow(
    decimal NumPedido,
    string CodCliente,
    string CodVendedor,
    DateTime? FechHoraInsert,
    decimal TotalPedido,
    string? EmailVendedor);

public sealed record CorreosBatchResult(int ProcessedCount, int SentCount, int SkippedCountryCount, int ErrorCount);

public sealed class CorreosPendientesProcessor(
    SagrisaDbContext db,
    IGraphEmailSender emailSender,
    IOptions<MicrosoftGraphSettings> options,
    ILogger<CorreosPendientesProcessor> logger,
    IOutlookEmailSender? outlookEmailSender = null,
    IOptions<Microsoft365Options>? m365Options = null)
{
    private readonly MicrosoftGraphSettings _settings = options.Value;
    private readonly Microsoft365Options? _m365 = m365Options?.Value;

    public string ResolveActiveSenderEmail() =>
        outlookEmailSender is not null && !string.IsNullOrWhiteSpace(_m365?.Outlook.SenderUserId)
            ? _m365.Outlook.SenderUserId.Trim()
            : (_settings.SenderEmail ?? string.Empty).Trim();

    public async Task<CorreosBatchResult> ProcessPendingBatchAsync(CancellationToken cancellationToken = default)
    {
        if (!db.Database.IsSqlServer())
            return new CorreosBatchResult(0, 0, 0, 0);

        var connection = db.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
            await connection.OpenAsync(cancellationToken);

        // Verificar que la tabla nativa exista sin alterar el esquema
        using (var checkCmd = connection.CreateCommand())
        {
            checkCmd.CommandText = "SELECT CASE WHEN OBJECT_ID('dbo.CorreosPendientes', 'U') IS NOT NULL THEN 1 ELSE 0 END";
            var exists = await checkCmd.ExecuteScalarAsync(cancellationToken);
            if (exists == null || Convert.ToInt32(exists) != 1)
                return new CorreosBatchResult(0, 0, 0, 0);
        }

        var canWriteBitacora = await CanInsertBitacoraAsync(connection, cancellationToken);
        var pendingItems = new List<(int Id, decimal NumPedido, string Pais, DateTime FechaRegistro)>();
        var batchSize = Math.Clamp(_settings.BatchSize, 1, 100);

        const string lockResource = "Sagrisa_CorreosPendientes_Worker";
        var lockResult = await AcquireSessionAppLockAsync(connection, lockResource, cancellationToken);
        if (lockResult < 0)
        {
            logger.LogInformation(
                "Omitiendo tick de CorreosPendientes: sp_getapplock retornó {LockResult} para recurso '{Resource}'.",
                lockResult,
                lockResource);
            return new CorreosBatchResult(0, 0, 0, 0);
        }

        try
        {
            using (var selectCmd = connection.CreateCommand())
            {
                selectCmd.CommandText = BuildPendingSelectQuery(_settings.MinimumPendingId, _settings.MinimumFechaRegistro);
                AddParam(selectCmd, "@BatchSize", batchSize);
                if (_settings.MinimumPendingId is > 0)
                {
                    AddParam(selectCmd, "@MinimumPendingId", _settings.MinimumPendingId.Value);
                }
                if (_settings.MinimumFechaRegistro.HasValue)
                {
                    AddParam(selectCmd, "@MinimumFechaRegistro", _settings.MinimumFechaRegistro.Value);
                }

                using var reader = await selectCmd.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    pendingItems.Add((
                        reader.GetInt32(0),
                        reader.GetDecimal(1),
                        reader.GetString(2).Trim(),
                        reader.GetDateTime(3)
                    ));
                }
            }

            if (pendingItems.Count == 0)
                return new CorreosBatchResult(0, 0, 0, 0);

            int processed = 0, sent = 0, skipped = 0, errors = 0;

            foreach (var item in pendingItems)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string? correoDestino = null;

                try
                {
                    if (!IsCountryEnabled(item.Pais))
                    {
                        await MarkProcessedAsync(connection, item.Id, cancellationToken);
                        processed++;
                        skipped++;
                        continue;
                    }

                    var currentOrders = await LoadOrderWithSellerEmailAsync(connection, item.NumPedido, item.Pais, cancellationToken);
                    var pendingOrders = await LoadPendingOrdersForGpAsync(connection, item.NumPedido, item.Pais, cancellationToken);

                    if (currentOrders.Count > 0)
                    {
                        if (!string.Equals(ResolveActiveSenderEmail(), "iabot@sagrisa.com", StringComparison.OrdinalIgnoreCase))
                            throw new InvalidOperationException("El remitente configurado para pedidos debe ser iabot@sagrisa.com.");

                        var subject = $"Pedido Móvil No: {item.NumPedido.ToString("0", CultureInfo.InvariantCulture)}";
                        var html = BuildPedidoEmailHtml(item.NumPedido, currentOrders, pendingOrders);

                        var recipients = currentOrders
                            .Select(x => x.EmailVendedor)
                            .Where(x => !string.IsNullOrWhiteSpace(x))
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .ToList();

                        if (recipients.Count == 0)
                        {
                            throw new InvalidOperationException($"El vendedor del pedido {item.NumPedido:0} ({item.Pais}) no tiene correo configurado en dbo.UsuariosMovil.");
                        }

                        correoDestino = string.Join("; ", recipients);

                        foreach (var recipient in recipients)
                        {
                            if (outlookEmailSender is not null)
                            {
                                await outlookEmailSender.SendAsync(
                                    new OutlookEmailRequest(
                                        Recipients: [recipient!],
                                        Subject: subject,
                                        Body: html,
                                        IsHtml: true,
                                        BccRecipients: _settings.BccRecipients ?? []),
                                    cancellationToken);
                            }
                            else
                            {
                                await emailSender.SendHtmlEmailAsync(
                                    recipient!,
                                    _settings.BccRecipients ?? [],
                                    subject,
                                    html,
                                    cancellationToken);
                            }
                        }

                        sent++;

                        if (canWriteBitacora)
                        {
                            await TryInsertBitacoraAsync(
                                connection,
                                item.NumPedido,
                                item.FechaRegistro,
                                processedAtUtcOrSqlNow: true,
                                errorMessage: null,
                                item.Pais,
                                correoDestino,
                                ResolveActiveSenderEmail(),
                                cancellationToken);
                        }
                    }

                    await MarkProcessedAsync(connection, item.Id, cancellationToken);
                    processed++;
                }
                catch (Exception ex)
                {
                    errors++;
                    logger.LogWarning(ex, "Error procesando CorreosPendientes Id={Id} NumPedido={NumPedido} Pais={Pais}", item.Id, item.NumPedido, item.Pais);
                    await RecordErrorAsync(connection, item.Id, ex.Message, cancellationToken);
                    if (canWriteBitacora)
                    {
                        await TryInsertBitacoraAsync(
                            connection,
                            item.NumPedido,
                            item.FechaRegistro,
                            processedAtUtcOrSqlNow: false,
                            errorMessage: ex.Message,
                            item.Pais,
                            correoDestino,
                            ResolveActiveSenderEmail(),
                            cancellationToken);
                    }
                }
            }

            return new CorreosBatchResult(processed, sent, skipped, errors);
        }
        finally
        {
            await ReleaseSessionAppLockAsync(connection, lockResource);
        }
    }

    private static async Task<int> AcquireSessionAppLockAsync(
        System.Data.Common.DbConnection connection,
        string resource,
        CancellationToken cancellationToken)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = @"
DECLARE @res int;
EXEC @res = sys.sp_getapplock
    @Resource = @Resource,
    @LockMode = N'Exclusive',
    @LockOwner = N'Session',
    @LockTimeout = 0;
SELECT @res;";
        AddParam(cmd, "@Resource", resource);
        var obj = await cmd.ExecuteScalarAsync(cancellationToken);
        return obj is null || obj == DBNull.Value ? -999 : Convert.ToInt32(obj);
    }

    private async Task ReleaseSessionAppLockAsync(
        System.Data.Common.DbConnection connection,
        string resource)
    {
        try
        {
            if (connection.State != ConnectionState.Open) return;
            using var cmd = connection.CreateCommand();
            cmd.CommandText = @"
EXEC sys.sp_releaseapplock
    @Resource = @Resource,
    @LockOwner = N'Session';";
            AddParam(cmd, "@Resource", resource);
            await cmd.ExecuteNonQueryAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "No se pudo liberar sp_releaseapplock para '{Resource}'.", resource);
        }
    }

    public bool IsCountryEnabled(string? pais)
    {
        if (string.IsNullOrWhiteSpace(pais)) return false;
        var normalized = NormalizeCountry(pais);
        // ponytail: la configuración solo puede reducir el alcance fijo a Guatemala y El Salvador.
        if (normalized is not ("GUATEMALA" or "EL SALVADOR")) return false;
        var enabled = _settings.EnabledCountries ?? ["GUATEMALA", "EL SALVADOR"];
        return enabled.Any(c => string.Equals(NormalizeCountry(c), normalized, StringComparison.OrdinalIgnoreCase));
    }

    public static string NormalizeCountry(string? pais)
    {
        var p = (pais ?? string.Empty).Trim().ToUpperInvariant();
        if (p is "GT" or "GUATEMALA") return "GUATEMALA";
        if (p is "SV" or "EL SALVADOR") return "EL SALVADOR";
        return p;
    }

    public static string BuildPedidoEmailHtml(
        decimal numPedido,
        IReadOnlyCollection<PedidoCorreoRow> nuevoPedidoRows,
        IReadOnlyCollection<PedidoCorreoRow> pendientesRows)
    {
        var pedidoStr = numPedido.ToString("0", CultureInfo.InvariantCulture);
        var sb = new StringBuilder();
        sb.Append($"<h3>Se ha generado un nuevo Pedido Móvil: {WebUtility.HtmlEncode(pedidoStr)}</h3>");
        sb.Append($"<h3>Pedidos pendientes de transferir a GP: {pendientesRows.Count}</h3>");

        AppendOrdersTable(sb, "Nuevo Pedido", nuevoPedidoRows);
        if (pendientesRows.Count > 0)
        {
            sb.Append("<br/>");
            AppendOrdersTable(sb, "Pedido Pendiente", pendientesRows);
        }

        return sb.ToString();
    }

    private static void AppendOrdersTable(StringBuilder sb, string firstColHeader, IReadOnlyCollection<PedidoCorreoRow> rows)
    {
        sb.Append("<table><tr style=\"background-color: #5D7B9D; font-weight: bold; color: white;\">");
        sb.Append($"<td>{WebUtility.HtmlEncode(firstColHeader)}</td>");
        sb.Append("<td>Codigo Cliente</td><td>Codigo Vendedor</td><td>Fecha Pedido</td><td>Total Pedido</td></tr>");

        int index = 0;
        foreach (var row in rows)
        {
            index++;
            var bg = index % 2 == 0 ? " style=\"background-color: #F7F6F3\"" : string.Empty;
            var fecha = row.FechHoraInsert.HasValue
                ? row.FechHoraInsert.Value.ToString("dd/MM/yyyy HH:mm:ss", CultureInfo.InvariantCulture)
                : string.Empty;
            var total = row.TotalPedido.ToString("N2", CultureInfo.InvariantCulture);

            sb.Append($"<tr{bg}>");
            sb.Append($"<td><center>{WebUtility.HtmlEncode(row.NumPedido.ToString("0", CultureInfo.InvariantCulture))}</center></td>");
            sb.Append($"<td><center>{WebUtility.HtmlEncode(row.CodCliente)}</center></td>");
            sb.Append($"<td><center>{WebUtility.HtmlEncode(row.CodVendedor)}</center></td>");
            sb.Append($"<td><center>{WebUtility.HtmlEncode(fecha)}</center></td>");
            sb.Append($"<td><center>{WebUtility.HtmlEncode(total)}</center></td>");
            sb.Append("</tr>");
        }

        sb.Append("</table>");
    }

    private static async Task<List<PedidoCorreoRow>> LoadOrderWithSellerEmailAsync(
        System.Data.Common.DbConnection connection,
        decimal numPedido,
        string pais,
        CancellationToken cancellationToken)
    {
        var result = new List<PedidoCorreoRow>();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = @"
SELECT pe.NumPedido,
       RTRIM(ISNULL(pe.CodCliente, '')) AS CodCliente,
       RTRIM(ISNULL(pe.CodVendedor, '')) AS CodVendedor,
       pe.FechHoraInsert,
       ISNULL(pe.TotalPedido, 0) AS TotalPedido,
       RTRIM(ISNULL(um.email, '')) AS EmailVendedor
FROM dbo.PedidoEncabezado pe
LEFT JOIN dbo.UsuariosMovil um ON RTRIM(um.CodVendedor) = RTRIM(pe.CodVendedor)
WHERE pe.NumPedido = @NumPedido
  AND RTRIM(ISNULL(pe.Pais, N'')) = @Pais;";
        AddParam(cmd, "@NumPedido", numPedido);
        AddParam(cmd, "@Pais", pais);

        using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(new PedidoCorreoRow(
                reader.GetDecimal(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetDateTime(3),
                reader.GetDecimal(4),
                reader.IsDBNull(5) ? null : reader.GetString(5)));
        }

        return result;
    }

    private static async Task<List<PedidoCorreoRow>> LoadPendingOrdersForGpAsync(
        System.Data.Common.DbConnection connection,
        decimal numPedido,
        string pais,
        CancellationToken cancellationToken)
    {
        var result = new List<PedidoCorreoRow>();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = @"
SELECT pe.NumPedido,
       RTRIM(ISNULL(pe.CodCliente, '')) AS CodCliente,
       RTRIM(ISNULL(pe.CodVendedor, '')) AS CodVendedor,
       pe.FechHoraInsert,
       ISNULL(pe.TotalPedido, 0) AS TotalPedido
FROM dbo.PedidoEncabezado pe
WHERE pe.NumPedido < @NumPedido
  AND RTRIM(ISNULL(pe.Pais, N'')) = @Pais
ORDER BY pe.NumPedido ASC;";
        AddParam(cmd, "@NumPedido", numPedido);
        AddParam(cmd, "@Pais", pais);

        using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(new PedidoCorreoRow(
                reader.GetDecimal(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetDateTime(3),
                reader.GetDecimal(4),
                null));
        }

        return result;
    }

    private static async Task MarkProcessedAsync(
        System.Data.Common.DbConnection connection,
        int id,
        CancellationToken cancellationToken)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = @"
UPDATE dbo.CorreosPendientes
SET Procesado = 1,
    FechaProcesado = GETDATE(),
    MensajeError = NULL
WHERE Id = @Id;";
        AddParam(cmd, "@Id", id);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task RecordErrorAsync(
        System.Data.Common.DbConnection connection,
        int id,
        string errorMessage,
        CancellationToken cancellationToken)
    {
        var safeMsg = string.IsNullOrWhiteSpace(errorMessage)
            ? "Error desconocido al enviar correo por Microsoft Graph."
            : errorMessage.Trim();
        if (safeMsg.Length > 500) safeMsg = safeMsg[..500];

        using var cmd = connection.CreateCommand();
        cmd.CommandText = @"
UPDATE dbo.CorreosPendientes
SET MensajeError = @Error
WHERE Id = @Id;";
        AddParam(cmd, "@Error", safeMsg);
        AddParam(cmd, "@Id", id);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<bool> CanInsertBitacoraAsync(
        System.Data.Common.DbConnection connection,
        CancellationToken cancellationToken)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = @"
SELECT CASE
    WHEN OBJECT_ID('dbo.BitacoraCorreosEnviados', 'U') IS NOT NULL
     AND HAS_PERMS_BY_NAME('dbo.BitacoraCorreosEnviados', 'OBJECT', 'INSERT') = 1
    THEN 1
    ELSE 0
END;";
        var result = await cmd.ExecuteScalarAsync(cancellationToken);
        return result is not null && result != DBNull.Value && Convert.ToInt32(result) == 1;
    }

    private async Task TryInsertBitacoraAsync(
        System.Data.Common.DbConnection connection,
        decimal numPedido,
        DateTime fechaRegistro,
        bool processedAtUtcOrSqlNow,
        string? errorMessage,
        string? pais,
        string? correoDestino,
        string? correoEnvia,
        CancellationToken cancellationToken)
    {
        try
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = @"
INSERT INTO dbo.BitacoraCorreosEnviados
    (NumPedido, FechaRegistro, FechaProcesado, MensajeError, Pais, CorreoDestino, CorreoEnvia)
VALUES
    (@NumPedido, @FechaRegistro, CASE WHEN @SetFechaProcesado = 1 THEN GETDATE() ELSE NULL END, @MensajeError, @Pais, @CorreoDestino, @CorreoEnvia);";
            AddParam(cmd, "@NumPedido", numPedido);
            AddParam(cmd, "@FechaRegistro", fechaRegistro);
            AddParam(cmd, "@SetFechaProcesado", processedAtUtcOrSqlNow ? 1 : 0);
            AddParam(cmd, "@MensajeError", TruncateNullable(errorMessage, 500));
            AddParam(cmd, "@Pais", TruncateNullable(pais, 50));
            AddParam(cmd, "@CorreoDestino", TruncateNullable(correoDestino, 500));
            AddParam(cmd, "@CorreoEnvia", TruncateNullable(correoEnvia, 500));
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "No se pudo registrar bitácora en dbo.BitacoraCorreosEnviados para NumPedido={NumPedido}.", numPedido);
        }
    }

    public static string BuildPendingSelectQuery(int? minimumPendingId, DateTime? minimumFechaRegistro)
    {
        var sb = new StringBuilder(@"
SELECT TOP (@BatchSize) Id, NumPedido, RTRIM(ISNULL(Pais, N'')) AS Pais, ISNULL(FechaRegistro, GETDATE()) AS FechaRegistro
FROM dbo.CorreosPendientes WITH (READPAST)
WHERE Procesado = 0");

        if (minimumPendingId is > 0)
        {
            sb.Append("\n  AND Id > @MinimumPendingId");
        }

        if (minimumFechaRegistro.HasValue)
        {
            sb.Append("\n  AND FechaRegistro >= @MinimumFechaRegistro");
        }

        sb.Append("\nORDER BY Id ASC;");
        return sb.ToString();
    }

    private static string? TruncateNullable(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength];
    }

    private static void AddParam(System.Data.Common.DbCommand cmd, string name, object? value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.Value = value ?? DBNull.Value;
        cmd.Parameters.Add(p);
    }
}
