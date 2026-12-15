using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Sagrisa.Application.Interfaces.Repositories;
using Sagrisa.Domain.Common;
using Sagrisa.Domain.Entities;
using Sagrisa.Infrastructure.Persistence;

namespace Sagrisa.Infrastructure.Repositories.SqlServer;

public sealed class SqlServerClienteRepository(
    SagrisaDbContext db,
    ILogger<SqlServerClienteRepository>? logger = null) : IClienteRepository
{
    private static readonly TimeSpan NativeClientesCacheTtl = TimeSpan.FromMinutes(2);
    private static readonly SemaphoreSlim NativeClientesLock = new(1, 1);
    private static (string ScopeKey, DateTime ExpiresAtUtc, IReadOnlyList<Cliente> Items)? _nativeClientesCache;

    public async Task<IReadOnlyCollection<Cliente>> ObtenerTodosAsync(CancellationToken cancellationToken = default)
    {
        var native = await TryGetNativeClientesAsync(cancellationToken);
        if (native is not null)
            return native;

        if (db.Database.IsSqlServer())
            return [];

        return await db.Clientes.AsNoTracking().OrderBy(x => x.NomCliente).ToListAsync(cancellationToken);
    }

    public async Task<PagedResult<Cliente>> ObtenerPaginadoAsync(int pageNumber, int pageSize, string? vendedor, string? query, CancellationToken cancellationToken = default)
    {
        var native = await TryGetNativeClientesAsync(cancellationToken);
        if (native is not null)
        {
            IEnumerable<Cliente> filtered = native;
            if (!string.IsNullOrWhiteSpace(vendedor))
            {
                var vend = vendedor.Trim();
                filtered = filtered.Where(x => string.Equals(x.Vendedor, vend, StringComparison.OrdinalIgnoreCase));
            }
            if (!string.IsNullOrWhiteSpace(query))
            {
                var value = query.Trim();
                filtered = filtered.Where(x =>
                    x.NomCliente.Contains(value, StringComparison.OrdinalIgnoreCase) ||
                    x.CodCliente.Contains(value, StringComparison.OrdinalIgnoreCase) ||
                    (x.Ciudad?.Contains(value, StringComparison.OrdinalIgnoreCase) ?? false));
            }
            var matched = filtered.ToList();
            return new PagedResult<Cliente>
            {
                Items = matched.Skip((pageNumber - 1) * pageSize).Take(pageSize).ToList(),
                PageNumber = pageNumber,
                PageSize = pageSize,
                TotalCount = matched.Count
            };
        }

        if (db.Database.IsSqlServer())
            return new PagedResult<Cliente> { Items = [], PageNumber = pageNumber, PageSize = pageSize, TotalCount = 0 };

        var source = await ObtenerQueryAsync(cancellationToken);
        if (!string.IsNullOrWhiteSpace(vendedor))
            source = source.Where(x => x.Vendedor == vendedor.Trim());

        if (!string.IsNullOrWhiteSpace(query))
        {
            var value = query.Trim();
            source = source.Where(x =>
                EF.Functions.Like(x.NomCliente, $"%{value}%") ||
                EF.Functions.Like(x.CodCliente, $"%{value}%") ||
                (x.Ciudad != null && EF.Functions.Like(x.Ciudad, $"%{value}%")));
        }

        var total = await source.CountAsync(cancellationToken);
        var items = await source.OrderBy(x => x.NomCliente)
            .Skip((pageNumber - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        return new PagedResult<Cliente>
        {
            Items = items,
            PageNumber = pageNumber,
            PageSize = pageSize,
            TotalCount = total
        };
    }

    public async Task<Cliente?> ObtenerPorCodigoAsync(string codigo, CancellationToken cancellationToken = default)
    {
        var code = codigo.Trim();
        var native = await TryGetNativeClientesAsync(cancellationToken);
        if (native is not null)
            return native.FirstOrDefault(x => string.Equals(x.CodCliente, code, StringComparison.OrdinalIgnoreCase));

        if (db.Database.IsSqlServer())
            return null;

        var source = await ObtenerQueryAsync(cancellationToken);
        return await source.FirstOrDefaultAsync(x => x.CodCliente == code, cancellationToken);
    }

    public async Task<IReadOnlyCollection<Cliente>> ObtenerPorVendedorAsync(string codVendedor, CancellationToken cancellationToken = default)
    {
        var vend = codVendedor.Trim();
        var native = await TryGetNativeClientesAsync(cancellationToken);
        if (native is not null)
            return native.Where(x => string.Equals(x.Vendedor, vend, StringComparison.OrdinalIgnoreCase)).ToList();

        if (db.Database.IsSqlServer())
            return [];

        var source = await ObtenerQueryAsync(cancellationToken);
        return await source.Where(x => x.Vendedor == vend)
            .OrderBy(x => x.NomCliente)
            .ToListAsync(cancellationToken);
    }

    public async Task<bool> ActualizarDeudaAsync(string codCliente, decimal montoPagado, CancellationToken cancellationToken = default)
    {
        if (db.Database.IsSqlServer())
        {
            var conn = db.Database.GetDbConnection();
            if (conn.State != ConnectionState.Open)
                await conn.OpenAsync(cancellationToken);

            // En Movil virgen (0% DDL), dbo.clientes no es tabla escribible; Dynamics GP actualiza saldos vía CalenReportCobros.
            if (!await ObjectExistsAsync(conn, "dbo.clientes", "U", cancellationToken))
                return true;
        }

        var cliente = await db.Clientes.FirstOrDefaultAsync(x => x.CodCliente == codCliente.Trim(), cancellationToken);
        if (cliente is null) return false;

        cliente.TotalDeuda = Math.Max(0, cliente.TotalDeuda - montoPagado);
        cliente.SaldoCredito = cliente.MontoCredito - cliente.TotalDeuda;
        await db.SaveChangesAsync(cancellationToken);
        _nativeClientesCache = null;
        return true;
    }

    private async Task<IReadOnlyList<Cliente>?> TryGetNativeClientesAsync(CancellationToken cancellationToken)
    {
        if (!db.Database.IsSqlServer())
            return null;

        var conn = db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync(cancellationToken);

        var scopeKey = $"{conn.DataSource}|{conn.Database}";
        var now = DateTime.UtcNow;
        var cached = _nativeClientesCache;
        if (cached is not null && cached.Value.ScopeKey == scopeKey && cached.Value.ExpiresAtUtc > now)
            return cached.Value.Items;

        await NativeClientesLock.WaitAsync(cancellationToken);
        try
        {
            now = DateTime.UtcNow;
            cached = _nativeClientesCache;
            if (cached is not null && cached.Value.ScopeKey == scopeKey && cached.Value.ExpiresAtUtc > now)
                return cached.Value.Items;

            var svSource = await ResolveSelectableAsync(conn, cancellationToken, "dbo.TClientes", "dbo.ClientesSV");
            var gtSource = await ResolveSelectableAsync(conn, cancellationToken, "dbo.TClientesGT", "dbo.ClientesGT");
            if (svSource is null && gtSource is null)
            {
                return await ObjectExistsAsync(conn, "dbo.clientes", "U", cancellationToken)
                    ? null
                    : Array.Empty<Cliente>();
            }

            var combined = new List<Cliente>();
            var hadFailure = false;

            if (svSource is not null)
            {
                try
                {
                    var svItems = await db.Clientes.FromSqlRaw(BuildNativeClienteSelectSql(svSource, "LPrecios"))
                        .AsNoTracking()
                        .ToListAsync(cancellationToken);
                    combined.AddRange(svItems);
                }
                catch (DbException ex)
                {
                    hadFailure = true;
                    logger?.LogWarning(ex, "No pudo consultarse {ClientSource}; se continúa sin clientes SV.", svSource);
                }
            }

            if (gtSource is not null)
            {
                try
                {
                    var gtItems = await db.Clientes.FromSqlRaw(BuildNativeClienteSelectSql(gtSource, "Lprecios"))
                        .AsNoTracking()
                        .ToListAsync(cancellationToken);
                    combined.AddRange(gtItems);
                }
                catch (DbException ex)
                {
                    hadFailure = true;
                    logger?.LogWarning(ex, "No pudo consultarse {ClientSource}; se continúa sin clientes GT.", gtSource);
                }
            }

            var items = combined.OrderBy(x => x.NomCliente).ToList();
            if (!hadFailure)
                _nativeClientesCache = (scopeKey, DateTime.UtcNow.Add(NativeClientesCacheTtl), items);

            return items;
        }
        finally
        {
            NativeClientesLock.Release();
        }
    }

    private async Task<IQueryable<Cliente>> ObtenerQueryAsync(CancellationToken cancellationToken)
    {
        if (!db.Database.IsSqlServer())
            return db.Clientes.AsNoTracking();

        var conn = db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync(cancellationToken);

        var svSource = await ResolveSelectableAsync(conn, cancellationToken, "dbo.TClientes", "dbo.ClientesSV");
        var gtSource = await ResolveSelectableAsync(conn, cancellationToken, "dbo.TClientesGT", "dbo.ClientesGT");
        if (svSource is null && gtSource is null)
            return db.Clientes.AsNoTracking();

        var parts = new List<string>(2);
        if (svSource is not null)
        {
            parts.Add(BuildNativeClienteSelectSql(svSource, "LPrecios"));
        }

        if (gtSource is not null)
        {
            parts.Add(BuildNativeClienteSelectSql(gtSource, "Lprecios"));
        }

        var sql = string.Join("\nUNION ALL\n", parts);
        return db.Clientes.FromSqlRaw(sql).AsNoTracking();
    }

    private static string BuildNativeClienteSelectSql(string tableName, string lPreciosColumn) => $@"
SELECT
    RTRIM(LTRIM(c.CodCliente))                                               AS cod_cliente,
    CONVERT(uniqueidentifier, HASHBYTES('MD5', RTRIM(LTRIM(c.CodCliente))))  AS profile_id,
    RTRIM(LTRIM(ISNULL(c.NomCliente, '')))                                   AS nom_cliente,
    RTRIM(LTRIM(c.CodCliente))                                               AS dui,
    RTRIM(LTRIM(c.Clase))                                                    AS clase,
    RTRIM(LTRIM(c.Vendedor))                                                 AS vendedor,
    RTRIM(LTRIM(c.Ciudad))                                                   AS ciudad,
    RTRIM(LTRIM(c.Ciudad))                                                   AS direccion,
    CONVERT(nvarchar(50), NULL)                                              AS telefono,
    RTRIM(LTRIM(c.TPago))                                                    AS tpago,
    CONVERT(int, ISNULL(c.INACTIVE, 0))                                      AS inactive,
    CONVERT(int, ISNULL(c.HOLD, 0))                                          AS hold,
    RTRIM(LTRIM(c.{lPreciosColumn}))                                         AS l_precios,
    CONVERT(decimal(18,2), ISNULL(c.MontoCredito, 0))                        AS monto_credito,
    CONVERT(decimal(18,2), ISNULL(c.TotalDeuda, 0))                          AS total_deuda,
    CONVERT(decimal(18,2), ISNULL(c.SaldoCredito, 0))                        AS saldo_credito,
    RTRIM(LTRIM(c.Correo))                                                   AS correo,
    SYSUTCDATETIME()                                                         AS created_at
FROM {tableName} c
WHERE ISNULL(c.INACTIVE, 0) <> 1 AND ISNULL(c.HOLD, 0) <> 1";

    private static async Task<string?> ResolveSelectableAsync(
        System.Data.Common.DbConnection conn,
        CancellationToken cancellationToken,
        params string[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (await SqlObjectMetadataCache.CanSelectAsync(conn, candidate, cancellationToken))
                return candidate;
        }
        return null;
    }

    private static Task<bool> ObjectExistsAsync(
        System.Data.Common.DbConnection conn,
        string objectName,
        string? objectType,
        CancellationToken cancellationToken)
        => SqlObjectMetadataCache.ExistsAsync(conn, objectName, objectType, cancellationToken);
}
