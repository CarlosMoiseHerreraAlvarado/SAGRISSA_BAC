using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Sagrisa.Application.Interfaces.Repositories;
using Sagrisa.Application.Interfaces.Services;
using Sagrisa.Domain.Common;
using Sagrisa.Domain.Entities;
using Sagrisa.Domain.Enums;
using Sagrisa.Infrastructure.Persistence;

namespace Sagrisa.Infrastructure.Repositories.SqlServer;

/// <summary>
/// Repositorio 100 % nativo sobre dbo.PedidoEncabezado, dbo.PedidoDetalle y dbo.Correlativo1
/// (0 % DDL en Movil). Idempotencia y metadatos GPS/dirección se persisten en IPwaMetadataStore (Azure Table Storage).
/// </summary>
public sealed class SqlServerPedidoRepository(
    SagrisaDbContext db,
    IPwaMetadataStore metadataStore,
    ILogger<SqlServerPedidoRepository>? logger = null) : IPedidoRepository
{
    private const string IdemCategory = "pedido";

    public async Task<IReadOnlyCollection<Pedido>> ObtenerTodosAsync(CancellationToken cancellationToken = default)
    {
        if (!db.Database.IsSqlServer())
            return await db.Pedidos.AsNoTracking().Include(x => x.Detalles).OrderByDescending(x => x.FechaPedido).ToListAsync(cancellationToken);

        var conn = await OpenConnectionAsync(cancellationToken);
        if (!await ObjectExistsAsync(conn, "dbo.PedidoEncabezado", cancellationToken))
            return [];

        var orders = await LoadOrdersAsync(conn, null, null, null, null, null, cancellationToken);
        await AttachDetallesAsync(conn, orders, cancellationToken);
        return orders;
    }

    public async Task<PagedResult<Pedido>> ObtenerPaginadoAsync(int pageNumber, int pageSize, string? codVendedor, string? codCliente, CancellationToken cancellationToken = default)
    {
        var sellers = string.IsNullOrWhiteSpace(codVendedor) ? null : new[] { codVendedor.Trim() };
        return (await ObtenerPaginadoAlcanceAsync(pageNumber, pageSize, sellers, codCliente, null, null, cancellationToken))!;
    }

    public async Task<PagedResult<Pedido>?> ObtenerPaginadoAlcanceAsync(
        int pageNumber,
        int pageSize,
        IReadOnlyCollection<string>? codVendedores,
        string? codCliente,
        string? query,
        IReadOnlyCollection<string>? matchedClientCodes,
        CancellationToken cancellationToken = default)
    {
        var page = Math.Max(1, pageNumber);
        var size = Math.Clamp(pageSize, 1, 500);
        var sellerList = codVendedores?
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (codVendedores is not null && (sellerList is null || sellerList.Count == 0))
            return new PagedResult<Pedido> { Items = [], PageNumber = page, PageSize = size, TotalCount = 0 };

        if (!db.Database.IsSqlServer())
        {
            var source = db.Pedidos.AsNoTracking();
            if (sellerList is { Count: > 0 })
                source = source.Where(x => sellerList.Contains(x.CodVendedor));
            if (!string.IsNullOrWhiteSpace(codCliente))
                source = source.Where(x => x.CodCliente == codCliente.Trim());
            if (!string.IsNullOrWhiteSpace(query))
            {
                var q = query.Trim();
                var clientMatch = matchedClientCodes?.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).ToList() ?? [];
                source = source.Where(x =>
                    x.NumPedido.Contains(q)
                    || x.CodCliente.Contains(q)
                    || x.CodVendedor.Contains(q)
                    || x.Estatus.Contains(q)
                    || clientMatch.Contains(x.CodCliente));
            }

            var totalMem = await source.CountAsync(cancellationToken);
            var itemsMem = await source.Include(x => x.Detalles).OrderByDescending(x => x.FechaPedido).Skip((page - 1) * size).Take(size).ToListAsync(cancellationToken);
            return new PagedResult<Pedido> { Items = itemsMem, PageNumber = page, PageSize = size, TotalCount = totalMem };
        }

        var conn = await OpenConnectionAsync(cancellationToken);
        var hasActive = await ObjectExistsAsync(conn, "dbo.PedidoEncabezado", cancellationToken);
        var hasHistory = await CanSelectAsync(conn, "dbo.PedidoEncabezadoH", cancellationToken);
        if (!hasActive && !hasHistory)
            return new PagedResult<Pedido> { Items = [], PageNumber = page, PageSize = size, TotalCount = 0 };

        var offset = (page - 1) * size;
        var (items, total) = await LoadCombinedPagedOrdersAsync(
            conn,
            hasActive,
            hasHistory,
            sellerList,
            codCliente,
            query,
            matchedClientCodes,
            offset,
            size,
            cancellationToken);

        await AttachDetallesAsync(conn, items, cancellationToken);

        return new PagedResult<Pedido>
        {
            Items = items,
            PageNumber = page,
            PageSize = size,
            TotalCount = total
        };
    }

    public async Task<Pedido?> ObtenerPorNumeroAsync(string numero, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(numero)) return null;
        var numTrim = numero.Trim();

        if (!db.Database.IsSqlServer())
            return await db.Pedidos.AsNoTracking().Include(x => x.Detalles).FirstOrDefaultAsync(x => x.NumPedido == numTrim, cancellationToken);

        var conn = await OpenConnectionAsync(cancellationToken);
        var hasActive = await ObjectExistsAsync(conn, "dbo.PedidoEncabezado", cancellationToken);
        var hasHistory = await CanSelectAsync(conn, "dbo.PedidoEncabezadoH", cancellationToken);
        if (!hasActive && !hasHistory)
            return null;

        List<Pedido> list = [];
        if (hasActive)
            list = await LoadOrdersAsync(conn, null, null, numTrim, 0, 1, cancellationToken);

        if (list.Count == 0 && hasHistory)
            list = await LoadHistoryOrderByNumeroAsync(conn, numTrim, cancellationToken);

        if (list.Count == 0) return null;

        await AttachDetallesAsync(conn, list, cancellationToken);
        await EnrichOrderMetadataAsync(list[0], cancellationToken);
        return list[0];
    }

    public async Task<Pedido?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        if (!db.Database.IsSqlServer())
            return await db.Pedidos.AsNoTracking().Include(x => x.Detalles).FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

        // 1. Revisar mapeo de idempotencia en Azure Table Storage (O(1))
        var numRef = await metadataStore.GetIdempotencyReferenceAsync(IdemCategory, id, cancellationToken);
        if (!string.IsNullOrWhiteSpace(numRef))
        {
            var found = await ObtenerPorNumeroAsync(numRef, cancellationToken);
            if (found is not null)
            {
                SyncOrderId(found, id);
                return found;
            }
        }

        // 2. Buscar coincidencia por Guid determinístico entre pedidos activos en PedidoEncabezado
        var all = await ObtenerTodosAsync(cancellationToken);
        var match = all.FirstOrDefault(x => x.Id == id);
        if (match is not null)
            await EnrichOrderMetadataAsync(match, cancellationToken);
        return match;
    }

    public async Task<Pedido> CrearAsync(Pedido pedido, CancellationToken cancellationToken = default)
    {
        if (pedido.Id == Guid.Empty) pedido.Id = Guid.NewGuid();
        foreach (var detalle in pedido.Detalles) detalle.OrderId = pedido.Id;

        if (!db.Database.IsSqlServer())
        {
            var existingInMem = await db.Pedidos.AsNoTracking().Include(x => x.Detalles).FirstOrDefaultAsync(x => x.Id == pedido.Id, cancellationToken);
            if (existingInMem is not null) return existingInMem;
            db.Pedidos.Add(pedido);
            await db.SaveChangesAsync(cancellationToken);
            return pedido;
        }

        // 1. Reserva atómica de idempotencia en IPwaMetadataStore (Azure Table Storage)
        var reserved = await metadataStore.TryReserveIdempotencyAsync(IdemCategory, pedido.Id, pedido.NumPedido, cancellationToken);
        if (!reserved)
        {
            var existingRef = await metadataStore.GetIdempotencyReferenceAsync(IdemCategory, pedido.Id, cancellationToken);
            if (!string.IsNullOrWhiteSpace(existingRef))
            {
                var existingOrder = await ObtenerPorNumeroAsync(existingRef, cancellationToken);
                if (existingOrder is not null)
                {
                    SyncOrderId(existingOrder, pedido.Id);
                    return existingOrder;
                }
            }
        }

        var strategy = db.Database.CreateExecutionStrategy();
        try
        {
            return await strategy.ExecuteAsync(async () =>
            {
                var conn = await OpenConnectionAsync(cancellationToken);
                await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
                var dbTx = transaction.GetDbTransaction();

                // Verificación de inventario directa sobre tablas/vistas nativas de existencias
                var stockTables = await ResolveStockTablesAsync(conn, dbTx, pedido.Pais, cancellationToken);
                if (stockTables.Count > 0)
                {
                    foreach (var detalle in pedido.Detalles)
                    {
                        var stock = await ReadNativeStockAsync(conn, dbTx, stockTables, detalle.CodProducto, cancellationToken);
                        if (stock.HasValue && detalle.Cantidad > stock.Value)
                        {
                            throw new InvalidOperationException($"Inventario insuficiente al confirmar el producto '{detalle.NomProducto}'. Disponible: {stock.Value}.");
                        }
                    }
                }

                await InsertNativeOrderAsync(conn, dbTx, pedido, cancellationToken);
                await transaction.CommitAsync(cancellationToken);

                await metadataStore.UpdateIdempotencyReferenceAsync(IdemCategory, pedido.Id, pedido.NumPedido, cancellationToken);
                await metadataStore.SaveOrderMetadataAsync(
                    new OrderMetadataRecord(pedido.NumPedido, pedido.Id, pedido.Latitud, pedido.Longitud, pedido.DireccionEntrega, DateTime.UtcNow),
                    cancellationToken);

                return pedido;
            });
        }
        catch
        {
            if (reserved)
                await metadataStore.ReleaseIdempotencyAsync(IdemCategory, pedido.Id, cancellationToken);
            throw;
        }
    }

    public async Task<string> ObtenerSiguienteCorrelativoAsync(string? pais = null, CancellationToken cancellationToken = default)
    {
        var paisParam = NormalizarPaisNativo(pais, null, null);

        if (!db.Database.IsSqlServer())
            return DateTime.UtcNow.ToString("yyMMddHHmmss");

        try
        {
            var conn = await OpenConnectionAsync(cancellationToken);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
DECLARE @next numeric(18,0) = NULL;
IF OBJECT_ID('dbo.Correlativo1', 'U') IS NOT NULL
   AND HAS_PERMS_BY_NAME('dbo.Correlativo1', 'OBJECT', 'SELECT') = 1
   AND HAS_PERMS_BY_NAME('dbo.Correlativo1', 'OBJECT', 'UPDATE') = 1
BEGIN
    UPDATE dbo.Correlativo1 WITH (UPDLOCK, HOLDLOCK)
    SET @next = TRY_CONVERT(numeric(18,0), NumSiguiente),
        NumSiguiente = TRY_CONVERT(numeric(18,0), NumSiguiente) + 1
    WHERE RTRIM(Pais) = @p AND RTRIM(IdCorrelativo) = 'PEDIDO';
END

IF @next IS NULL
BEGIN
    DECLARE @maxAct numeric(18,0) = 0;
    DECLARE @maxHist numeric(18,0) = 0;
    IF OBJECT_ID('dbo.PedidoEncabezado', 'U') IS NOT NULL AND HAS_PERMS_BY_NAME('dbo.PedidoEncabezado', 'OBJECT', 'SELECT') = 1
        SELECT @maxAct = ISNULL(MAX(NumPedido), 0) FROM dbo.PedidoEncabezado WITH (UPDLOCK, HOLDLOCK) WHERE RTRIM(Pais) = @p;
    IF OBJECT_ID('dbo.PedidoEncabezadoH', 'U') IS NOT NULL AND HAS_PERMS_BY_NAME('dbo.PedidoEncabezadoH', 'OBJECT', 'SELECT') = 1
        SELECT @maxHist = ISNULL(MAX(NumPedido), 0) FROM dbo.PedidoEncabezadoH WHERE RTRIM(Pais) = @p;
    DECLARE @maxAll numeric(18,0) = CASE WHEN @maxAct >= @maxHist THEN @maxAct ELSE @maxHist END;
    SET @next = (CASE WHEN @maxAll > 230075 THEN @maxAll ELSE 230075 END) + 1;
END
SELECT CONVERT(varchar(20), @next);";
            AddParam(cmd, "@p", paisParam);
            var result = await cmd.ExecuteScalarAsync(cancellationToken);
            if (result != null && result != DBNull.Value && !string.IsNullOrWhiteSpace(result.ToString()))
                return result.ToString()!.Trim();
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "No fue posible obtener correlativo en dbo.Correlativo1 para Pais={Pais}.", paisParam);
        }

        return DateTime.UtcNow.ToString("yyMMddHHmmss");
    }

    public Task<bool> ActualizarEstadoAsync(string numero, string estatus, string? numFactura, CancellationToken cancellationToken = default)
        => ActualizarEstadoAsync(numero, estatus, numFactura, null, cancellationToken);

    public async Task<bool> ActualizarEstadoAsync(string numero, string estatus, string? numFactura, string? pais, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(numero)) return false;
        var numTrim = numero.Trim();

        if (!db.Database.IsSqlServer())
        {
            var pedido = await db.Pedidos.FirstOrDefaultAsync(x => x.NumPedido == numTrim, cancellationToken);
            if (pedido is null) return false;
            pedido.Estatus = estatus;
            pedido.Status = MapOrderStatus(estatus);
            if (!string.IsNullOrWhiteSpace(numFactura)) pedido.NumFactura = numFactura.Trim();
            pedido.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }

        if (!decimal.TryParse(numTrim, NumberStyles.Number, CultureInfo.InvariantCulture, out var numNumeric))
        {
            logger?.LogWarning("ActualizarEstadoAsync recibió NumPedido no numérico: '{NumPedido}'.", numTrim);
            return false;
        }

        var conn = await OpenConnectionAsync(cancellationToken);
        if (!await ObjectExistsAsync(conn, "dbo.PedidoEncabezado", cancellationToken))
            return false;

        var nativeCode = MapToNativeEstatusCode(estatus);
        var hasPais = !string.IsNullOrWhiteSpace(pais);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = hasPais
            ? @"
