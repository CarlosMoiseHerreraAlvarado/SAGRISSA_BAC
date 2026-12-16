using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Sagrisa.Application.DTOs.Facturas;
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

    public Task<Cliente?> ObtenerPorCodigoGuatemalaAsync(string codigo, CancellationToken cancellationToken = default)
        => ObtenerPorCodigoDeTablaPaisAsync(codigo, "dbo.ClientesGT", cancellationToken);

    public Task<Cliente?> ObtenerPorCodigoElSalvadorAsync(string codigo, CancellationToken cancellationToken = default)
        => ObtenerPorCodigoDeTablaPaisAsync(codigo, "dbo.ClientesSV", cancellationToken);

    private async Task<Cliente?> ObtenerPorCodigoDeTablaPaisAsync(string codigo, string tabla, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(codigo))
            return null;

        var code = codigo.Trim();
        if (!db.Database.IsSqlServer())
            return await ObtenerPorCodigoAsync(code, cancellationToken);

        var conn = db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync(cancellationToken);

        if (!await SqlObjectMetadataCache.CanSelectAsync(conn, tabla, cancellationToken))
            return await ObtenerPorCodigoAsync(code, cancellationToken);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $@"
SELECT TOP (1)
    RTRIM(LTRIM(c.CodCliente)),
    RTRIM(LTRIM(ISNULL(c.NomCliente, N''))),
    RTRIM(LTRIM(ISNULL(c.Correo, ''))),
    RTRIM(LTRIM(ISNULL(c.Vendedor, '')))
