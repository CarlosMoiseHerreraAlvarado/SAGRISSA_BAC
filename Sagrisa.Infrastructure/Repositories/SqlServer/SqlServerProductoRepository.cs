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
    private static readonly TimeSpan NativeCatalogCacheTtl = TimeSpan.FromMinutes(2);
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

            foreach (var source in sources)
            {
                try
                {
                    var sql = BuildProductSelectSql(source.ExistTable, source.LoteTable, source.PaisCode);
                    var partItems = await db.Productos.FromSqlRaw(sql)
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
        if (await ObjectExistsAsync(conn, "dbo.SAGMovilExistencias", cancellationToken))
        {
            var lote = await ObjectExistsAsync(conn, "dbo.SAGMovilExistenciasLote", cancellationToken)
                ? "dbo.SAGMovilExistenciasLote"
                : null;
            sources.Add(("dbo.SAGMovilExistencias", lote, null));
            return sources;
        }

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
OUTER APPLY (
    SELECT TOP 1 LOTNUMBR, FechaVto
    FROM {loteTable} l
    WHERE l.CodProducto = e.CodProducto
      AND l.Bodega = e.Bodega
      AND l.LOTNUMBR IS NOT NULL
      AND l.LOTNUMBR <> ''
    ORDER BY l.FechaVto DESC, l.SaldoLote DESC
) l"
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

    private static Task<bool> ObjectExistsAsync(
        System.Data.Common.DbConnection conn,
        string objectName,
        CancellationToken cancellationToken)
        => SqlObjectMetadataCache.CanSelectAsync(conn, objectName, cancellationToken);
}
