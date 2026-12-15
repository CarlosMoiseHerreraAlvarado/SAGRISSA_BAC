using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Sagrisa.Application.Interfaces.Repositories;
using Sagrisa.Domain.Entities;
using Sagrisa.Infrastructure.Persistence;

namespace Sagrisa.Infrastructure.Repositories.SqlServer;

public sealed class SqlServerMetaRepository(
    SagrisaDbContext db,
    ILogger<SqlServerMetaRepository>? logger = null) : IMetaRepository
{
    /// <summary>
    /// Degradación controlada (0 % DDL): dbo.metas_comerciales no existe en el Movil virgen de SAGRISA;
    /// cuando no existe retorna colección vacía sin error, ya que las metas reales provienen de
    /// dbo.SAGDetalleVentas, dbo.SAGDetalleVentasGT y dbo.SAGCobrosRegional1 vía ObtenerRendimientoRealAsync.
    /// </summary>
    public async Task<IReadOnlyCollection<MetaComercial>> ObtenerAsync(
        DateTime periodoInicio,
        DateTime periodoFin,
        CancellationToken cancellationToken = default)
    {
        if (db.Database.IsSqlServer())
        {
            var connection = db.Database.GetDbConnection();
            if (connection.State != ConnectionState.Open)
                await connection.OpenAsync(cancellationToken);

            if (!await TableExistsAsync(connection, "dbo.metas_comerciales", cancellationToken))
                return [];
        }

        return await db.MetasComerciales.AsNoTracking()
            .Where(x => x.PeriodoInicio >= periodoInicio.Date && x.PeriodoFin <= periodoFin.Date)
            .OrderBy(x => x.DivisionCodigo)
            .ThenBy(x => x.VendedorCodigo)
            .ToListAsync(cancellationToken);
    }

    public async Task<RendimientoRealResultado> ObtenerRendimientoRealAsync(
        int ano,
        int mesInicio,
        int mesFin,
        IReadOnlyCollection<string>? codVendedores = null,
        CancellationToken cancellationToken = default)
    {
        if (!db.Database.IsSqlServer())
            return RendimientoRealResultado.Empty;

        var connection = db.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
            await connection.OpenAsync(cancellationToken);

        var filterSet = codVendedores is { Count: > 0 }
            ? codVendedores.Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => x.Trim())
                .ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;
        var singleSeller = filterSet is { Count: 1 } ? filterSet.First() : null;

        var ventas = new List<VentaMetaMensual>();
        var cobros = new List<CobroMetaMensual>();

        // 1. El Salvador: dbo.SAGDetalleVentas (USD)
        if (await TableExistsAsync(connection, "dbo.SAGDetalleVentas", cancellationToken))
        {
            var sellerClause = singleSeller is not null ? " AND RTRIM(VENDEDOR) = @SingleSeller" : string.Empty;
            using var cmd = connection.CreateCommand();
            cmd.CommandText = $@"
SELECT RTRIM(ISNULL(VENDEDOR, '')) AS CodVendedor,
       RTRIM(ISNULL(DIVISION, '')) AS DivisionRaw,
       ANO,
       MES,
       SUM(CASE WHEN RTRIM(ISNULL(TIPO, '')) = 'VEN' THEN ISNULL(Monto, 0) ELSE 0 END) AS Ventas,
       SUM(CASE WHEN RTRIM(ISNULL(TIPO, '')) = 'PRE' THEN ISNULL(PRESUPUESTO, 0) ELSE 0 END) AS Presupuesto
FROM dbo.SAGDetalleVentas
WHERE ANO = @Ano AND MES BETWEEN @MesInicio AND @MesFin{sellerClause}
GROUP BY RTRIM(ISNULL(VENDEDOR, '')), RTRIM(ISNULL(DIVISION, '')), ANO, MES;";
            AddParam(cmd, "@Ano", ano);
            AddParam(cmd, "@MesInicio", mesInicio);
            AddParam(cmd, "@MesFin", mesFin);
            if (singleSeller is not null) AddParam(cmd, "@SingleSeller", singleSeller);

            using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var seller = reader.GetString(0).Trim();
                if (filterSet is not null && !filterSet.Contains(seller)) continue;
                var divCode = MapDivisionCode(reader.GetString(1));
                ventas.Add(new VentaMetaMensual(
                    "SV", "USD", seller, divCode,
                    Convert.ToInt32(reader.GetValue(2)),
                    Convert.ToInt32(reader.GetValue(3)),
                    Convert.ToDecimal(reader.GetValue(4)),
                    Convert.ToDecimal(reader.GetValue(5))));
            }
        }

        // 2. Guatemala: dbo.SAGDetalleVentasGT (GTQ)
        if (await TableExistsAsync(connection, "dbo.SAGDetalleVentasGT", cancellationToken))
        {
            var sellerClause = singleSeller is not null ? " AND RTRIM(Vendedor) = @SingleSeller" : string.Empty;
            using var cmd = connection.CreateCommand();
            cmd.CommandText = $@"
SELECT RTRIM(ISNULL(Vendedor, '')) AS CodVendedor,
       RTRIM(ISNULL(DIVISION, '')) AS DivisionRaw,
       ANO,
       MES,
       SUM(CASE WHEN RTRIM(ISNULL(TIPO, '')) = 'VEN' THEN ISNULL(MONTO, 0) ELSE 0 END) AS Ventas,
       SUM(CASE WHEN RTRIM(ISNULL(TIPO, '')) = 'PRE' THEN ISNULL(PRESUPUESTO, 0) ELSE 0 END) AS Presupuesto
FROM dbo.SAGDetalleVentasGT
WHERE ANO = @Ano AND MES BETWEEN @MesInicio AND @MesFin{sellerClause}
GROUP BY RTRIM(ISNULL(Vendedor, '')), RTRIM(ISNULL(DIVISION, '')), ANO, MES;";
            AddParam(cmd, "@Ano", ano);
            AddParam(cmd, "@MesInicio", mesInicio);
            AddParam(cmd, "@MesFin", mesFin);
            if (singleSeller is not null) AddParam(cmd, "@SingleSeller", singleSeller);

            using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var seller = reader.GetString(0).Trim();
                if (filterSet is not null && !filterSet.Contains(seller)) continue;
                var divCode = MapDivisionCode(reader.GetString(1));
                ventas.Add(new VentaMetaMensual(
                    "GT", "GTQ", seller, divCode,
                    Convert.ToInt32(reader.GetValue(2)),
                    Convert.ToInt32(reader.GetValue(3)),
                    Convert.ToDecimal(reader.GetValue(4)),
                    Convert.ToDecimal(reader.GetValue(5))));
            }
        }

        // 3. Cobros Regionales: dbo.SAGCobrosRegional1 (degradación controlada si la vista tiene referencias externas rotas)
        if (await TableExistsAsync(connection, "dbo.SAGCobrosRegional1", cancellationToken))
        {
            try
            {
                var sellerClause = singleSeller is not null ? " AND RTRIM(IDVENDOR) = @SingleSeller" : string.Empty;
                using var cmd = connection.CreateCommand();
                cmd.CommandText = $@"
SELECT RTRIM(ISNULL(Pais, 'GT')) AS Pais,
       RTRIM(ISNULL(IDVENDOR, '')) AS CodVendedor,
       [YEAR] AS Ano,
       NUMMES AS Mes,
       SUM(ISNULL(TotalCobrado, 0)) AS Cobros,
       SUM(ISNULL(Presupuesto, 0)) AS PresupuestoCobros
FROM dbo.SAGCobrosRegional1
WHERE [YEAR] = @Ano AND NUMMES BETWEEN @MesInicio AND @MesFin{sellerClause}
GROUP BY RTRIM(ISNULL(Pais, 'GT')), RTRIM(ISNULL(IDVENDOR, '')), [YEAR], NUMMES;";
                AddParam(cmd, "@Ano", ano);
                AddParam(cmd, "@MesInicio", mesInicio);
                AddParam(cmd, "@MesFin", mesFin);
                if (singleSeller is not null) AddParam(cmd, "@SingleSeller", singleSeller);

                using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    var pais = reader.GetString(0).Trim().ToUpperInvariant();
                    var seller = reader.GetString(1).Trim();
                    if (filterSet is not null && !filterSet.Contains(seller)) continue;
                    var moneda = pais.StartsWith("GT") ? "GTQ" : "USD";
                    cobros.Add(new CobroMetaMensual(
                        pais.StartsWith("GT") ? "GT" : "SV",
                        moneda,
                        seller,
                        Convert.ToInt32(reader.GetValue(2)),
                        Convert.ToInt32(reader.GetValue(3)),
                        Convert.ToDecimal(reader.GetValue(4)),
                        Convert.ToDecimal(reader.GetValue(5))));
                }
            }
            catch (DbException ex)
            {
                logger?.LogWarning(ex, "dbo.SAGCobrosRegional1 no pudo consultarse por dependencias rotas; se continúa sin metas de cobro regionales.");
            }
        }

        return new RendimientoRealResultado(ventas, cobros);
    }

    private static string MapDivisionCode(string? raw)
    {
        var code = (raw ?? string.Empty).Trim().ToUpperInvariant();
        return code switch
        {
            "A" or "AGR" => "AGR",
            "V" or "VET" => "VET",
            "I" or "IND" => "IND",
            "P" or "PRO" => "PRO",
            "T" or "TAL" => "TAL",
            "C" or "COM" => "COM",
            _ => string.IsNullOrWhiteSpace(code) ? "AGR" : code
        };
    }

    private static Task<bool> TableExistsAsync(System.Data.Common.DbConnection connection, string tableName, CancellationToken cancellationToken)
        => SqlObjectMetadataCache.ExistsAsync(connection, tableName, null, cancellationToken);

    private static void AddParam(System.Data.Common.DbCommand cmd, string name, object? value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.Value = value ?? DBNull.Value;
        cmd.Parameters.Add(p);
    }
}