FROM {tabla} c
WHERE RTRIM(LTRIM(c.CodCliente)) = @CodCliente
  AND ISNULL(c.INACTIVE, 0) <> 1
  AND ISNULL(c.HOLD, 0) <> 1;";
        var p = cmd.CreateParameter();
        p.ParameterName = "@CodCliente";
        p.Value = code;
        cmd.Parameters.Add(p);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return null;

        return new Cliente
        {
            CodCliente = reader.GetString(0),
            NomCliente = reader.GetString(1),
            Correo = string.IsNullOrWhiteSpace(reader.GetString(2)) ? null : reader.GetString(2),
            Vendedor = reader.GetString(3)
        };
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
            return true;

        var cliente = await db.Clientes.FirstOrDefaultAsync(x => x.CodCliente == codCliente.Trim(), cancellationToken);
        if (cliente is null) return false;

        cliente.TotalDeuda = Math.Max(0, cliente.TotalDeuda - montoPagado);
        cliente.SaldoCredito = cliente.MontoCredito - cliente.TotalDeuda;
        await db.SaveChangesAsync(cancellationToken);
        _nativeClientesCache = null;
        return true;
    }

    public async Task<ClienteResumenFinancieroDto?> ObtenerResumenFinancieroAsync(string codCliente, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(codCliente)) return null;
        var map = await ObtenerResumenFinancieroPorClientesAsync([codCliente.Trim()], cancellationToken);
        return map.TryGetValue(codCliente.Trim(), out var item) ? item : null;
    }

    public async Task<IReadOnlyDictionary<string, ClienteResumenFinancieroDto>> ObtenerResumenFinancieroPorClientesAsync(
        IReadOnlyCollection<string>? codClientes = null,
        CancellationToken cancellationToken = default)
    {
        var result = new Dictionary<string, ClienteResumenFinancieroDto>(StringComparer.OrdinalIgnoreCase);
        if (!db.Database.IsSqlServer())
            return result;

        var conn = db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync(cancellationToken);

        if (!await SqlObjectMetadataCache.CanSelectAsync(conn, "dbo.SAGSaldosCXCMovilSV", cancellationToken))
            return result;

        var normalized = codClientes?
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => c.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (codClientes is not null && (normalized is null || normalized.Count == 0))
            return result;

        var whereClause = string.Empty;
        if (normalized is { Count: 1 })
            whereClause = "WHERE RTRIM(LTRIM(CodCliente)) = @cli";
        else if (normalized is { Count: > 1 })
            whereClause = "WHERE RTRIM(LTRIM(CodCliente)) IN (SELECT value FROM STRING_SPLIT(@csv, ','))";

        try
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $@"
SELECT
    RTRIM(LTRIM(CodCliente)) AS CodCliente,
    MAX(RTRIM(LTRIM(ISNULL(NomCliente, '')))) AS NomCliente,
    MAX(ISNULL(UltimoPago, 0)) AS UltimoPago,
    MAX(FUltimoPAgo) AS FUltimoPAgo,
    MAX(ISNULL(PDiasPago, 0)) AS PDiasPago,
    MAX(ISNULL(UltimaFactura, 0)) AS UltimaFactura,
    MAX(FUltimaFactura) AS FUltimaFactura,
    MAX(RTRIM(LTRIM(ISNULL(TCredito, '')))) AS TCredito,
    SUM(ISNULL(De0a30Dias, 0)) AS De0a30,
    SUM(ISNULL(De31a60Dias, 0)) AS De31a60,
    SUM(ISNULL(De61a90Dias, 0)) AS De61a90,
    SUM(ISNULL(De91a120Dias, 0)) AS De91a120,
    SUM(ISNULL(MasDe120Dias, 0)) AS Mas120,
    SUM(ISNULL(Saldo, 0)) AS TotalDeuda,
    SUM(CASE WHEN ISNULL(Saldo, 0) > 0 THEN 1 ELSE 0 END) AS FacturasAbiertas
FROM dbo.SAGSaldosCXCMovilSV
{whereClause}
GROUP BY RTRIM(LTRIM(CodCliente));";
            if (normalized is { Count: 1 })
            {
                var p = cmd.CreateParameter();
                p.ParameterName = "@cli";
                p.Value = normalized[0];
                cmd.Parameters.Add(p);
            }
            else if (normalized is { Count: > 1 })
            {
                var p = cmd.CreateParameter();
                p.ParameterName = "@csv";
                p.Value = string.Join(",", normalized);
                cmd.Parameters.Add(p);
            }

            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var code = reader.IsDBNull(0) ? string.Empty : reader.GetString(0).Trim();
                if (string.IsNullOrWhiteSpace(code)) continue;

                var nom = reader.IsDBNull(1) ? code : reader.GetString(1).Trim();
                var ultPago = reader.IsDBNull(2) ? 0m : Convert.ToDecimal(reader.GetValue(2), CultureInfo.InvariantCulture);
                var fUltPago = reader.IsDBNull(3) ? string.Empty : Convert.ToDateTime(reader.GetValue(3), CultureInfo.InvariantCulture).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                var pDias = reader.IsDBNull(4) ? 0 : Convert.ToInt32(reader.GetValue(4), CultureInfo.InvariantCulture);
                var ultFac = reader.IsDBNull(5) ? 0m : Convert.ToDecimal(reader.GetValue(5), CultureInfo.InvariantCulture);
                var fUltFac = reader.IsDBNull(6) ? string.Empty : Convert.ToDateTime(reader.GetValue(6), CultureInfo.InvariantCulture).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                var tCred = reader.IsDBNull(7) ? string.Empty : reader.GetString(7).Trim();
                var diasCred = ParseCreditDays(tCred);

                result[code] = new ClienteResumenFinancieroDto(
                    code,
                    nom,
                    decimal.Round(ultPago, 2, MidpointRounding.AwayFromZero),
                    fUltPago,
                    pDias,
                    decimal.Round(ultFac, 2, MidpointRounding.AwayFromZero),
                    fUltFac,
                    tCred,
                    diasCred,
                    decimal.Round(reader.IsDBNull(8) ? 0m : Convert.ToDecimal(reader.GetValue(8), CultureInfo.InvariantCulture), 2, MidpointRounding.AwayFromZero),
                    decimal.Round(reader.IsDBNull(9) ? 0m : Convert.ToDecimal(reader.GetValue(9), CultureInfo.InvariantCulture), 2, MidpointRounding.AwayFromZero),
                    decimal.Round(reader.IsDBNull(10) ? 0m : Convert.ToDecimal(reader.GetValue(10), CultureInfo.InvariantCulture), 2, MidpointRounding.AwayFromZero),
                    decimal.Round(reader.IsDBNull(11) ? 0m : Convert.ToDecimal(reader.GetValue(11), CultureInfo.InvariantCulture), 2, MidpointRounding.AwayFromZero),
                    decimal.Round(reader.IsDBNull(12) ? 0m : Convert.ToDecimal(reader.GetValue(12), CultureInfo.InvariantCulture), 2, MidpointRounding.AwayFromZero),
                    decimal.Round(reader.IsDBNull(13) ? 0m : Convert.ToDecimal(reader.GetValue(13), CultureInfo.InvariantCulture), 2, MidpointRounding.AwayFromZero),
                    reader.IsDBNull(14) ? 0 : Convert.ToInt32(reader.GetValue(14), CultureInfo.InvariantCulture));
            }
        }
        catch (DbException ex)
        {
            logger?.LogWarning(ex, "No pudo consultarse resumen financiero desde dbo.SAGSaldosCXCMovilSV.");
        }

        return result;
    }

    private static int ParseCreditDays(string? tCredito)
    {
        if (string.IsNullOrWhiteSpace(tCredito)) return 0;
        var m = Regex.Match(tCredito, @"\d+");
        return m.Success && int.TryParse(m.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var days) ? days : 0;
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

            var svSource = await CanSelectAsync(conn, "dbo.ClientesSV", cancellationToken) ? "dbo.ClientesSV" : null;
            var gtSource = await CanSelectAsync(conn, "dbo.ClientesGT", cancellationToken) ? "dbo.ClientesGT" : null;
            if (svSource is null && gtSource is null)
            {
                return Array.Empty<Cliente>();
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

        var svSource = await CanSelectAsync(conn, "dbo.ClientesSV", cancellationToken) ? "dbo.ClientesSV" : null;
        var gtSource = await CanSelectAsync(conn, "dbo.ClientesGT", cancellationToken) ? "dbo.ClientesGT" : null;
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

    private static Task<bool> CanSelectAsync(
        System.Data.Common.DbConnection conn,
        string objectName,
        CancellationToken cancellationToken)
        => SqlObjectMetadataCache.CanSelectAsync(conn, objectName, cancellationToken);
}
