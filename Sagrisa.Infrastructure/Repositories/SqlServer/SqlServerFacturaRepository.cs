using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Sagrisa.Application.DTOs.Facturas;
using Sagrisa.Application.Interfaces.Repositories;
using Sagrisa.Domain.Common;
using Sagrisa.Domain.Entities;
using Sagrisa.Domain.Enums;
using Sagrisa.Infrastructure.Persistence;

namespace Sagrisa.Infrastructure.Repositories.SqlServer;

public sealed class SqlServerFacturaRepository(
    SagrisaDbContext db,
    ILogger<SqlServerFacturaRepository>? logger = null) : IFacturaRepository
{
    public async Task<IReadOnlyCollection<Factura>> ObtenerTodosAsync(CancellationToken cancellationToken = default)
    {
        if (!db.Database.IsSqlServer())
            return await db.Facturas.AsNoTracking().OrderByDescending(x => x.FechaEmision).ToListAsync(cancellationToken);

        // En Movil virgen (0% DDL), consultamos facturas pendientes + historial reciente (12 meses) sin subconsultas O(N^2)
        var cutoff = DateTime.UtcNow.AddMonths(-12);
        return await QueryNativeFacturasAsync(
            codCliente: null,
            codClientesCsv: null,
            numFactura: null,
            histCutoff: cutoff,
            maxHistPerCountry: 2000,
            cancellationToken: cancellationToken);
    }

    public async Task<PagedResult<Factura>> ObtenerPaginadoAsync(int pageNumber, int pageSize, string? codCliente, CancellationToken cancellationToken = default)
    {
        var page = Math.Max(1, pageNumber);
        var size = Math.Clamp(pageSize, 1, 500);

        if (!db.Database.IsSqlServer())
        {
            var source = db.Facturas.AsNoTracking();
            if (!string.IsNullOrWhiteSpace(codCliente))
                source = source.Where(x => x.CodCliente == codCliente.Trim());

            var totalMem = await source.CountAsync(cancellationToken);
            var itemsMem = await source.OrderByDescending(x => x.FechaEmision)
                .Skip((page - 1) * size)
                .Take(size)
                .ToListAsync(cancellationToken);

            return new PagedResult<Factura> { Items = itemsMem, PageNumber = page, PageSize = size, TotalCount = totalMem };
        }

        var trimmedClient = string.IsNullOrWhiteSpace(codCliente) ? null : codCliente.Trim();
        var all = await QueryNativeFacturasAsync(
            codCliente: trimmedClient,
            codClientesCsv: null,
            numFactura: null,
            histCutoff: trimmedClient is null ? DateTime.UtcNow.AddMonths(-12) : null,
            maxHistPerCountry: trimmedClient is null ? Math.Max(page * size, 500) : null,
            cancellationToken: cancellationToken);

        var items = all.Skip((page - 1) * size).Take(size).ToList();
        return new PagedResult<Factura>
        {
            Items = items,
            PageNumber = page,
            PageSize = size,
            TotalCount = all.Count
        };
    }

    public async Task<PagedResult<Factura>> ObtenerPorClientesAsync(IReadOnlyCollection<string> codClientes, int pageNumber = 1, int pageSize = 500, CancellationToken cancellationToken = default)
    {
        var page = Math.Max(1, pageNumber);
        var size = Math.Clamp(pageSize, 1, 500);
        if (codClientes is null || codClientes.Count == 0)
        {
            return new PagedResult<Factura> { Items = [], PageNumber = page, PageSize = size, TotalCount = 0 };
        }

        var normalized = codClientes
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => c.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (normalized.Count == 0)
        {
            return new PagedResult<Factura> { Items = [], PageNumber = page, PageSize = size, TotalCount = 0 };
        }

        if (!db.Database.IsSqlServer())
        {
            var source = db.Facturas.AsNoTracking().Where(x => normalized.Contains(x.CodCliente));
            var totalMem = await source.CountAsync(cancellationToken);
            var itemsMem = await source.OrderByDescending(x => x.FechaEmision)
                .Skip((page - 1) * size)
                .Take(size)
                .ToListAsync(cancellationToken);

            return new PagedResult<Factura> { Items = itemsMem, PageNumber = page, PageSize = size, TotalCount = totalMem };
        }

        var csv = string.Join(",", normalized);
        var all = await QueryNativeFacturasAsync(
            codCliente: null,
            codClientesCsv: csv,
            numFactura: null,
            histCutoff: normalized.Count > 25 ? DateTime.UtcNow.AddMonths(-3) : null,
            maxHistPerCountry: normalized.Count > 25 ? Math.Clamp(page * size, 50, 250) : null,
            cancellationToken: cancellationToken);

        var items = all.Skip((page - 1) * size).Take(size).ToList();
        return new PagedResult<Factura>
        {
            Items = items,
            PageNumber = page,
            PageSize = size,
            TotalCount = all.Count
        };
    }

    public async Task<Factura?> ObtenerPorNumeroAsync(string numFactura, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(numFactura)) return null;
        var trimmed = numFactura.Trim();

        if (!db.Database.IsSqlServer())
            return await db.Facturas.AsNoTracking().FirstOrDefaultAsync(x => x.NumFactura == trimmed, cancellationToken);

        var list = await QueryNativeFacturasAsync(
            codCliente: null,
            codClientesCsv: null,
            numFactura: trimmed,
            histCutoff: null,
            maxHistPerCountry: null,
            cancellationToken: cancellationToken);

        return list.FirstOrDefault();
    }

    public async Task<Factura?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        if (!db.Database.IsSqlServer())
            return await db.Facturas.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

        var list = await QueryNativeFacturasAsync(
            codCliente: null,
            codClientesCsv: null,
            numFactura: null,
            histCutoff: DateTime.UtcNow.AddMonths(-24),
            maxHistPerCountry: 3000,
            cancellationToken: cancellationToken);

        return list.FirstOrDefault(x => x.Id == id);
    }

    public async Task<bool> AplicarPagoAsync(Guid facturaId, decimal monto, CancellationToken cancellationToken = default)
    {
        if (db.Database.IsSqlServer())
            return true;

        var strategy = db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            var factura = await db.Facturas.FirstOrDefaultAsync(x => x.Id == facturaId, cancellationToken);

            if (factura is null)
            {
                await transaction.RollbackAsync(cancellationToken);
                return false;
            }

            factura.Saldo = Math.Max(0, factura.Saldo - monto);
            factura.Status = factura.Saldo == 0 ? InvoiceStatus.Paid : InvoiceStatus.Partial;
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return true;
        });
    }

    public async Task<IReadOnlyCollection<FacturaItemDto>> ObtenerItemsPorFacturaAsync(string numFactura, CancellationToken cancellationToken = default)
    {
        var list = new List<FacturaItemDto>();
        if (!db.Database.IsSqlServer() || string.IsNullOrWhiteSpace(numFactura)) return list;

        var conn = db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync(cancellationToken);

        var docTrim = numFactura.Trim();
        var svDetail = await CanSelectAsync(conn, "dbo.SAGDetalleFacturasSV", cancellationToken) ? "dbo.SAGDetalleFacturasSV" : null;
        var gtDetail = await CanSelectAsync(conn, "dbo.SAGDetalleFacturasGT", cancellationToken) ? "dbo.SAGDetalleFacturasGT" : null;

        if (svDetail is not null || gtDetail is not null)
        {
            var parts = new List<string>(2);
            if (svDetail is not null) parts.Add($"SELECT Producto, Cantidad, PrecioU, TotalPrecio FROM {svDetail} WHERE RTRIM(LTRIM(Documento)) = @doc");
            if (gtDetail is not null) parts.Add($"SELECT Producto, Cantidad, PrecioU, TotalPrecio FROM {gtDetail} WHERE RTRIM(LTRIM(Documento)) = @doc");

            try
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = string.Join("\nUNION ALL\n", parts);
                AddParam(cmd, "@doc", docTrim);

                await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    var nom = reader.IsDBNull(0) ? string.Empty : reader.GetString(0).Trim();
                    var qty = reader.IsDBNull(1) ? 0m : Convert.ToDecimal(reader.GetValue(1), CultureInfo.InvariantCulture);
                    var price = reader.IsDBNull(2) ? 0m : Convert.ToDecimal(reader.GetValue(2), CultureInfo.InvariantCulture);
                    var total = reader.IsDBNull(3) ? 0m : Convert.ToDecimal(reader.GetValue(3), CultureInfo.InvariantCulture);
                    list.Add(new FacturaItemDto(nom, qty, price, total));
                }
            }
            catch (DbException ex)
            {
                logger?.LogWarning(ex, "No pudo consultarse el detalle de factura {NumFactura} en SAGDetalleFacturasSV/GT; se usará PedidoDetalleH.", docTrim);
            }
        }

        if (list.Count == 0)
        {
            var (pedidoInfo, pedidoItems) = await LoadLinkedOrderDetailsAsync(conn, docTrim, null, cancellationToken);
            if (pedidoItems.Count > 0)
                list.AddRange(pedidoItems);
            _ = pedidoInfo;
        }

        return list;
    }

    public async Task<FacturaEnriquecidaDto?> ObtenerDetalleEnriquecidoAsync(Factura factura, CancellationToken cancellationToken = default)
    {
        if (factura is null || !db.Database.IsSqlServer())
            return null;

        var conn = db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync(cancellationToken);

        var docTrim = factura.NumFactura.Trim();
        var cliTrim = factura.CodCliente.Trim();

        // 1. Datos crediticios y de último pago desde dbo.SAGSaldosCXCMovilSV
        var diasVencido = 0;
        var tCredito = string.Empty;
        var ultimoPago = 0m;
        var fechaUltimoPago = string.Empty;
        var promedioDiasPago = 0;
        if (await CanSelectAsync(conn, "dbo.SAGSaldosCXCMovilSV", cancellationToken))
        {
            try
            {
                await using var cmdCxc = conn.CreateCommand();
                cmdCxc.CommandText = @"
SELECT TOP 1
    ISNULL(DiasVencido, 0),
    RTRIM(LTRIM(ISNULL(TCredito, ''))),
    ISNULL(UltimoPago, 0),
    FUltimoPAgo,
    ISNULL(PDiasPago, 0)
FROM dbo.SAGSaldosCXCMovilSV
WHERE RTRIM(LTRIM(CodCliente)) = @cli
  AND RTRIM(LTRIM(FAC)) = @doc;";
                AddParam(cmdCxc, "@cli", cliTrim);
                AddParam(cmdCxc, "@doc", docTrim);

                await using var rCxc = await cmdCxc.ExecuteReaderAsync(cancellationToken);
                if (await rCxc.ReadAsync(cancellationToken))
                {
                    diasVencido = rCxc.IsDBNull(0) ? 0 : Convert.ToInt32(rCxc.GetValue(0), CultureInfo.InvariantCulture);
                    tCredito = rCxc.IsDBNull(1) ? string.Empty : rCxc.GetString(1).Trim();
                    ultimoPago = rCxc.IsDBNull(2) ? 0m : Convert.ToDecimal(rCxc.GetValue(2), CultureInfo.InvariantCulture);
                    fechaUltimoPago = rCxc.IsDBNull(3) ? string.Empty : Convert.ToDateTime(rCxc.GetValue(3), CultureInfo.InvariantCulture).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    promedioDiasPago = rCxc.IsDBNull(4) ? 0 : Convert.ToInt32(rCxc.GetValue(4), CultureInfo.InvariantCulture);
                }
            }
            catch (DbException ex)
            {
                logger?.LogWarning(ex, "Error al consultar metadata CXC para {Doc} / {Cli}.", docTrim, cliTrim);
            }
        }

        // 2. Pedido vinculado y líneas de detalle en Movil (PedidoEncabezadoH/PedidoDetalleH + fallback SAGDetalleFacturasSV/GT)
        var (pedidoInfo, pedidoItems) = await LoadLinkedOrderDetailsAsync(conn, docTrim, cliTrim, cancellationToken);
        var items = (await ObtenerItemsPorFacturaAsync(docTrim, cancellationToken)).ToList();
        if (items.Count == 0 && pedidoItems.Count > 0)
            items = pedidoItems;

        // 3. Dirección física / ciudad (DireccionSV/GT -> WS_DireccCliente -> ClientesSV/GT)
        var direccion = await ResolveCustomerAddressAsync(conn, cliTrim, pedidoInfo.IdDireccion, cancellationToken);

        // 4. Transacciones / abonos registrados sobre esta factura (CalenReportCobros + Historico)
        var pagos = await LoadInvoiceTransactionsAsync(conn, docTrim, cliTrim, cancellationToken);

        // 5. Metadata oficial DTE El Salvador (FAC_PObtenerEstatusDTE_PRUEBA, opcional y seguro)
        var dteInfo = await LoadDteInfoAsync(conn, docTrim, cliTrim, cancellationToken);

        var fechaContable = !string.IsNullOrWhiteSpace(pedidoInfo.FechaPedido)
            ? pedidoInfo.FechaPedido
            : factura.FechaEmision.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        var sumaLineas = decimal.Round(items.Sum(i => i.PrecioTotal), 2, MidpointRounding.AwayFromZero);
        var totalOriginal = factura.TotalFactura;
        if (dteInfo?.TaxSummary is { } tax && tax.AffectedSum + tax.Iva13 > totalOriginal)
            totalOriginal = decimal.Round(tax.AffectedSum + tax.Iva13, 2, MidpointRounding.AwayFromZero);
        else if (pedidoInfo.TotalPedido > totalOriginal && pagos.Count > 0)
            totalOriginal = decimal.Round(pedidoInfo.TotalPedido, 2, MidpointRounding.AwayFromZero);
        else if (sumaLineas > totalOriginal && pagos.Count > 0)
            totalOriginal = sumaLineas;

        return new FacturaEnriquecidaDto(
            NumPedido: pedidoInfo.NumPedido,
            FechaContable: fechaContable,
            Bodega: pedidoInfo.Bodega,
            ObservacionPedido: pedidoInfo.Observacion,
            DireccionEntrega: direccion,
            DiasVencido: diasVencido,
            TerminoCredito: tCredito,
            UltimoPago: decimal.Round(ultimoPago, 2, MidpointRounding.AwayFromZero),
            FechaUltimoPago: fechaUltimoPago,
            PromedioDiasPago: promedioDiasPago,
            TotalOriginal: totalOriginal,
            Items: items,
            Pagos: pagos,
            Dte: dteInfo);
    }

    private async Task<((string NumPedido, string FechaPedido, decimal TotalPedido, string IdDireccion, string Observacion, string Bodega) Info, List<FacturaItemDto> Items)> LoadLinkedOrderDetailsAsync(
        DbConnection conn,
        string numFactura,
        string? codCliente,
        CancellationToken cancellationToken)
    {
        var emptyInfo = (string.Empty, string.Empty, 0m, string.Empty, string.Empty, string.Empty);
        var items = new List<FacturaItemDto>();

        var sources = new List<(string Header, string Detail)>(2);
        if (await CanSelectAsync(conn, "dbo.PedidoEncabezadoH", cancellationToken) &&
            await CanSelectAsync(conn, "dbo.PedidoDetalleH", cancellationToken))
            sources.Add(("dbo.PedidoEncabezadoH", "dbo.PedidoDetalleH"));
        if (await CanSelectAsync(conn, "dbo.PedidoEncabezado", cancellationToken) &&
            await CanSelectAsync(conn, "dbo.PedidoDetalle", cancellationToken))
            sources.Add(("dbo.PedidoEncabezado", "dbo.PedidoDetalle"));

        foreach (var (headerTable, detailTable) in sources)
        {
            try
            {
                await using var cmd = conn.CreateCommand();
                var cliFilter = string.IsNullOrWhiteSpace(codCliente) ? string.Empty : " AND RTRIM(LTRIM(CodCliente)) = @cli";
                cmd.CommandText = $@"
SELECT TOP 1
    CONVERT(varchar(30), NumPedido),
    FechaPedido,
    ISNULL(TotalPedido, 0),
    RTRIM(LTRIM(ISNULL(IdDireccion, ''))),
    RTRIM(LTRIM(ISNULL(Observacion, '')))
FROM {headerTable}
WHERE (
    RTRIM(LTRIM(ISNULL(NumFacturas, ''))) = @doc
    OR RTRIM(LTRIM(ISNULL(NumFacturas, ''))) LIKE '%' + @doc + '%'
){cliFilter}
ORDER BY CASE WHEN RTRIM(LTRIM(ISNULL(NumFacturas, ''))) = @doc THEN 0 ELSE 1 END, FechaPedido DESC;";
                AddParam(cmd, "@doc", numFactura);
                if (!string.IsNullOrWhiteSpace(codCliente)) AddParam(cmd, "@cli", codCliente);

                string numPed = string.Empty, fechaPed = string.Empty, idDir = string.Empty, obs = string.Empty;
                decimal totalPed = 0m;
                await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken))
                {
                    if (await reader.ReadAsync(cancellationToken))
                    {
                        numPed = reader.IsDBNull(0) ? string.Empty : reader.GetString(0).Trim();
                        fechaPed = reader.IsDBNull(1) ? string.Empty : Convert.ToDateTime(reader.GetValue(1), CultureInfo.InvariantCulture).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                        totalPed = reader.IsDBNull(2) ? 0m : Convert.ToDecimal(reader.GetValue(2), CultureInfo.InvariantCulture);
                        idDir = reader.IsDBNull(3) ? string.Empty : reader.GetString(3).Trim();
                        obs = reader.IsDBNull(4) ? string.Empty : reader.GetString(4).Trim();
                    }
                }

                if (string.IsNullOrWhiteSpace(numPed)) continue;

                var bodega = string.Empty;
                await using var cmdDet = conn.CreateCommand();
                cmdDet.CommandText = $@"
SELECT
    RTRIM(LTRIM(ISNULL(NomProducto, ''))),
    ISNULL(Cantidad, 0),
    ISNULL(PrecioUnitario, 0),
    ISNULL(PrecioTotal, 0),
    RTRIM(LTRIM(ISNULL(Bodega, '')))
FROM {detailTable}
WHERE CONVERT(varchar(30), NumPedido) = @ped;";
                AddParam(cmdDet, "@ped", numPed);

                await using (var rDet = await cmdDet.ExecuteReaderAsync(cancellationToken))
                {
                    while (await rDet.ReadAsync(cancellationToken))
                    {
                        var nom = rDet.IsDBNull(0) ? string.Empty : rDet.GetString(0).Trim();
                        var qty = rDet.IsDBNull(1) ? 0m : Convert.ToDecimal(rDet.GetValue(1), CultureInfo.InvariantCulture);
                        var pu = rDet.IsDBNull(2) ? 0m : Convert.ToDecimal(rDet.GetValue(2), CultureInfo.InvariantCulture);
                        var pt = rDet.IsDBNull(3) ? 0m : Convert.ToDecimal(rDet.GetValue(3), CultureInfo.InvariantCulture);
                        var bod = rDet.IsDBNull(4) ? string.Empty : rDet.GetString(4).Trim();
                        if (string.IsNullOrWhiteSpace(bodega) && !string.IsNullOrWhiteSpace(bod))
                            bodega = bod;
                        if (!string.IsNullOrWhiteSpace(nom))
                            items.Add(new FacturaItemDto(nom, qty, pu, pt));
                    }
                }

                return ((numPed, fechaPed, totalPed, idDir, obs, bodega), items);
            }
            catch (DbException ex)
            {
                logger?.LogWarning(ex, "Error al consultar pedido vinculado en {HeaderTable} para {Doc}.", headerTable, numFactura);
            }
        }

        return (emptyInfo, items);
    }

    private async Task<string> ResolveCustomerAddressAsync(
        DbConnection conn,
        string codCliente,
        string idDireccion,
        CancellationToken cancellationToken)
    {
        var dirView = codCliente.StartsWith("GT", StringComparison.OrdinalIgnoreCase)
            ? "dbo.DireccionGT"
            : "dbo.DireccionSV";

        if (await CanSelectAsync(conn, dirView, cancellationToken))
        {
            try
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = $@"
SELECT TOP 1
    RTRIM(LTRIM(ISNULL(Dir1, ''))) AS Dir1,
    RTRIM(LTRIM(ISNULL(Dir2, ''))) AS Dir2,
    RTRIM(LTRIM(ISNULL(Dir3, ''))) AS Dir3
FROM {dirView}
WHERE RTRIM(LTRIM(CodCliente)) = @cli
ORDER BY CASE WHEN RTRIM(LTRIM(ISNULL(CodDireccion, ''))) = @dir THEN 0 ELSE 1 END;";
                AddParam(cmd, "@cli", codCliente);
                AddParam(cmd, "@dir", idDireccion ?? string.Empty);

                await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
                if (await r.ReadAsync(cancellationToken))
                {
                    var parts = new[] { r.GetString(0), r.GetString(1), r.GetString(2) }
                        .Where(s => !string.IsNullOrWhiteSpace(s))
                        .ToList();
                    if (parts.Count > 0)
                        return string.Join(", ", parts);
                }
            }
            catch (DbException)
            {
                // Vista cross-DB sin permiso en entorno local; fallback abajo
            }
        }

        if (await CanSelectAsync(conn, "dbo.WS_DireccCliente", cancellationToken))
        {
            try
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
SELECT TOP 1 RTRIM(LTRIM(ISNULL(NULLIF(DireccionTotal, ''), Direccion)))
FROM dbo.WS_DireccCliente
WHERE RTRIM(LTRIM(CodCliente)) = @cli
  AND ISNULL(deleted, 0) = 0
ORDER BY ISNULL(Principal, 0) DESC;";
                AddParam(cmd, "@cli", codCliente);
                var scalar = await cmd.ExecuteScalarAsync(cancellationToken);
                var dir = scalar?.ToString()?.Trim();
                if (!string.IsNullOrWhiteSpace(dir))
                    return dir;
            }
            catch (DbException) { /* fallback */ }
        }

        var clientView = codCliente.StartsWith("GT", StringComparison.OrdinalIgnoreCase)
            ? "dbo.ClientesGT"
            : "dbo.ClientesSV";
        if (await CanSelectAsync(conn, clientView, cancellationToken))
        {
            try
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = $"SELECT TOP 1 RTRIM(LTRIM(ISNULL(Ciudad, ''))) FROM {clientView} WHERE RTRIM(LTRIM(CodCliente)) = @cli;";
                AddParam(cmd, "@cli", codCliente);
                var city = (await cmd.ExecuteScalarAsync(cancellationToken))?.ToString()?.Trim();
                if (!string.IsNullOrWhiteSpace(city))
                    return !string.IsNullOrWhiteSpace(idDireccion) ? $"{city} ({idDireccion})" : city;
            }
            catch (DbException) { /* fallback */ }
        }

        return !string.IsNullOrWhiteSpace(idDireccion) ? idDireccion : string.Empty;
    }

    private async Task<List<FacturaPagoTransaccionDto>> LoadInvoiceTransactionsAsync(
        DbConnection conn,
        string numFactura,
        string codCliente,
        CancellationToken cancellationToken)
    {
        var byCorr = new Dictionary<string, FacturaPagoTransaccionDto>(StringComparer.OrdinalIgnoreCase);

        var sources = new List<(string Cobros, string Facturas, bool IsHistory)>(2);
        if (await CanSelectAsync(conn, "dbo.CalenReportCobrosHistorico", cancellationToken) &&
            await CanSelectAsync(conn, "dbo.CalenReportFacturasHistorico", cancellationToken))
            sources.Add(("dbo.CalenReportCobrosHistorico", "dbo.CalenReportFacturasHistorico", true));
        if (await CanSelectAsync(conn, "dbo.CalenReportCobros", cancellationToken) &&
            await CanSelectAsync(conn, "dbo.CalenReportFacturas", cancellationToken))
            sources.Add(("dbo.CalenReportCobros", "dbo.CalenReportFacturas", false));

        foreach (var (cobrosTbl, facturasTbl, isHistory) in sources)
        {
            try
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = $@"
SELECT
    RTRIM(LTRIM(c.Correlativo)) AS Correlativo,
    c.Fecha,
    ISNULL(f.MontoAbono, 0) AS MontoAbono,
    ISNULL(f.SaldoI, 0) AS SaldoI,
    ISNULL(f.SaldoFactura, 0) AS SaldoFactura,
    RTRIM(LTRIM(ISNULL(f.Tipo, 'Efectivo'))) AS Tipo,
    RTRIM(LTRIM(ISNULL(f.Banco, ''))) AS Banco,
    RTRIM(LTRIM(ISNULL(c.Estado, 'Pendiente'))) AS Estado
FROM {cobrosTbl} c
INNER JOIN {facturasTbl} f ON RTRIM(f.Correlativo) = RTRIM(c.Correlativo)
WHERE RTRIM(LTRIM(ISNULL(f.Factura, ''))) = @doc
  AND RTRIM(LTRIM(ISNULL(c.CodigoCliente, ''))) = @cli
  AND UPPER(LTRIM(RTRIM(ISNULL(c.Estado, 'PENDIENTE')))) NOT IN ('ANULADO', 'RECHAZADO')
ORDER BY c.Fecha DESC, c.Correlativo DESC;";
                AddParam(cmd, "@doc", numFactura);
                AddParam(cmd, "@cli", codCliente);

                await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
                while (await r.ReadAsync(cancellationToken))
                {
                    var corr = r.IsDBNull(0) ? string.Empty : r.GetString(0).Trim();
                    if (string.IsNullOrWhiteSpace(corr)) continue;
                    var fecha = r.IsDBNull(1) ? string.Empty : Convert.ToDateTime(r.GetValue(1), CultureInfo.InvariantCulture).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    var abono = r.IsDBNull(2) ? 0m : Convert.ToDecimal(r.GetValue(2), CultureInfo.InvariantCulture);
                    var saldoI = r.IsDBNull(3) ? 0m : Convert.ToDecimal(r.GetValue(3), CultureInfo.InvariantCulture);
                    var saldoF = r.IsDBNull(4) ? 0m : Convert.ToDecimal(r.GetValue(4), CultureInfo.InvariantCulture);
                    var tipo = r.IsDBNull(5) ? "Efectivo" : r.GetString(5).Trim();
                    var banco = r.IsDBNull(6) ? string.Empty : r.GetString(6).Trim();
                    var estadoRaw = r.IsDBNull(7) ? (isHistory ? "FINALIZADO" : "Pendiente") : r.GetString(7).Trim();

                    var key = $"{corr}|{tipo}|{abono:0.00}";
                    if (!byCorr.ContainsKey(key) || isHistory)
                    {
                        byCorr[key] = new FacturaPagoTransaccionDto(
                            corr,
                            fecha,
                            decimal.Round(abono, 2, MidpointRounding.AwayFromZero),
                            decimal.Round(saldoI, 2, MidpointRounding.AwayFromZero),
                            decimal.Round(saldoF, 2, MidpointRounding.AwayFromZero),
                            tipo,
                            banco,
                            estadoRaw);
                    }
                }
            }
            catch (DbException ex)
            {
                logger?.LogWarning(ex, "Error al consultar transacciones de factura {Doc} en {Tbl}.", numFactura, cobrosTbl);
            }
        }

        return byCorr.Values
            .OrderByDescending(p => p.Fecha)
            .ThenByDescending(p => p.Correlativo)
            .ToList();
    }

    private async Task<List<Factura>> QueryNativeFacturasAsync(
        string? codCliente,
        string? codClientesCsv,
        string? numFactura,
        DateTime? histCutoff,
        int? maxHistPerCountry,
        CancellationToken cancellationToken)
    {
        var conn = db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync(cancellationToken);

        var (includeSv, includeGt) = ResolveCountryScope(codCliente, codClientesCsv, numFactura);

        var hasCxcLocal = await CanSelectAsync(conn, "dbo.SAGSaldosCXCMovilSV", cancellationToken);
        var histSvTable = includeSv && await CanSelectAsync(conn, "dbo.SAGDetalleFacturasSV", cancellationToken) ? "dbo.SAGDetalleFacturasSV" : null;
        var histGtTable = includeGt && await CanSelectAsync(conn, "dbo.SAGDetalleFacturasGT", cancellationToken) ? "dbo.SAGDetalleFacturasGT" : null;

        if (!hasCxcLocal && histSvTable is null && histGtTable is null)
            return await db.Facturas.AsNoTracking().OrderByDescending(x => x.FechaEmision).ToListAsync(cancellationToken);

        var cxcWhere = BuildWhereClause("f.CodCliente", "f.FAC", codCliente, codClientesCsv, numFactura, null);
        if (includeSv && !includeGt)
            cxcWhere += " AND RTRIM(LTRIM(ISNULL(f.Pais, 'SV'))) = 'SV'";
        else if (!includeSv && includeGt)
            cxcWhere += " AND RTRIM(LTRIM(ISNULL(f.Pais, 'GT'))) = 'GT'";

        var histWhere = BuildWhereClause("h.CodCliente", "h.Documento", codCliente, codClientesCsv, numFactura, histCutoff);
        var topClause = maxHistPerCountry.HasValue ? $"TOP ({maxHistPerCountry.Value}) " : string.Empty;

        var histParts = new List<string>(2);
        if (histSvTable is not null)
            histParts.Add(BuildHistorySelectSql(histSvTable, 5, "hist_sv", topClause, histWhere, maxHistPerCountry));

        if (histGtTable is not null)
            histParts.Add(BuildHistorySelectSql(histGtTable, 6, "hist_gt", topClause, histWhere, maxHistPerCountry));

        var bestByNum = new Dictionary<string, (int Prio, Factura Item)>(StringComparer.OrdinalIgnoreCase);
        var now = DateTime.UtcNow;

        // 1. Fuente local primaria en Movil (dbo.SAGSaldosCXCMovilSV: cartera abierta SV y GT sin depender de BDs externas)
        if (hasCxcLocal)
        {
            try
            {
                await ExecuteFacturaUnionAsync(
                    conn,
                    [BuildSaldosCxcSelectSql(cxcWhere)],
                    bestByNum,
                    now,
                    codCliente,
                    codClientesCsv,
                    numFactura,
                    null,
                    commandTimeoutSeconds: 20,
                    cancellationToken);
            }
            catch (DbException ex)
            {
                logger?.LogWarning(ex, "Error al consultar dbo.SAGSaldosCXCMovilSV; se continuará con historial.");
            }
        }

        // 2. Historial ERP (dbo.SAGDetalleFacturasSV / dbo.SAGDetalleFacturasGT)
        if (histParts.Count > 0)
        {
            try
            {
                await ExecuteFacturaUnionAsync(
                    conn,
                    histParts,
                    bestByNum,
                    now,
                    codCliente,
                    codClientesCsv,
                    numFactura,
                    histCutoff,
                    commandTimeoutSeconds: hasCxcLocal ? 18 : 30,
                    cancellationToken);
            }
            catch (DbException ex)
            {
                logger?.LogWarning(ex, "Historial ERP de facturas no disponible o excedió el tiempo; se priorizan facturas activas.");
            }
        }

        return bestByNum.Values
            .Select(x => x.Item)
            .OrderByDescending(x => x.FechaEmision)
            .ToList();
    }

    private static (bool IncludeSv, bool IncludeGt) ResolveCountryScope(string? codCliente, string? codClientesCsv, string? numFactura)
    {
        if (!string.IsNullOrWhiteSpace(numFactura))
            return (true, true);

        if (!string.IsNullOrWhiteSpace(codCliente))
        {
            var c = codCliente.Trim();
            if (c.StartsWith("SV", StringComparison.OrdinalIgnoreCase)) return (true, false);
            if (c.StartsWith("GT", StringComparison.OrdinalIgnoreCase)) return (false, true);
            return (true, true);
        }

        if (!string.IsNullOrWhiteSpace(codClientesCsv))
        {
            var codes = codClientesCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (codes.Length > 0)
            {
                var allSv = codes.All(c => c.StartsWith("SV", StringComparison.OrdinalIgnoreCase));
                if (allSv) return (true, false);
                var allGt = codes.All(c => c.StartsWith("GT", StringComparison.OrdinalIgnoreCase));
                if (allGt) return (false, true);
            }
        }

        return (true, true);
    }

    private static async Task ExecuteFacturaUnionAsync(
        DbConnection conn,
        List<string> parts,
        Dictionary<string, (int Prio, Factura Item)> bestByNum,
        DateTime now,
        string? codCliente,
        string? codClientesCsv,
        string? numFactura,
        DateTime? histCutoff,
        int commandTimeoutSeconds,
        CancellationToken cancellationToken)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = commandTimeoutSeconds;
        cmd.CommandText = string.Join("\nUNION ALL\n", parts);
        if (!string.IsNullOrWhiteSpace(codCliente)) AddParam(cmd, "@cli", codCliente);
        if (!string.IsNullOrWhiteSpace(codClientesCsv)) AddParam(cmd, "@csv", codClientesCsv);
        if (!string.IsNullOrWhiteSpace(numFactura)) AddParam(cmd, "@num", numFactura);
        if (histCutoff.HasValue) AddParam(cmd, "@cutoff", histCutoff.Value);

        using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var prio = reader.GetInt32(0);
            var id = reader.GetGuid(1);
            var num = reader.IsDBNull(2) ? string.Empty : reader.GetString(2);
            var cli = reader.IsDBNull(3) ? string.Empty : reader.GetString(3);
            var emision = reader.IsDBNull(4) ? now : reader.GetDateTime(4);
            var vence = reader.IsDBNull(5) ? emision.AddDays(30) : reader.GetDateTime(5);
            var total = reader.IsDBNull(6) ? 0m : reader.GetDecimal(6);
            var saldo = reader.IsDBNull(7) ? 0m : reader.GetDecimal(7);
            var statusVal = reader.IsDBNull(8) ? (short)1 : reader.GetInt16(8);

            if (bestByNum.TryGetValue(num, out var existing) && existing.Prio <= prio)
                continue;

            bestByNum[num] = (prio, new Factura
            {
                Id = id,
                NumFactura = num,
                OrderId = null,
                CodCliente = cli,
                FechaEmision = emision,
                FechaVencimiento = vence,
                TotalFactura = total,
                Saldo = saldo,
                Status = (InvoiceStatus)statusVal,
                PdfUrl = null,
                CreatedAt = now
            });
        }
    }

    private static string BuildWhereClause(
        string clientCol,
        string docCol,
        string? codCliente,
        string? codClientesCsv,
        string? numFactura,
        DateTime? histCutoff)
    {
        var sb = new System.Text.StringBuilder();
        if (!string.IsNullOrWhiteSpace(codCliente))
            sb.Append($" AND RTRIM(LTRIM({clientCol})) = @cli");
        if (!string.IsNullOrWhiteSpace(codClientesCsv))
            sb.Append($" AND RTRIM(LTRIM({clientCol})) IN (SELECT value FROM STRING_SPLIT(@csv, ','))");
        if (!string.IsNullOrWhiteSpace(numFactura))
            sb.Append($" AND RTRIM(LTRIM({docCol})) = @num");
        if (histCutoff.HasValue)
            sb.Append(" AND h.FechaDoc >= @cutoff");
        return sb.ToString();
    }

    private static void AddParam(DbCommand cmd, string name, object value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.Value = value;
        cmd.Parameters.Add(p);
    }

    private static string BuildSaldosCxcSelectSql(string cxcWhere) => $@"
