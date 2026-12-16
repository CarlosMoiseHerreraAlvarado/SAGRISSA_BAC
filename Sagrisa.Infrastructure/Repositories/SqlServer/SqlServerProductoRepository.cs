using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Sagrisa.Application.Interfaces.Repositories;
using Sagrisa.Domain.Common;
using Sagrisa.Domain.Entities;
using Sagrisa.Infrastructure.Persistence;

namespace Sagrisa.Infrastructure.Repositories.SqlServer;

public sealed class SqlServerProductoRepository(
    SagrisaDbContext db,
    ILogger<SqlServerProductoRepository>? logger = null) : IProductoRepository
{
    private static readonly TimeSpan NativeCatalogCacheTtl = TimeSpan.FromMinutes(10);
    private static readonly SemaphoreSlim NativeCatalogLock = new(1, 1);
    private static (string ScopeKey, DateTime ExpiresAtUtc, IReadOnlyList<Producto> Items)? _nativeCatalogCache;

    public async Task<IReadOnlyCollection<Producto>> ObtenerTodosAsync(CancellationToken cancellationToken = default)
    {
        var native = await TryGetNativeCatalogAsync(cancellationToken);
        if (native is not null)
            return native;

        if (db.Database.IsSqlServer())
            return [];

        return await db.Productos.AsNoTracking().OrderBy(x => x.Nombre).ToListAsync(cancellationToken);
    }

    public async Task<PagedResult<Producto>> ObtenerPaginadoAsync(int pageNumber, int pageSize, string? familia, bool? soloActivos, string? query, CancellationToken cancellationToken = default)
    {
        var native = await TryGetNativeCatalogAsync(cancellationToken);
        if (native is not null)
        {
            IEnumerable<Producto> filtered = native;
            if (!string.IsNullOrWhiteSpace(familia) && !string.Equals(familia, "Todos", StringComparison.OrdinalIgnoreCase))
            {
                var fam = familia.Trim();
                filtered = filtered.Where(x => MatchesFamily(x, fam));
            }
            if (soloActivos == true)
                filtered = filtered.Where(x => x.Activo);

            if (!string.IsNullOrWhiteSpace(query))
            {
                var value = query.Trim();
                filtered = filtered.Where(x =>
                    x.Nombre.Contains(value, StringComparison.OrdinalIgnoreCase) ||
                    x.Codigo.Contains(value, StringComparison.OrdinalIgnoreCase) ||
                    (x.Descripcion?.Contains(value, StringComparison.OrdinalIgnoreCase) ?? false));
            }

            var matched = filtered.ToList();
            var pageItems = matched.Skip((pageNumber - 1) * pageSize).Take(pageSize).ToList();
            return new PagedResult<Producto>
            {
                Items = pageItems,
                PageNumber = pageNumber,
                PageSize = pageSize,
                TotalCount = matched.Count
            };
        }

        if (db.Database.IsSqlServer())
            return new PagedResult<Producto> { Items = [], PageNumber = pageNumber, PageSize = pageSize, TotalCount = 0 };

        var source = db.Productos.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(familia) && !string.Equals(familia, "Todos", StringComparison.OrdinalIgnoreCase))
        {
            var fam = familia.Trim();
            source = source.Where(x =>
                x.Familia == fam ||
                x.Division == fam ||
                (fam.StartsWith("Agri", StringComparison.OrdinalIgnoreCase) && (x.Familia.Contains("Agri") || x.Division == "A")) ||
                (fam.StartsWith("Vet", StringComparison.OrdinalIgnoreCase) && (x.Familia.Contains("Vet") || x.Division == "V")) ||
                (fam.StartsWith("Ind", StringComparison.OrdinalIgnoreCase) && (x.Familia.Contains("Ind") || x.Division == "I")) ||
                (fam.StartsWith("Proy", StringComparison.OrdinalIgnoreCase) && (x.Familia.Contains("Proy") || x.Division == "P")) ||
                (fam.StartsWith("Tall", StringComparison.OrdinalIgnoreCase) && (x.Familia.Contains("Tall") || x.Division == "T"))
            );
        }
        if (soloActivos == true)
            source = source.Where(x => x.Activo);

        if (!string.IsNullOrWhiteSpace(query))
        {
            var value = query.Trim();
            source = source.Where(x =>
                EF.Functions.Like(x.Nombre, $"%{value}%") ||
                EF.Functions.Like(x.Codigo, $"%{value}%") ||
                (x.Descripcion != null && EF.Functions.Like(x.Descripcion, $"%{value}%")));
        }

        var total = await source.CountAsync(cancellationToken);
        var items = await source.OrderBy(x => x.Nombre)
            .Skip((pageNumber - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        return new PagedResult<Producto>
        {
            Items = items,
            PageNumber = pageNumber,
            PageSize = pageSize,
            TotalCount = total
        };
    }

    public async Task<Producto?> ObtenerPorCodigoAsync(string codigo, CancellationToken cancellationToken = default)
    {
        var code = codigo.Trim();
        var native = await TryGetNativeCatalogAsync(cancellationToken);
        if (native is not null)
            return native.FirstOrDefault(x => string.Equals(x.Codigo, code, StringComparison.OrdinalIgnoreCase));

        if (db.Database.IsSqlServer())
            return null;

        return await db.Productos.AsNoTracking().FirstOrDefaultAsync(x => x.Codigo == code, cancellationToken);
    }

    public async Task<Producto?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var native = await TryGetNativeCatalogAsync(cancellationToken);
        if (native is not null)
            return native.FirstOrDefault(x => x.Id == id);

        if (db.Database.IsSqlServer())
            return null;

        return await db.Productos.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
    }

    public async Task<Producto> CrearAsync(Producto producto, CancellationToken cancellationToken = default)
    {
        if (producto.Id == Guid.Empty) producto.Id = Guid.NewGuid();
        producto.CreatedAt = DateTime.UtcNow;
        db.Productos.Add(producto);
        await db.SaveChangesAsync(cancellationToken);
        _nativeCatalogCache = null;
        return producto;
    }

    public async Task<Producto?> ActualizarAsync(string codigo, Producto producto, CancellationToken cancellationToken = default)
    {
        var current = await db.Productos.FirstOrDefaultAsync(x => x.Codigo == codigo.Trim(), cancellationToken);
        if (current is null) return null;
        current.Nombre = producto.Nombre; current.Descripcion = producto.Descripcion; current.Familia = producto.Familia;
        current.Presentacion = producto.Presentacion; current.Precio = producto.Precio; current.Stock = producto.Stock;
        current.Bodega = producto.Bodega; current.Division = producto.Division; current.Activo = producto.Activo; current.Clase = producto.Clase; current.FechaVencimiento = producto.FechaVencimiento; current.Lote = producto.Lote; current.Pais = producto.Pais;
        await db.SaveChangesAsync(cancellationToken);
        _nativeCatalogCache = null;
        return current;
    }

    private async Task<IReadOnlyList<Producto>?> TryGetNativeCatalogAsync(CancellationToken cancellationToken)
    {
        if (!db.Database.IsSqlServer())
            return null;

        var conn = db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync(cancellationToken);

        var scopeKey = $"{conn.DataSource}|{conn.Database}";
        var now = DateTime.UtcNow;
        var cached = _nativeCatalogCache;
        if (cached is not null && cached.Value.ScopeKey == scopeKey && cached.Value.ExpiresAtUtc > now)
            return cached.Value.Items;

        await NativeCatalogLock.WaitAsync(cancellationToken);
        try
        {
            now = DateTime.UtcNow;
            cached = _nativeCatalogCache;
            if (cached is not null && cached.Value.ScopeKey == scopeKey && cached.Value.ExpiresAtUtc > now)
                return cached.Value.Items;

            var sources = await ResolveCatalogSourcesAsync(conn, cancellationToken);
            if (sources.Count == 0)
            {
                return await SqlObjectMetadataCache.ExistsAsync(conn, "dbo.productos", "U", cancellationToken)
                    ? null
                    : Array.Empty<Producto>();
            }

            var combined = new List<Producto>();
            var hadFailure = false;
            var loteSources = new List<(string ExistTable, string LoteTable, string? PaisCode)>();

            // 1. Cargar catálogo base sin lotes (<500 ms en frío) para evitar timeouts de 26-30 s en el primer request
            foreach (var source in sources)
            {
                if (!string.IsNullOrWhiteSpace(source.LoteTable))
                    loteSources.Add((source.ExistTable, source.LoteTable, source.PaisCode));

                try
                {
                    var baseSql = BuildProductSelectSql(source.ExistTable, null, source.PaisCode);
                    var partItems = await db.Productos.FromSqlRaw(baseSql)
                        .AsNoTracking()
                        .ToListAsync(cancellationToken);
                    combined.AddRange(partItems);
                }
                catch (DbException ex)
                {
                    hadFailure = true;
                    logger?.LogWarning(ex, "No pudo consultarse {ExistTable}; se continúa con fuentes disponibles.", source.ExistTable);
                }
            }

            var items = combined.OrderBy(x => x.Nombre).ToList();
            if (!hadFailure)
                _nativeCatalogCache = (scopeKey, DateTime.UtcNow.Add(NativeCatalogCacheTtl), items);

            // 2. Enriquecer lotes en background sin bloquear la respuesta inicial del usuario
            if (!hadFailure && loteSources.Count > 0 && !string.IsNullOrWhiteSpace(conn.ConnectionString))
            {
                var connStr = conn.ConnectionString;
                _ = Task.Run(() => EnrichCatalogLotsInBackgroundAsync(connStr, scopeKey, items, loteSources, logger));
            }

            return items;
        }
        finally
        {
            NativeCatalogLock.Release();
        }
    }

    private static async Task<List<(string ExistTable, string? LoteTable, string? PaisCode)>> ResolveCatalogSourcesAsync(
        System.Data.Common.DbConnection conn,
        CancellationToken cancellationToken)
    {
        var sources = new List<(string ExistTable, string? LoteTable, string? PaisCode)>(2);
        if (await ObjectExistsAsync(conn, "dbo.SAGMovilExistenciasSV", cancellationToken))
        {
            var loteSv = await ObjectExistsAsync(conn, "dbo.SAGMovilExistenciasLoteSV", cancellationToken)
                ? "dbo.SAGMovilExistenciasLoteSV"
                : null;
            sources.Add(("dbo.SAGMovilExistenciasSV", loteSv, "SV"));
        }

        if (await ObjectExistsAsync(conn, "dbo.SAGMovilExistenciasGT", cancellationToken))
        {
            var loteGt = await ObjectExistsAsync(conn, "dbo.SAGMovilExistenciasLoteGT", cancellationToken)
                ? "dbo.SAGMovilExistenciasLoteGT"
                : null;
            sources.Add(("dbo.SAGMovilExistenciasGT", loteGt, "GT"));
        }

        return sources;
    }

    private static bool MatchesFamily(Producto x, string fam) =>
        string.Equals(x.Familia, fam, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(x.Division, fam, StringComparison.OrdinalIgnoreCase) ||
        (fam.StartsWith("Agri", StringComparison.OrdinalIgnoreCase) && (x.Familia.Contains("Agri", StringComparison.OrdinalIgnoreCase) || string.Equals(x.Division, "A", StringComparison.OrdinalIgnoreCase))) ||
        (fam.StartsWith("Vet", StringComparison.OrdinalIgnoreCase) && (x.Familia.Contains("Vet", StringComparison.OrdinalIgnoreCase) || string.Equals(x.Division, "V", StringComparison.OrdinalIgnoreCase))) ||
        (fam.StartsWith("Ind", StringComparison.OrdinalIgnoreCase) && (x.Familia.Contains("Ind", StringComparison.OrdinalIgnoreCase) || string.Equals(x.Division, "I", StringComparison.OrdinalIgnoreCase))) ||
        (fam.StartsWith("Proy", StringComparison.OrdinalIgnoreCase) && (x.Familia.Contains("Proy", StringComparison.OrdinalIgnoreCase) || string.Equals(x.Division, "P", StringComparison.OrdinalIgnoreCase))) ||
        (fam.StartsWith("Tall", StringComparison.OrdinalIgnoreCase) && (x.Familia.Contains("Tall", StringComparison.OrdinalIgnoreCase) || string.Equals(x.Division, "T", StringComparison.OrdinalIgnoreCase)));

    private static string BuildProductSelectSql(string existTable, string? loteTable, string? paisCode)
    {
        var paisSql = string.IsNullOrWhiteSpace(paisCode)
            ? "CONVERT(nvarchar(10), NULL)"
            : $"N'{paisCode}'";
        var hashInputExpr = string.IsNullOrWhiteSpace(paisCode)
            ? "RTRIM(LTRIM(e.CodProducto)) + '_' + RTRIM(LTRIM(ISNULL(e.Bodega, 'CENTRAL')))"
            : $"'{paisCode}_' + RTRIM(LTRIM(e.CodProducto)) + '_' + RTRIM(LTRIM(ISNULL(e.Bodega, 'CENTRAL')))";

        return !string.IsNullOrWhiteSpace(loteTable)
            ? $@"
WITH LotesTop AS (
    SELECT CodProducto, Bodega, LOTNUMBR, FechaVto,
           ROW_NUMBER() OVER (PARTITION BY CodProducto, Bodega ORDER BY FechaVto DESC, SaldoLote DESC) AS rn
    FROM {loteTable}
    WHERE LOTNUMBR IS NOT NULL AND LOTNUMBR <> ''
)
SELECT
    CONVERT(uniqueidentifier, HASHBYTES('MD5', {hashInputExpr})) AS id,
    RTRIM(LTRIM(e.CodProducto))                                                 AS codigo,
    RTRIM(LTRIM(ISNULL(e.NomProducto, '')))                                     AS nombre,
    RTRIM(LTRIM(ISNULL(e.NomProducto, '')))                                     AS descripcion,
    CASE UPPER(RTRIM(LTRIM(ISNULL(e.Division, ''))))
        WHEN 'A' THEN N'Agrícola'
        WHEN 'V' THEN N'Veterinaria'
        WHEN 'I' THEN N'Industrial y Servicios'
        WHEN 'P' THEN N'Proyectos'
        WHEN 'T' THEN N'Talleres'
        ELSE N'General'
    END                                                                         AS familia,
    UPPER(RTRIM(LTRIM(ISNULL(e.Division, 'G'))))                                AS division,
    UPPER(RTRIM(LTRIM(ISNULL(e.Division, 'G'))))                                AS clase,
    CONVERT(datetime2(3), l.FechaVto)                                           AS fecha_vencimiento,
    RTRIM(LTRIM(l.LOTNUMBR))                                                    AS lote,
    N'UNIDAD'                                                                   AS presentacion,
    CONVERT(decimal(18,2), ISNULL(e.Pbase, 0))                                  AS precio,
    CONVERT(int, ISNULL(e.Existencia, 0))                                       AS stock,
    ISNULL(RTRIM(LTRIM(e.Bodega)), N'Bodega Central')                           AS bodega,
    {paisSql}                                                                   AS pais,
    CONVERT(bit, 1)                                                             AS activo,
    SYSUTCDATETIME()                                                            AS created_at
FROM {existTable} e
LEFT JOIN LotesTop l ON l.CodProducto = e.CodProducto AND l.Bodega = e.Bodega AND l.rn = 1"
            : $@"
SELECT
    CONVERT(uniqueidentifier, HASHBYTES('MD5', {hashInputExpr})) AS id,
    RTRIM(LTRIM(e.CodProducto))                                                 AS codigo,
    RTRIM(LTRIM(ISNULL(e.NomProducto, '')))                                     AS nombre,
    RTRIM(LTRIM(ISNULL(e.NomProducto, '')))                                     AS descripcion,
    CASE UPPER(RTRIM(LTRIM(ISNULL(e.Division, ''))))
        WHEN 'A' THEN N'Agrícola'
        WHEN 'V' THEN N'Veterinaria'
        WHEN 'I' THEN N'Industrial y Servicios'
        WHEN 'P' THEN N'Proyectos'
        WHEN 'T' THEN N'Talleres'
        ELSE N'General'
    END                                                                         AS familia,
    UPPER(RTRIM(LTRIM(ISNULL(e.Division, 'G'))))                                AS division,
    UPPER(RTRIM(LTRIM(ISNULL(e.Division, 'G'))))                                AS clase,
    CONVERT(datetime2(3), NULL)                                                 AS fecha_vencimiento,
    CONVERT(nvarchar(100), NULL)                                                AS lote,
    N'UNIDAD'                                                                   AS presentacion,
    CONVERT(decimal(18,2), ISNULL(e.Pbase, 0))                                  AS precio,
    CONVERT(int, ISNULL(e.Existencia, 0))                                       AS stock,
    ISNULL(RTRIM(LTRIM(e.Bodega)), N'Bodega Central')                           AS bodega,
    {paisSql}                                                                   AS pais,
    CONVERT(bit, 1)                                                             AS activo,
    SYSUTCDATETIME()                                                            AS created_at
FROM {existTable} e";
    }

    private static async Task EnrichCatalogLotsInBackgroundAsync(
        string connectionString,
        string scopeKey,
        IReadOnlyList<Producto> baseItems,
        IReadOnlyList<(string ExistTable, string LoteTable, string? PaisCode)> loteSources,
        ILogger<SqlServerProductoRepository>? logger)
    {
        try
        {
            await using var conn = new Microsoft.Data.SqlClient.SqlConnection(connectionString);
            await conn.OpenAsync();
            var lotMap = new Dictionary<string, (string Lote, DateTime? FechaVto)>(StringComparer.OrdinalIgnoreCase);

            foreach (var src in loteSources)
            {
                try
                {
                    await using var cmd = conn.CreateCommand();
                    cmd.CommandTimeout = 25;
                    cmd.CommandText = $@"
WITH LotesTop AS (
    SELECT RTRIM(LTRIM(CodProducto)) AS CodProducto,
           RTRIM(LTRIM(ISNULL(Bodega, 'CENTRAL'))) AS Bodega,
           RTRIM(LTRIM(LOTNUMBR)) AS LOTNUMBR,
           FechaVto,
           ROW_NUMBER() OVER (PARTITION BY RTRIM(LTRIM(CodProducto)), RTRIM(LTRIM(ISNULL(Bodega, 'CENTRAL'))) ORDER BY FechaVto DESC, SaldoLote DESC) AS rn
    FROM {src.LoteTable}
    WHERE LOTNUMBR IS NOT NULL AND RTRIM(LTRIM(LOTNUMBR)) <> ''
)
SELECT CodProducto, Bodega, LOTNUMBR, FechaVto FROM LotesTop WHERE rn = 1;";
                    await using var reader = await cmd.ExecuteReaderAsync();
                    while (await reader.ReadAsync())
                    {
                        var cod = reader.IsDBNull(0) ? string.Empty : reader.GetString(0).Trim();
                        var bod = reader.IsDBNull(1) ? "CENTRAL" : reader.GetString(1).Trim();
                        var lot = reader.IsDBNull(2) ? string.Empty : reader.GetString(2).Trim();
                        var fvt = reader.IsDBNull(3) ? (DateTime?)null : reader.GetDateTime(3);
                        if (!string.IsNullOrWhiteSpace(cod) && !string.IsNullOrWhiteSpace(lot))
                        {
                            var prefix = src.PaisCode ?? string.Empty;
                            lotMap[$"{prefix}|{cod}|{bod}"] = (lot, fvt);
                        }
                    }
                }
                catch (DbException ex)
                {
                    logger?.LogWarning(ex, "Enriquecimiento de lotes en segundo plano omitido para {LoteTable}.", src.LoteTable);
                }
            }

            if (lotMap.Count == 0) return;

            var enriched = baseItems.Select(p =>
            {
                var key = $"{p.Pais ?? string.Empty}|{p.Codigo.Trim()}|{p.Bodega.Trim()}";
                if (!lotMap.TryGetValue(key, out var info)) return p;
                return new Producto
                {
                    Id = p.Id,
                    Codigo = p.Codigo,
                    Nombre = p.Nombre,
                    Descripcion = p.Descripcion,
                    Familia = p.Familia,
                    Division = p.Division,
                    Clase = p.Clase,
                    FechaVencimiento = info.FechaVto ?? p.FechaVencimiento,
                    Lote = info.Lote,
                    Presentacion = p.Presentacion,
                    Precio = p.Precio,
                    Stock = p.Stock,
                    Bodega = p.Bodega,
                    Pais = p.Pais,
                    Activo = p.Activo,
                    CreatedAt = p.CreatedAt
                };
            }).ToList();

            _nativeCatalogCache = (scopeKey, DateTime.UtcNow.Add(NativeCatalogCacheTtl), enriched);
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "Error en enriquecimiento de lotes en segundo plano.");
        }
    }

    private static Task<bool> ObjectExistsAsync(
        System.Data.Common.DbConnection conn,
        string objectName,
        CancellationToken cancellationToken)
        => SqlObjectMetadataCache.CanSelectAsync(conn, objectName, cancellationToken);
}