UPDATE dbo.PedidoEncabezado
SET estatus = @Estatus,
    NumFactura = COALESCE(@NumFactura, NumFactura)
WHERE NumPedido = @NumPedido
  AND RTRIM(Pais) = @Pais;"
            : @"
UPDATE dbo.PedidoEncabezado
SET estatus = @Estatus,
    NumFactura = COALESCE(@NumFactura, NumFactura)
WHERE NumPedido = @NumPedido;";
        AddParam(cmd, "@Estatus", nativeCode);
        AddParam(cmd, "@NumFactura", string.IsNullOrWhiteSpace(numFactura) ? DBNull.Value : Trunc(numFactura, 20));
        AddParam(cmd, "@NumPedido", numNumeric);
        if (hasPais)
            AddParam(cmd, "@Pais", NormalizarPaisNativo(pais, null, null));

        var rows = await cmd.ExecuteNonQueryAsync(cancellationToken);
        return rows > 0;
    }

    private async Task InsertNativeOrderAsync(
        System.Data.Common.DbConnection conn,
        System.Data.Common.DbTransaction dbTx,
        Pedido pedido,
        CancellationToken cancellationToken)
    {
        var paisNativo = NormalizarPaisNativo(pedido.Pais, pedido.CodCliente, pedido.CodVendedor);
        var numPedidoStr = (pedido.NumPedido ?? string.Empty).Trim();
        if (!decimal.TryParse(numPedidoStr, NumberStyles.Number, CultureInfo.InvariantCulture, out var numPedidoNumeric) || numPedidoNumeric <= 0m)
        {
            logger?.LogWarning(
                "No se insertó el pedido Id={PedidoId} en dbo.PedidoEncabezado porque NumPedido='{NumPedido}' no es numérico válido.",
                pedido.Id,
                numPedidoStr);
            throw new InvalidOperationException($"Número de pedido inválido para SQL Server nativo: '{numPedidoStr}'.");
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = dbTx;
            cmd.CommandText = @"
IF NOT EXISTS (SELECT 1 FROM dbo.PedidoEncabezado WHERE NumPedido = @NumPedido AND RTRIM(Pais) = @Pais)
BEGIN
    INSERT INTO dbo.PedidoEncabezado (
        NumPedido, CodCliente, CodVendedor, Tpago,
        FechaPedido, FechaEntrega, PlazoEntregaPedido, Observacion,
        TotalPedido, Pais, IdDireccion, EstCorr,
        FechHoraInsert, Origen, estatus
    )
    VALUES (
        @NumPedido, @CodCliente, @CodVendedor, @Tpago,
        @FechaPedido, @FechaEntrega, @PlazoEntregaPedido, @Observacion,
        @TotalPedido, @Pais, @IdDireccion, @EstCorr,
        @FechHoraInsert, @Origen, @Estatus
    );
END";
            AddParam(cmd, "@NumPedido", numPedidoNumeric);
            AddParam(cmd, "@CodCliente", Trunc(pedido.CodCliente, 10));
            AddParam(cmd, "@CodVendedor", Trunc(pedido.CodVendedor, 15));
            AddParam(cmd, "@Tpago", Trunc(pedido.Tpago, 30));
            AddParam(cmd, "@FechaPedido", pedido.FechaPedido);
            AddParam(cmd, "@FechaEntrega", pedido.FechaEntrega ?? pedido.FechaPedido.AddDays(2));
            AddParam(cmd, "@PlazoEntregaPedido", pedido.PlazoEntregaPedido > 0 ? pedido.PlazoEntregaPedido : 2);
            AddParam(cmd, "@Observacion", Trunc(pedido.Observacion, 250));
            AddParam(cmd, "@TotalPedido", pedido.TotalPedido);
            AddParam(cmd, "@Pais", paisNativo);
            AddParam(cmd, "@IdDireccion", Trunc(string.IsNullOrWhiteSpace(pedido.DireccionEntrega) ? "PRINCIPAL" : pedido.DireccionEntrega, 30));
            AddParam(cmd, "@EstCorr", int.TryParse(pedido.EstCorr, out var ec) ? ec : (object)DBNull.Value);
            AddParam(cmd, "@FechHoraInsert", pedido.FechHoraInsert);
            AddParam(cmd, "@Origen", Trunc(string.IsNullOrWhiteSpace(pedido.Origen) ? "PWA" : pedido.Origen, 3));
            AddParam(cmd, "@Estatus", MapToNativeEstatusCode(pedido.Estatus));
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }

        if (pedido.Detalles.Count == 0) return;

        foreach (var d in pedido.Detalles)
        {
            using var detCmd = conn.CreateCommand();
            detCmd.Transaction = dbTx;
            detCmd.CommandText = @"
INSERT INTO dbo.PedidoDetalle (
    NumPedido, CodCliente, CodProducto, NomProducto,
    Presentacion, Cantidad, PrecioUnitario, PrecioTotal,
    CodVendedor, Bodega, Origen
)
VALUES (
    @NumPedidoStr, @CodCliente, @CodProducto, @NomProducto,
    @Presentacion, @Cantidad, @PrecioUnitario, @PrecioTotal,
    @CodVendedor, @Bodega, @Origen
);";
            AddParam(detCmd, "@NumPedidoStr", Trunc(numPedidoStr, 10));
            AddParam(detCmd, "@CodCliente", Trunc(d.CodCliente, 10));
            AddParam(detCmd, "@CodProducto", Trunc(d.CodProducto, 30));
            AddParam(detCmd, "@NomProducto", Trunc(d.NomProducto, 60));
            AddParam(detCmd, "@Presentacion", Trunc(d.Presentacion, 30));
            AddParam(detCmd, "@Cantidad", d.Cantidad);
            AddParam(detCmd, "@PrecioUnitario", d.PrecioUnitario);
            AddParam(detCmd, "@PrecioTotal", d.PrecioTotal);
            AddParam(detCmd, "@CodVendedor", Trunc(d.CodVendedor, 15));
            AddParam(detCmd, "@Bodega", Trunc(d.Bodega, 30));
            AddParam(detCmd, "@Origen", Trunc(string.IsNullOrWhiteSpace(d.Origen) ? "PWA" : d.Origen, 3));
            await detCmd.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static async Task<(List<Pedido> Items, int TotalCount)> LoadCombinedPagedOrdersAsync(
        System.Data.Common.DbConnection conn,
        bool hasActive,
        bool hasHistory,
        IReadOnlyCollection<string>? sellerList,
        string? codCliente,
        string? query,
        IReadOnlyCollection<string>? matchedClientCodes,
        int offset,
        int take,
        CancellationToken cancellationToken)
    {
        using var cmd = conn.CreateCommand();
        var (activeWhere, historyWhere) = BuildScopeFilterClauses(
            cmd,
            hasActive,
            sellerList,
            codCliente,
            query,
            matchedClientCodes);

        var topLimit = Math.Clamp(offset + take, 1, 10000);
        AddParam(cmd, "@TopLimit", topLimit);
        AddParam(cmd, "@Offset", offset);
        AddParam(cmd, "@Take", take);

        var combinedSql = BuildCombinedUnionSql(hasActive, hasHistory, activeWhere, historyWhere, topLimit);
        cmd.CommandText = $@"
WITH Combined AS (
{combinedSql}
)
SELECT *
FROM Combined
ORDER BY FechaPedido DESC, NumPedido DESC
OFFSET @Offset ROWS FETCH NEXT @Take ROWS ONLY;";

        var list = new List<Pedido>();
        using (var reader = await cmd.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                list.Add(ReadOrderHeader(reader));
            }
        }

        var totalCount = (offset == 0 && list.Count < take)
            ? list.Count
            : await CountCombinedOrdersAsync(conn, hasActive, hasHistory, sellerList, codCliente, query, matchedClientCodes, cancellationToken);

        return (list, totalCount);
    }

    private static async Task<int> CountCombinedOrdersAsync(
        System.Data.Common.DbConnection conn,
        bool hasActive,
        bool hasHistory,
        IReadOnlyCollection<string>? sellerList,
        string? codCliente,
        string? query,
        IReadOnlyCollection<string>? matchedClientCodes,
        CancellationToken cancellationToken)
    {
        using var cmd = conn.CreateCommand();
        var (activeWhere, historyWhere) = BuildScopeFilterClauses(
            cmd,
            hasActive,
            sellerList,
            codCliente,
            query,
            matchedClientCodes);

        var countQueries = new List<string>(2);
        if (hasActive)
            countQueries.Add($"SELECT COUNT_BIG(*) FROM dbo.PedidoEncabezado a{activeWhere}");
        if (hasHistory)
            countQueries.Add($"SELECT COUNT_BIG(*) FROM dbo.PedidoEncabezadoH h{historyWhere}");

        cmd.CommandText = $"SELECT {string.Join(" + ", countQueries.Select(q => $"({q})"))};";
        var obj = await cmd.ExecuteScalarAsync(cancellationToken);
        return obj is null || obj == DBNull.Value ? 0 : Convert.ToInt32(obj);
    }

    private static async Task<List<Pedido>> LoadHistoryOrderByNumeroAsync(
        System.Data.Common.DbConnection conn,
        string numPedido,
        CancellationToken cancellationToken)
    {
        if (!decimal.TryParse(numPedido.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out var numDec))
            return [];

        using var cmd = conn.CreateCommand();
        AddParam(cmd, "@NumPedido", numDec);
        cmd.CommandText = BuildHistorySelectSql(" WHERE h.NumPedido = @NumPedido", topOne: true);

        var list = new List<Pedido>(1);
        using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            list.Add(ReadOrderHeader(reader));

        return list;
    }

    private static string BuildCombinedUnionSql(bool hasActive, bool hasHistory, string activeWhere, string historyWhere, int? topLimit = null)
    {
        var branches = new List<string>(2);
        if (hasActive)
            branches.Add(BuildActiveSelectSql(activeWhere, topLimit));
        if (hasHistory)
            branches.Add(BuildHistorySelectSql(historyWhere, topOne: false, topLimit: topLimit));
        return string.Join("\nUNION ALL\n", branches);
    }

    private static string BuildActiveSelectSql(string whereClause, int? topLimit = null)
    {
        var topSql = topLimit.HasValue ? "TOP (@TopLimit) " : string.Empty;
        var orderSql = topLimit.HasValue ? "\nORDER BY ISNULL(a.FechaPedido, ISNULL(a.FechHoraInsert, GETDATE())) DESC, a.NumPedido DESC" : string.Empty;
        return $@"
SELECT {topSql}
    a.NumPedido,
    RTRIM(ISNULL(a.CodCliente, '')) AS CodCliente,
    RTRIM(ISNULL(a.CodVendedor, '')) AS CodVendedor,
    RTRIM(ISNULL(a.Tpago, 'Contado')) AS Tpago,
    ISNULL(a.FechaPedido, ISNULL(a.FechHoraInsert, GETDATE())) AS FechaPedido,
    a.FechaEntrega,
    ISNULL(a.PlazoEntregaPedido, 2) AS PlazoEntregaPedido,
    RTRIM(ISNULL(a.Observacion, '')) AS Observacion,
    ISNULL(a.TotalPedido, 0) AS TotalPedido,
    RTRIM(ISNULL(a.Pais, 'EL SALVADOR')) AS Pais,
    RTRIM(ISNULL(a.IdDireccion, '')) AS IdDireccion,
    ISNULL(a.FechHoraInsert, ISNULL(a.FechaPedido, GETDATE())) AS FechHoraInsert,
    RTRIM(ISNULL(a.Origen, 'MOV')) AS Origen,
    RTRIM(ISNULL(a.estatus, 'Ap')) AS estatus,
    RTRIM(ISNULL(a.NumFactura, '')) AS NumFactura
FROM dbo.PedidoEncabezado a{whereClause}{orderSql}";
    }

    private static string BuildHistorySelectSql(string whereClause, bool topOne, int? topLimit = null)
    {
        var topSql = topOne ? "TOP (1) " : (topLimit.HasValue ? "TOP (@TopLimit) " : string.Empty);
        var orderSql = topOne
            ? "\nORDER BY ISNULL(h.FechaPedido, h.FechHoraInsert) DESC, h.NumPedido DESC;"
            : (topLimit.HasValue ? "\nORDER BY ISNULL(h.FechaPedido, ISNULL(h.FechHoraInsert, GETDATE())) DESC, h.NumPedido DESC" : string.Empty);
        return $@"
SELECT {topSql}
    h.NumPedido,
    RTRIM(ISNULL(h.CodCliente, '')) AS CodCliente,
    RTRIM(ISNULL(h.CodVendedor, '')) AS CodVendedor,
    RTRIM(ISNULL(h.Tpago, 'Contado')) AS Tpago,
    ISNULL(h.FechaPedido, ISNULL(h.FechHoraInsert, GETDATE())) AS FechaPedido,
    h.FechaEntrega,
    ISNULL(h.PlazoEntregaPedido, 2) AS PlazoEntregaPedido,
    RTRIM(ISNULL(h.Observacion, '')) AS Observacion,
    ISNULL(h.TotalPedido, 0) AS TotalPedido,
    RTRIM(ISNULL(h.Pais, 'EL SALVADOR')) AS Pais,
    RTRIM(ISNULL(h.IdDireccion, '')) AS IdDireccion,
    ISNULL(h.FechHoraInsert, ISNULL(h.FechaPedido, GETDATE())) AS FechHoraInsert,
    RTRIM(ISNULL(h.Origen, 'MOV')) AS Origen,
    CASE
        WHEN UPPER(RTRIM(ISNULL(h.estatus, ''))) IN ('F', 'P', 'NU', '') THEN 'NU'
        ELSE RTRIM(h.estatus)
    END AS estatus,
    RTRIM(ISNULL(h.NumFacturas, '')) AS NumFactura
FROM dbo.PedidoEncabezadoH h{whereClause}{orderSql}";
    }

    private static (string ActiveWhere, string HistoryWhere) BuildScopeFilterClauses(
        System.Data.Common.DbCommand cmd,
        bool hasActive,
        IReadOnlyCollection<string>? sellerList,
        string? codCliente,
        string? query,
        IReadOnlyCollection<string>? matchedClientCodes)
    {
        var sharedTemplates = new List<string>();

        if (sellerList is { Count: > 0 })
        {
            if (sellerList.Count == 1)
            {
                AddParam(cmd, "@v0", sellerList.First());
                sharedTemplates.Add("{0}CodVendedor = @v0");
            }
            else
            {
                var sellerParams = new List<string>(sellerList.Count);
                var idx = 0;
                foreach (var s in sellerList)
                {
                    var pName = $"@v{idx++}";
                    sellerParams.Add(pName);
                    AddParam(cmd, pName, s);
                }
                sharedTemplates.Add($"{{0}}CodVendedor IN ({string.Join(", ", sellerParams)})");
            }
        }

        if (!string.IsNullOrWhiteSpace(codCliente))
        {
            AddParam(cmd, "@CodCliente", codCliente.Trim());
            sharedTemplates.Add("{0}CodCliente = @CodCliente");
        }

        var activeFilters = sharedTemplates.Select(t => string.Format(CultureInfo.InvariantCulture, t, "a.")).ToList();
        var historyFilters = sharedTemplates.Select(t => string.Format(CultureInfo.InvariantCulture, t, "h.")).ToList();

        if (!string.IsNullOrWhiteSpace(query))
        {
            var qTrim = query.Trim();
            AddParam(cmd, "@qPattern", $"%{EscapeLike(qTrim)}%");

            var mcList = (matchedClientCodes ?? [])
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .Select(c => c.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(50)
                .ToList();

            var mcParams = new List<string>(mcList.Count);
            for (var i = 0; i < mcList.Count; i++)
            {
                var pName = $"@mc{i}";
                mcParams.Add(pName);
                AddParam(cmd, pName, mcList[i]);
            }

            static string BuildQueryOr(string alias, string invoiceCol, List<string> mcParamNames, string? statusPredicate)
            {
                var parts = new List<string>
                {
                    $"CAST({alias}NumPedido AS varchar(40)) LIKE @qPattern ESCAPE '\\'",
                    $"{alias}CodCliente LIKE @qPattern ESCAPE '\\'",
                    $"{alias}CodVendedor LIKE @qPattern ESCAPE '\\'",
                    $"{alias}{invoiceCol} LIKE @qPattern ESCAPE '\\'"
                };
                if (mcParamNames.Count > 0)
                    parts.Add($"{alias}CodCliente IN ({string.Join(", ", mcParamNames)})");
                if (!string.IsNullOrWhiteSpace(statusPredicate))
                    parts.Add(statusPredicate);
                return $"({string.Join(" OR ", parts)})";
            }

            var (activeStatusPred, historyStatusPred) = BuildStatusSearchPredicates(qTrim);
            activeFilters.Add(BuildQueryOr("a.", "NumFactura", mcParams, activeStatusPred));
            historyFilters.Add(BuildQueryOr("h.", "NumFacturas", mcParams, historyStatusPred));
        }

        if (hasActive)
            historyFilters.Add("NOT EXISTS (SELECT 1 FROM dbo.PedidoEncabezado pe WHERE pe.NumPedido = h.NumPedido)");

        var activeWhere = activeFilters.Count > 0 ? $" WHERE {string.Join(" AND ", activeFilters)}" : string.Empty;
        var historyWhere = historyFilters.Count > 0 ? $" WHERE {string.Join(" AND ", historyFilters)}" : string.Empty;
        return (activeWhere, historyWhere);
    }

    private static (string? ActivePredicate, string? HistoryPredicate) BuildStatusSearchPredicates(string query)
    {
        if ("pendiente".Contains(query, StringComparison.OrdinalIgnoreCase) || "pending".Contains(query, StringComparison.OrdinalIgnoreCase))
            return ("UPPER(RTRIM(ISNULL(a.estatus, ''))) IN ('PE', 'PENDIENTE', 'PENDING')", "UPPER(RTRIM(ISNULL(h.estatus, ''))) IN ('PE', 'PENDIENTE', 'PENDING')");
        if ("rechazado".Contains(query, StringComparison.OrdinalIgnoreCase) || "rejected".Contains(query, StringComparison.OrdinalIgnoreCase) || "anulado".Contains(query, StringComparison.OrdinalIgnoreCase))
            return ("UPPER(RTRIM(ISNULL(a.estatus, ''))) IN ('RE', 'RECHAZADO', 'REJECTED', 'ANULADO')", "UPPER(RTRIM(ISNULL(h.estatus, ''))) IN ('RE', 'RECHAZADO', 'REJECTED', 'ANULADO')");
        if ("procesado".Contains(query, StringComparison.OrdinalIgnoreCase) || "facturado".Contains(query, StringComparison.OrdinalIgnoreCase))
            return ("UPPER(RTRIM(ISNULL(a.estatus, ''))) IN ('NU', 'PROCESADO', 'PROCESADO_ERP', 'FACTURADO', 'F', 'P')", "UPPER(RTRIM(ISNULL(h.estatus, ''))) IN ('NU', 'PROCESADO', 'PROCESADO_ERP', 'FACTURADO', 'F', 'P', '')");
        if ("aprobado".Contains(query, StringComparison.OrdinalIgnoreCase) || "approved".Contains(query, StringComparison.OrdinalIgnoreCase))
            return ("UPPER(RTRIM(ISNULL(a.estatus, ''))) IN ('AP', 'AC', 'APROBADO', 'APPROVED', '')", "UPPER(RTRIM(ISNULL(h.estatus, ''))) IN ('AP', 'AC', 'APROBADO', 'APPROVED')");
        return (null, null);
    }

    private static string EscapeLike(string value)
        => value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_").Replace("[", "\\[");

    private static async Task<List<Pedido>> LoadOrdersAsync(
        System.Data.Common.DbConnection conn,
        string? codVendedor,
        string? codCliente,
        string? numPedido,
        int? offset,
        int? take,
        CancellationToken cancellationToken)
    {
        var filters = new List<string>();
        using var cmd = conn.CreateCommand();

        if (!string.IsNullOrWhiteSpace(codVendedor))
        {
            filters.Add("CodVendedor = @CodVendedor");
            AddParam(cmd, "@CodVendedor", codVendedor.Trim());
        }
        if (!string.IsNullOrWhiteSpace(codCliente))
        {
            filters.Add("CodCliente = @CodCliente");
            AddParam(cmd, "@CodCliente", codCliente.Trim());
        }
        if (!string.IsNullOrWhiteSpace(numPedido))
        {
            if (decimal.TryParse(numPedido.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out var numDec))
            {
                filters.Add("NumPedido = @NumPedido");
                AddParam(cmd, "@NumPedido", numDec);
            }
            else
            {
                return [];
            }
        }

        var where = filters.Count > 0 ? $" WHERE {string.Join(" AND ", filters)}" : string.Empty;
        var paging = offset.HasValue && take.HasValue
            ? $" OFFSET {offset.Value} ROWS FETCH NEXT {take.Value} ROWS ONLY"
            : string.Empty;

        cmd.CommandText = $@"
SELECT
    NumPedido,
    RTRIM(ISNULL(CodCliente, '')) AS CodCliente,
    RTRIM(ISNULL(CodVendedor, '')) AS CodVendedor,
    RTRIM(ISNULL(Tpago, 'Contado')) AS Tpago,
    ISNULL(FechaPedido, ISNULL(FechHoraInsert, GETDATE())) AS FechaPedido,
    FechaEntrega,
    ISNULL(PlazoEntregaPedido, 2) AS PlazoEntregaPedido,
    RTRIM(ISNULL(Observacion, '')) AS Observacion,
    ISNULL(TotalPedido, 0) AS TotalPedido,
    RTRIM(ISNULL(Pais, 'EL SALVADOR')) AS Pais,
    RTRIM(ISNULL(IdDireccion, '')) AS IdDireccion,
    ISNULL(FechHoraInsert, ISNULL(FechaPedido, GETDATE())) AS FechHoraInsert,
    RTRIM(ISNULL(Origen, 'MOV')) AS Origen,
    RTRIM(ISNULL(estatus, 'Ap')) AS estatus,
    RTRIM(ISNULL(NumFactura, '')) AS NumFactura
FROM dbo.PedidoEncabezado{where}
ORDER BY ISNULL(FechaPedido, FechHoraInsert) DESC, NumPedido DESC{paging};";

        var list = new List<Pedido>();
        using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            list.Add(ReadOrderHeader(reader));

        return list;
    }

    private static Pedido ReadOrderHeader(System.Data.Common.DbDataReader reader)
    {
        var numStr = Convert.ToDecimal(reader.GetValue(0)).ToString("0", CultureInfo.InvariantCulture);
        var codCliente = reader.GetString(1);
        var codVendedor = reader.GetString(2);
        var fechaPedido = reader.GetDateTime(4);
        var fechInsert = reader.GetDateTime(11);
        var estatusRaw = reader.GetString(13);

        return new Pedido
        {
            Id = CreateDeterministicGuid($"sagrisa-pedido:{numStr}"),
            NumPedido = numStr,
            CodCliente = codCliente,
            CodVendedor = codVendedor,
            Tpago = reader.GetString(3),
            FechaPedido = fechaPedido,
            FechaEntrega = reader.IsDBNull(5) ? null : reader.GetDateTime(5),
            PlazoEntregaPedido = Convert.ToInt32(reader.GetValue(6)),
            Observacion = reader.GetString(7),
            TotalPedido = Convert.ToDecimal(reader.GetValue(8)),
            Pais = NormalizarPaisNativo(reader.GetString(9), codCliente, codVendedor),
            DireccionEntrega = reader.GetString(10),
            FechHoraInsert = fechInsert,
            Origen = reader.GetString(12),
            Estatus = MapFromNativeEstatusLabel(estatusRaw),
            Status = MapOrderStatus(estatusRaw),
            NumFactura = reader.GetString(14),
            CreatedAt = fechInsert,
            UpdatedAt = fechInsert,
            Detalles = []
        };
    }

    private static async Task AttachDetallesAsync(
        System.Data.Common.DbConnection conn,
        List<Pedido> orders,
        CancellationToken cancellationToken)
    {
        if (orders.Count == 0)
            return;

        if (await ObjectExistsAsync(conn, "dbo.PedidoDetalle", cancellationToken))
            await LoadDetallesFromTableAsync(conn, "dbo.PedidoDetalle", orders, numericKey: false, cancellationToken);

        var missing = orders.Where(o => o.Detalles.Count == 0).ToList();
        if (missing.Count > 0 && await CanSelectAsync(conn, "dbo.PedidoDetalleH", cancellationToken))
            await LoadDetallesFromTableAsync(conn, "dbo.PedidoDetalleH", missing, numericKey: true, cancellationToken);
    }

    private static async Task LoadDetallesFromTableAsync(
        System.Data.Common.DbConnection conn,
        string tableName,
        List<Pedido> targetOrders,
        bool numericKey,
        CancellationToken cancellationToken)
    {
        var byNumber = targetOrders
            .GroupBy(x => x.NumPedido, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        var numbers = byNumber.Keys.ToList();

        // Consultar en bloques de 500 (margen amplio bajo el límite de 2,100 parámetros en SQL Server)
        for (var i = 0; i < numbers.Count; i += 500)
        {
            var chunk = numbers.Skip(i).Take(500).ToList();
            using var cmd = conn.CreateCommand();
            var paramNames = new List<string>(chunk.Count);
            for (var j = 0; j < chunk.Count; j++)
            {
                var pName = $"@n{j}";
                if (numericKey)
                {
                    if (!decimal.TryParse(chunk[j], NumberStyles.Number, CultureInfo.InvariantCulture, out var numDec))
                        continue;
                    paramNames.Add(pName);
                    AddParam(cmd, pName, numDec);
                }
                else
                {
                    paramNames.Add(pName);
                    AddParam(cmd, pName, chunk[j]);
                }
            }

            if (paramNames.Count == 0)
                continue;

            var numFilter = numericKey
                ? $"NumPedido IN ({string.Join(", ", paramNames)})"
                : $"RTRIM(NumPedido) IN ({string.Join(", ", paramNames)})";

            cmd.CommandText = $@"
SELECT
    NumPedido,
    RTRIM(ISNULL(CodCliente, '')) AS CodCliente,
    RTRIM(ISNULL(CodProducto, '')) AS CodProducto,
    RTRIM(ISNULL(NomProducto, '')) AS NomProducto,
    RTRIM(ISNULL(Presentacion, 'Unidad')) AS Presentacion,
    ISNULL(Cantidad, 0) AS Cantidad,
    ISNULL(PrecioUnitario, 0) AS PrecioUnitario,
    ISNULL(PrecioTotal, 0) AS PrecioTotal,
    RTRIM(ISNULL(CodVendedor, '')) AS CodVendedor,
    RTRIM(ISNULL(Bodega, '')) AS Bodega,
    RTRIM(ISNULL(Origen, 'MOV')) AS Origen
FROM {tableName}
WHERE {numFilter};";

            using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            int seq = 0;
            while (await reader.ReadAsync(cancellationToken))
            {
                if (reader.IsDBNull(0)) continue;
                var num = numericKey
                    ? Convert.ToDecimal(reader.GetValue(0)).ToString("0", CultureInfo.InvariantCulture)
                    : (Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture) ?? string.Empty).Trim();

                if (!byNumber.TryGetValue(num, out var parents)) continue;
                seq++;
                var codCliente = reader.GetString(1);
                var codProducto = reader.GetString(2);
                var nomProducto = reader.GetString(3);
                var presentacion = reader.GetString(4);
                var cantidad = Convert.ToDecimal(reader.GetValue(5));
                var precioUnitario = Convert.ToDecimal(reader.GetValue(6));
                var precioTotal = Convert.ToDecimal(reader.GetValue(7));
                var codVendedor = reader.GetString(8);
                var bodega = reader.GetString(9);
                var origen = reader.GetString(10);

                var parent = parents.FirstOrDefault(p => string.Equals(p.CodCliente, codCliente, StringComparison.OrdinalIgnoreCase)) ?? parents[0];
                parent.Detalles.Add(new PedidoDetalle
                {
                    Id = CreateDeterministicGuid($"sagrisa-pedido-det:{num}:{codProducto}:{seq}"),
                    OrderId = parent.Id,
                    NumPedido = num,
                    CodCliente = codCliente,
                    CodProducto = codProducto,
                    NomProducto = nomProducto,
                    Presentacion = presentacion,
                    Cantidad = cantidad,
                    PrecioUnitario = precioUnitario,
                    PrecioTotal = precioTotal,
                    CodVendedor = codVendedor,
                    Bodega = bodega,
                    Origen = origen,
                    CreatedAt = parent.CreatedAt
                });
            }
        }
    }

    private async Task EnrichOrderMetadataAsync(Pedido pedido, CancellationToken cancellationToken)
    {
        var meta = await metadataStore.GetOrderMetadataAsync(pedido.NumPedido, cancellationToken);
        if (meta is null) return;
        if (meta.OrderId != Guid.Empty) SyncOrderId(pedido, meta.OrderId);
        pedido.Latitud = meta.Latitud;
        pedido.Longitud = meta.Longitud;
        if (!string.IsNullOrWhiteSpace(meta.DireccionEntrega))
            pedido.DireccionEntrega = meta.DireccionEntrega;
    }

    private static void SyncOrderId(Pedido pedido, Guid orderId)
    {
        if (orderId == Guid.Empty) return;
        pedido.Id = orderId;
        foreach (var detalle in pedido.Detalles)
            detalle.OrderId = orderId;
    }

    public async Task<decimal?> ObtenerPrecioEspecialClienteAsync(
        string codCliente,
        string codProducto,
        decimal cantidad,
        string? pais = null,
        CancellationToken cancellationToken = default)
    {
        if (!db.Database.IsSqlServer() || string.IsNullOrWhiteSpace(codCliente) || string.IsNullOrWhiteSpace(codProducto))
            return null;

        var conn = await OpenConnectionAsync(cancellationToken);
        var hasStd = await CanSelectAsync(conn, "dbo.WS_ClienteListPrecio", cancellationToken);
        var hasAgri = await CanSelectAsync(conn, "dbo.WS_ClienteListPrecio_AGRI", cancellationToken);
        if (!hasStd && !hasAgri)
            return null;

        var codPais = string.Equals(pais?.Trim(), "GUATEMALA", StringComparison.OrdinalIgnoreCase) ||
                      codCliente.Trim().StartsWith("GT", StringComparison.OrdinalIgnoreCase)
            ? "GT"
            : "SV";

        var queries = new List<string>(2);
        if (hasStd)
        {
            queries.Add(@"
SELECT CAST(PrecioUOferta AS decimal(18,4)) AS Precio
FROM dbo.WS_ClienteListPrecio
WHERE CodCliente = @CodCliente
  AND CodProd = @CodProd
  AND ISNULL(PrecioUOferta, 0) > 0
  AND ISNULL(Cantidad, 1) <= @Cantidad
  AND (NULLIF(RTRIM(ISNULL(CodPais, '')), '') IS NULL OR RTRIM(CodPais) = @CodPais)");
        }
        if (hasAgri)
        {
            queries.Add(@"
SELECT CAST(Precio AS decimal(18,4)) AS Precio
FROM dbo.WS_ClienteListPrecio_AGRI
WHERE CodCliente = @CodCliente
  AND CodProd = @CodProd
  AND ISNULL(Precio, 0) > 0
  AND (NULLIF(RTRIM(ISNULL(CodPais, '')), '') IS NULL OR RTRIM(CodPais) = @CodPais)");
        }

        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT MIN(Precio) FROM ({string.Join("\nUNION ALL\n", queries)}) p;";
            AddParam(cmd, "@CodCliente", codCliente.Trim());
            AddParam(cmd, "@CodProd", codProducto.Trim());
            AddParam(cmd, "@Cantidad", cantidad);
            AddParam(cmd, "@CodPais", codPais);

            var obj = await cmd.ExecuteScalarAsync(cancellationToken);
            return obj is null || obj == DBNull.Value ? null : Convert.ToDecimal(obj, CultureInfo.InvariantCulture);
        }
        catch (System.Data.Common.DbException ex)
        {
            logger?.LogWarning(ex, "No pudo consultarse precio especial para {CodCliente}/{CodProducto}.", codCliente, codProducto);
            return null;
        }
    }

    private static async Task<IReadOnlyList<string>> ResolveStockTablesAsync(
        System.Data.Common.DbConnection conn,
        System.Data.Common.DbTransaction dbTx,
        string? pais,
        CancellationToken cancellationToken)
    {
        var isGt = string.Equals(pais?.Trim(), "GUATEMALA", StringComparison.OrdinalIgnoreCase);
        var preferred = isGt ? "dbo.SAGMovilExistenciasGT" : "dbo.SAGMovilExistenciasSV";
        var secondary = isGt ? "dbo.SAGMovilExistenciasSV" : "dbo.SAGMovilExistenciasGT";

        var list = new List<string>(2);
        if (await CanSelectAsync(conn, preferred, cancellationToken, dbTx))
            list.Add(preferred);
        else if (await CanSelectAsync(conn, secondary, cancellationToken, dbTx))
            list.Add(secondary);
        return list;
    }

    private async Task<decimal?> ReadNativeStockAsync(
        System.Data.Common.DbConnection conn,
        System.Data.Common.DbTransaction dbTx,
        IReadOnlyList<string> stockTables,
        string codProducto,
        CancellationToken cancellationToken)
    {
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = dbTx;
            var unions = stockTables.Select(t => $"SELECT ISNULL(Existencia, 0) AS Existencia FROM {t} WHERE RTRIM(LTRIM(CodProducto)) = @Cod");
            cmd.CommandText = $"SELECT SUM(Existencia) FROM ({string.Join(" UNION ALL ", unions)}) AS s;";
            AddParam(cmd, "@Cod", codProducto.Trim());
            var obj = await cmd.ExecuteScalarAsync(cancellationToken);
            return obj is null || obj == DBNull.Value ? null : Convert.ToDecimal(obj);
        }
        catch (System.Data.Common.DbException ex)
        {
            logger?.LogWarning(ex, "No fue posible verificar inventario nativo para {CodProducto} al confirmar pedido.", codProducto);
            return null;
        }
    }

    private async Task<System.Data.Common.DbConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var conn = db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync(cancellationToken);
        return conn;
    }

    private static Task<bool> ObjectExistsAsync(
        System.Data.Common.DbConnection conn,
        string objectName,
        CancellationToken cancellationToken,
        System.Data.Common.DbTransaction? tx = null)
        => SqlObjectMetadataCache.ExistsAsync(conn, objectName, null, cancellationToken, tx);

    private static Task<bool> CanSelectAsync(
        System.Data.Common.DbConnection conn,
        string objectName,
        CancellationToken cancellationToken,
        System.Data.Common.DbTransaction? tx = null)
        => SqlObjectMetadataCache.CanSelectAsync(conn, objectName, cancellationToken, tx);

    private static OrderStatus MapOrderStatus(string? estatus) => (estatus ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "ap" or "aprobado" or "approved" or "ac" => OrderStatus.Approved,
        "re" or "rechazado" or "rejected" or "anulado" => OrderStatus.Rejected,
        "nu" or "procesado" or "procesado_erp" or "facturado" or "f" or "p" => OrderStatus.Fulfilled,
        "pe" or "pendiente" or "pending" => OrderStatus.PendingApproval,
        _ => OrderStatus.Approved
    };

    private static string MapFromNativeEstatusLabel(string? estatus) => (estatus ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "pe" or "pendiente" or "pending" => "Pendiente",
        "re" or "rechazado" or "rejected" or "anulado" => "Rechazado",
        "nu" or "procesado" or "procesado_erp" or "facturado" or "f" or "p" => "Procesado",
        _ => "Aprobado"
    };

    private static string MapToNativeEstatusCode(string? estatus) => (estatus ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "pe" or "pendiente" or "pending" => "Pe",
        "re" or "rechazado" or "rejected" or "anulado" => "Re",
        "nu" or "procesado" or "procesado_erp" or "facturado" => "NU",
        _ => "Ap"
    };

    private static string NormalizarPaisNativo(string? pais, string? codCliente, string? codVendedor)
    {
        var p = (pais ?? string.Empty).Trim();
        if (p.StartsWith("GT", StringComparison.OrdinalIgnoreCase) || p.Contains("GUAT", StringComparison.OrdinalIgnoreCase))
            return "GUATEMALA";
        if (p.StartsWith("SV", StringComparison.OrdinalIgnoreCase) || p.Contains("SALV", StringComparison.OrdinalIgnoreCase))
            return "EL SALVADOR";
        if ((codCliente ?? string.Empty).StartsWith("GT", StringComparison.OrdinalIgnoreCase) ||
            (codVendedor ?? string.Empty).StartsWith("GT", StringComparison.OrdinalIgnoreCase))
            return "GUATEMALA";
        return "EL SALVADOR";
    }

    private static Guid CreateDeterministicGuid(string input)
    {
        var hash = MD5.HashData(Encoding.UTF8.GetBytes(input));
        return new Guid(hash);
    }

    private static string Trunc(string? value, int maxLen)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        var trimmed = value.Trim();
        return trimmed.Length <= maxLen ? trimmed : trimmed[..maxLen];
    }

    private static void AddParam(System.Data.Common.DbCommand cmd, string name, object? value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.Value = value ?? DBNull.Value;
        cmd.Parameters.Add(p);
    }
}