SELECT
    1 AS prio,
    CONVERT(uniqueidentifier, HASHBYTES('MD5', RTRIM(LTRIM(f.FAC)) + '_' + RTRIM(LTRIM(f.CodCliente)))) AS id,
    RTRIM(LTRIM(f.FAC))                                                      AS num_factura,
    RTRIM(LTRIM(f.CodCliente))                                               AS cod_cliente,
    CONVERT(datetime2(3), DATEADD(DAY, -30, f.FechaVence))                   AS fecha_emision,
    CONVERT(datetime2(3), f.FechaVence)                                      AS fecha_vencimiento,
    CONVERT(decimal(18,2), ISNULL(f.Saldo, 0))                               AS total_factura,
    CONVERT(decimal(18,2), ISNULL(f.Saldo, 0))                               AS saldo,
    CONVERT(smallint, CASE WHEN f.FechaVence < GETUTCDATE() THEN 6 ELSE 1 END) AS status
FROM dbo.SAGSaldosCXCMovilSV f
WHERE f.FAC IS NOT NULL AND RTRIM(LTRIM(f.FAC)) <> ''
  AND ISNULL(f.Saldo, 0) > 0{cxcWhere}";

    private static string BuildHistorySelectSql(
        string tableName,
        int prio,
        string alias,
        string topClause,
        string histWhere,
        int? maxHistPerCountry)
    {
        var body = $@"
    SELECT {topClause}
        {prio} AS prio,
        CONVERT(uniqueidentifier, HASHBYTES('MD5', RTRIM(LTRIM(h.Documento)) + '_' + RTRIM(LTRIM(h.CodCliente)))) AS id,
        RTRIM(LTRIM(h.Documento))                                                AS num_factura,
        RTRIM(LTRIM(h.CodCliente))                                               AS cod_cliente,
        CONVERT(datetime2(3), MIN(h.FechaDoc))                                   AS fecha_emision,
        CONVERT(datetime2(3), DATEADD(DAY, 30, MIN(h.FechaDoc)))                 AS fecha_vencimiento,
        CONVERT(decimal(18,2), SUM(ISNULL(h.TotalPrecio, 0)))                    AS total_factura,
        CONVERT(decimal(18,2), 0)                                                AS saldo,
        CONVERT(smallint, 4)                                                     AS status
    FROM {tableName} h
    WHERE h.Documento IS NOT NULL AND RTRIM(LTRIM(h.Documento)) <> ''
      AND h.CodCliente IS NOT NULL AND RTRIM(LTRIM(h.CodCliente)) <> ''{histWhere}
    GROUP BY RTRIM(LTRIM(h.Documento)), RTRIM(LTRIM(h.CodCliente))";

        return maxHistPerCountry.HasValue
            ? $"SELECT * FROM (\n{body}\n    ORDER BY MIN(h.FechaDoc) DESC\n) {alias}"
            : body;
    }

    private static Task<bool> CanSelectAsync(
        DbConnection conn,
        string objectName,
        CancellationToken cancellationToken)
        => SqlObjectMetadataCache.CanSelectAsync(conn, objectName, cancellationToken);

    private async Task<FacturaDteEnriquecidoDto?> LoadDteInfoAsync(
        DbConnection conn,
        string numFactura,
        string codCliente,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(numFactura) || codCliente.StartsWith("GT", StringComparison.OrdinalIgnoreCase))
            return null;

        try
        {
            await using var checkCmd = conn.CreateCommand();
            checkCmd.CommandText = "SELECT CASE WHEN OBJECT_ID(N'dbo.FAC_PObtenerEstatusDTE_PRUEBA', N'P') IS NOT NULL THEN 1 ELSE 0 END;";
            var exists = await checkCmd.ExecuteScalarAsync(cancellationToken);
            if (exists is null || exists == DBNull.Value || Convert.ToInt32(exists, CultureInfo.InvariantCulture) != 1)
                return null;

            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "EXEC dbo.FAC_PObtenerEstatusDTE_PRUEBA @FechaDesde = @FechaDesde, @FechaHasta = @FechaHasta, @TextoBusqueda = @TextoBusqueda, @Pagina = 1, @TamanoPagina = 5, @Pais = 'sv';";
            AddParam(cmd, "@FechaDesde", new DateTime(2020, 1, 1));
            AddParam(cmd, "@FechaHasta", DateTime.UtcNow.Date.AddDays(1));
            AddParam(cmd, "@TextoBusqueda", numFactura);

            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            string? docType = null, codeGen = null, seal = null, controlNum = null, fechaTxt = null, jsonSinFirmar = null, jsonResp = null;
            while (await reader.ReadAsync(cancellationToken))
            {
                var rowDoc = GetColString(reader, "NumeroDocumento");
                if (!string.Equals(rowDoc, numFactura, StringComparison.OrdinalIgnoreCase) && docType is not null)
                    continue;

                docType = GetColString(reader, "Tipo");
                codeGen = GetColString(reader, "CodigoGeneracion");
                seal = GetColString(reader, "Sello");
                controlNum = GetColString(reader, "DTE");
                fechaTxt = GetColString(reader, "Fecha");
                jsonSinFirmar = GetColString(reader, "JsonSinFirmar");
                jsonResp = GetColString(reader, "JsonRespuesta");

                if (string.Equals(rowDoc, numFactura, StringComparison.OrdinalIgnoreCase))
                    break;
            }

            if (string.IsNullOrWhiteSpace(codeGen) && string.IsNullOrWhiteSpace(controlNum) && string.IsNullOrWhiteSpace(jsonSinFirmar))
                return null;

            return ParseDtePayload(docType, codeGen, controlNum, seal, fechaTxt, jsonSinFirmar, jsonResp);
        }
        catch (DbException ex)
        {
            logger?.LogWarning(ex, "No pudo consultarse FAC_PObtenerEstatusDTE_PRUEBA para {NumFactura}; se continúa sin metadata DTE.", numFactura);
            return null;
        }
    }

    private static string? GetColString(DbDataReader reader, string columnName)
    {
        for (var i = 0; i < reader.FieldCount; i++)
        {
            if (string.Equals(reader.GetName(i), columnName, StringComparison.OrdinalIgnoreCase))
            {
                return reader.IsDBNull(i) ? null : Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture)?.Trim();
            }
        }
        return null;
    }

    private static FacturaDteEnriquecidoDto ParseDtePayload(
        string? docType,
        string? codeGen,
        string? controlNum,
        string? seal,
        string? fechaTxt,
        string? jsonSinFirmar,
        string? jsonResp)
    {
        string? transmissionDate = fechaTxt;
        if (!string.IsNullOrWhiteSpace(jsonResp))
        {
            try
            {
                using var respDoc = JsonDocument.Parse(jsonResp);
                var fh = GetJsonString(respDoc.RootElement, "fhProcesamiento");
                if (!string.IsNullOrWhiteSpace(fh))
                    transmissionDate = fh;
                if (string.IsNullOrWhiteSpace(seal))
                    seal = GetJsonString(respDoc.RootElement, "selloRecibido");
                if (string.IsNullOrWhiteSpace(codeGen))
                    codeGen = GetJsonString(respDoc.RootElement, "codigoGeneracion");
            }
            catch (JsonException) { }
        }

        string? billingModel = null, transmissionType = null;
        string? issuerName = null, issuerActivity = null, issuerAddress = null, issuerPhones = null, issuerNit = null, issuerNrc = null;
        string? custNit = null, custNrc = null, custGiro = null, custEmail = null, custPhone = null, custAddress = null;
        FacturaDteTaxSummaryDto? taxSummary = null;
        var items = new List<FacturaDteItemDto>();

        if (!string.IsNullOrWhiteSpace(jsonSinFirmar))
        {
            try
            {
                using var doc = JsonDocument.Parse(jsonSinFirmar);
                var root = doc.RootElement;

                if (root.TryGetProperty("identificacion", out var ident))
                {
                    if (string.IsNullOrWhiteSpace(codeGen)) codeGen = GetJsonString(ident, "codigoGeneracion");
                    if (string.IsNullOrWhiteSpace(controlNum)) controlNum = GetJsonString(ident, "numeroControl");
                    var modelo = GetJsonInt(ident, "tipoModelo");
                    billingModel = modelo == 2 ? "Diferido" : modelo == 1 ? "Previo" : null;
                    var oper = GetJsonInt(ident, "tipoOperacion");
                    transmissionType = oper == 2 ? "Contingencia" : oper == 1 ? "Normal" : null;
                }

                if (root.TryGetProperty("emisor", out var emisor))
                {
                    issuerName = GetJsonString(emisor, "nombre");
                    issuerActivity = GetJsonString(emisor, "descActividad");
                    issuerNit = GetJsonString(emisor, "nit");
                    issuerNrc = GetJsonString(emisor, "nrc");
                    var tel = GetJsonString(emisor, "telefono");
                    var mail = GetJsonString(emisor, "correo");
                    if (!string.IsNullOrWhiteSpace(tel) || !string.IsNullOrWhiteSpace(mail))
                        issuerPhones = string.Join(" · ", new[] { tel, mail }.Where(s => !string.IsNullOrWhiteSpace(s)));
                    if (emisor.TryGetProperty("direccion", out var ed))
                        issuerAddress = GetJsonString(ed, "complemento");
                }

                if (root.TryGetProperty("receptor", out var rec))
                {
                    custNit = GetJsonString(rec, "nit") ?? GetJsonString(rec, "numDocumento");
                    custNrc = GetJsonString(rec, "nrc");
                    custGiro = GetJsonString(rec, "descActividad");
                    custEmail = GetJsonString(rec, "correo");
                    custPhone = GetJsonString(rec, "telefono");
                    if (rec.TryGetProperty("direccion", out var rd))
                        custAddress = GetJsonString(rd, "complemento");
                }

                if (root.TryGetProperty("cuerpoDocumento", out var cuerpo) && cuerpo.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in cuerpo.EnumerateArray())
                    {
                        var desc = GetJsonString(el, "descripcion") ?? string.Empty;
                        if (string.IsNullOrWhiteSpace(desc)) continue;
                        items.Add(new FacturaDteItemDto(
                            Code: GetJsonString(el, "codigo"),
                            Name: desc,
                            Quantity: GetJsonDecimal(el, "cantidad"),
                            Price: GetJsonDecimal(el, "precioUni"),
                            NonSubject: GetJsonDecimal(el, "ventaNoSuj"),
                            Exempt: GetJsonDecimal(el, "ventaExenta")));
                    }
                }

                if (root.TryGetProperty("resumen", out var res))
                {
                    var affected = GetJsonDecimal(res, "totalGravada");
                    var iva = 0m;
                    if (res.TryGetProperty("tributos", out var tribs) && tribs.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var t in tribs.EnumerateArray())
                        {
                            var cod = GetJsonString(t, "codigo");
                            if (cod == "20" || iva == 0m)
                                iva += GetJsonDecimal(t, "valor");
                        }
                    }
                    if (iva == 0m)
                        iva = GetJsonDecimal(res, "totalIva");

                    taxSummary = new FacturaDteTaxSummaryDto(
                        AffectedSum: affected,
                        Iva13: iva,
                        IvaRetained: GetJsonDecimal(res, "ivaRete1"),
                        IvaPerceived: GetJsonDecimal(res, "ivaPerci1"),
                        ExemptSales: GetJsonDecimal(res, "totalExenta"),
                        NonSubjectSales: GetJsonDecimal(res, "totalNoSuj"),
                        Discount: GetJsonDecimal(res, "totalDescu"),
                        TotalInWords: GetJsonString(res, "totalLetras"));
                }
            }
            catch (JsonException) { }
        }

        return new FacturaDteEnriquecidoDto(
            DocumentTypeLabel: string.IsNullOrWhiteSpace(docType) ? null : docType,
            GenerationCode: string.IsNullOrWhiteSpace(codeGen) ? null : codeGen,
            ControlNumber: string.IsNullOrWhiteSpace(controlNum) ? null : controlNum,
            ReceptionSeal: string.IsNullOrWhiteSpace(seal) ? null : seal,
            TransmissionDate: string.IsNullOrWhiteSpace(transmissionDate) ? null : transmissionDate,
            BillingModel: billingModel,
            TransmissionType: transmissionType,
            IssuerName: issuerName,
            IssuerActivity: issuerActivity,
            IssuerAddress: issuerAddress,
            IssuerPhones: issuerPhones,
            IssuerNit: issuerNit,
            IssuerNrc: issuerNrc,
            CustomerNit: custNit,
            CustomerNrc: custNrc,
            CustomerGiro: custGiro,
            CustomerEmail: custEmail,
            CustomerPhone: custPhone,
            CustomerAddress: custAddress,
            TaxSummary: taxSummary,
            Items: items);
    }

    private static string? GetJsonString(JsonElement el, string prop)
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var val) && val.ValueKind == JsonValueKind.String
            ? val.GetString()?.Trim()
            : null;

    private static int? GetJsonInt(JsonElement el, string prop)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(prop, out var val)) return null;
        if (val.ValueKind == JsonValueKind.Number && val.TryGetInt32(out var n)) return n;
        if (val.ValueKind == JsonValueKind.String && int.TryParse(val.GetString(), out var s)) return s;
        return null;
    }

    private static decimal GetJsonDecimal(JsonElement el, string prop)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(prop, out var val)) return 0m;
        if (val.ValueKind == JsonValueKind.Number && val.TryGetDecimal(out var d)) return d;
        if (val.ValueKind == JsonValueKind.String && decimal.TryParse(val.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var s)) return s;
        return 0m;
    }
}
