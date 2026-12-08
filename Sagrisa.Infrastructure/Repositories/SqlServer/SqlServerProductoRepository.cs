using System.Data;
using Microsoft.EntityFrameworkCore;
using Sagrisa.Application.Interfaces.Repositories;
using Sagrisa.Domain.Common;
using Sagrisa.Domain.Entities;
using Sagrisa.Infrastructure.Persistence;

namespace Sagrisa.Infrastructure.Repositories.SqlServer;

public sealed class SqlServerProductoRepository(SagrisaDbContext db) : IProductoRepository
{
    public async Task<IReadOnlyCollection<Producto>> ObtenerTodosAsync(CancellationToken cancellationToken = default)
    {
        var query = await ObtenerQueryAsync(cancellationToken);
        return await query.OrderBy(x => x.Nombre).ToListAsync(cancellationToken);
    }

    public async Task<PagedResult<Producto>> ObtenerPaginadoAsync(int pageNumber, int pageSize, string? familia, bool? soloActivos, string? query, CancellationToken cancellationToken = default)
    {
        var source = await ObtenerQueryAsync(cancellationToken);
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
        var source = await ObtenerQueryAsync(cancellationToken);
        return await source.FirstOrDefaultAsync(x => x.Codigo == codigo.Trim(), cancellationToken);
    }

    public async Task<Producto?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var source = await ObtenerQueryAsync(cancellationToken);
        return await source.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
    }

    public async Task<Producto> CrearAsync(Producto producto, CancellationToken cancellationToken = default)
    {
        if (producto.Id == Guid.Empty) producto.Id = Guid.NewGuid();
        producto.CreatedAt = DateTime.UtcNow;
        db.Productos.Add(producto);
        await db.SaveChangesAsync(cancellationToken);
        return producto;
    }

    public async Task<Producto?> ActualizarAsync(string codigo, Producto producto, CancellationToken cancellationToken = default)
    {
        var current = await db.Productos.FirstOrDefaultAsync(x => x.Codigo == codigo.Trim(), cancellationToken);
        if (current is null) return null;
        current.Nombre = producto.Nombre; current.Descripcion = producto.Descripcion; current.Familia = producto.Familia;
        current.Presentacion = producto.Presentacion; current.Precio = producto.Precio; current.Stock = producto.Stock;
        current.Bodega = producto.Bodega; current.Division = producto.Division; current.Activo = producto.Activo; current.Clase = producto.Clase; current.FechaVencimiento = producto.FechaVencimiento; current.Lote = producto.Lote;
        await db.SaveChangesAsync(cancellationToken);
        return current;
    }

    private async Task<IQueryable<Producto>> ObtenerQueryAsync(CancellationToken cancellationToken)
    {
        if (!db.Database.IsSqlServer())
            return db.Productos.AsNoTracking();

        var conn = db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync(cancellationToken);

        var hasExistencias = await ObjectExistsAsync(conn, "dbo.SAGMovilExistencias", cancellationToken);
        if (!hasExistencias)
            return db.Productos.AsNoTracking();

        var hasLotes = await ObjectExistsAsync(conn, "dbo.SAGMovilExistenciasLote", cancellationToken);

        var sql = hasLotes
            ? @"
SELECT
    CONVERT(uniqueidentifier, HASHBYTES('MD5', RTRIM(LTRIM(e.CodProducto)) + '_' + RTRIM(LTRIM(ISNULL(e.Bodega, 'CENTRAL'))))) AS id,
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
    CONVERT(bit, 1)                                                             AS activo,
    SYSUTCDATETIME()                                                            AS created_at
FROM dbo.SAGMovilExistencias e
OUTER APPLY (
    SELECT TOP 1 LOTNUMBR, FechaVto
    FROM dbo.SAGMovilExistenciasLote l
    WHERE l.CodProducto = e.CodProducto
      AND l.Bodega = e.Bodega
      AND l.LOTNUMBR IS NOT NULL
      AND RTRIM(LTRIM(l.LOTNUMBR)) <> ''
    ORDER BY l.FechaVto DESC, l.SaldoLote DESC
) l"
            : @"
SELECT
    CONVERT(uniqueidentifier, HASHBYTES('MD5', RTRIM(LTRIM(e.CodProducto)) + '_' + RTRIM(LTRIM(ISNULL(e.Bodega, 'CENTRAL'))))) AS id,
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
    CONVERT(bit, 1)                                                             AS activo,
    SYSUTCDATETIME()                                                            AS created_at
FROM dbo.SAGMovilExistencias e";

        return db.Productos.FromSqlRaw(sql).AsNoTracking();
    }

    private static async Task<bool> ObjectExistsAsync(
        System.Data.Common.DbConnection conn,
        string objectName,
        CancellationToken cancellationToken)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT CASE WHEN OBJECT_ID(@name) IS NOT NULL THEN 1 ELSE 0 END";
        var pName = cmd.CreateParameter();
        pName.ParameterName = "@name";
        pName.Value = objectName;
        cmd.Parameters.Add(pName);
        var obj = await cmd.ExecuteScalarAsync(cancellationToken);
        return obj != null && Convert.ToInt32(obj) == 1;
    }
}
