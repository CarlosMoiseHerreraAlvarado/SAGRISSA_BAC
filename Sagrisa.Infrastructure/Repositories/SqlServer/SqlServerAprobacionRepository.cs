using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Sagrisa.Application.Interfaces.Repositories;
using Sagrisa.Application.Interfaces.Services;
using Sagrisa.Domain.Entities;
using Sagrisa.Infrastructure.Persistence;

namespace Sagrisa.Infrastructure.Repositories.SqlServer;

/// <summary>
/// Cola de aprobaciones 0 % DDL en Movil:
/// - Estado operativo en dbo.PedidoEncabezado (estatus = 'Pe' / 'Ap' / 'Re').
/// - Trazabilidad (motivo, detalles, quién decidió, comentario) en IPwaMetadataStore (Azure Table Storage).
/// </summary>
public sealed class SqlServerAprobacionRepository(
    SagrisaDbContext db,
    IPwaMetadataStore metadataStore) : IAprobacionRepository
{
    public async Task<IReadOnlyCollection<Aprobacion>> ObtenerPendientesAsync(CancellationToken cancellationToken = default)
    {
        var storedPending = (await metadataStore.GetPendingApprovalsAsync(cancellationToken))
            .Where(x => !string.IsNullOrWhiteSpace(x.NumPedido))
            .ToDictionary(x => x.NumPedido!.Trim(), StringComparer.OrdinalIgnoreCase);

        if (!db.Database.IsSqlServer())
            return storedPending.Values.OrderByDescending(x => x.CreatedAt).ToList();

        var conn = db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync(cancellationToken);

        if (!await ObjectExistsAsync(conn, "dbo.PedidoEncabezado", cancellationToken))
            return storedPending.Values.OrderByDescending(x => x.CreatedAt).ToList();

        var result = new List<Aprobacion>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
SELECT
    NumPedido,
    RTRIM(ISNULL(CodCliente, '')) AS CodCliente,
    RTRIM(ISNULL(CodVendedor, '')) AS CodVendedor,
    ISNULL(TotalPedido, 0) AS TotalPedido,
    ISNULL(FechHoraInsert, ISNULL(FechaPedido, GETDATE())) AS Fecha
FROM dbo.PedidoEncabezado
WHERE RTRIM(ISNULL(estatus, '')) IN ('Pe', 'PE', 'Pendiente')
ORDER BY ISNULL(FechHoraInsert, FechaPedido) DESC;";

        using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var numStr = Convert.ToDecimal(reader.GetValue(0)).ToString("0", CultureInfo.InvariantCulture);
            if (storedPending.TryGetValue(numStr, out var meta))
            {
                result.Add(meta);
                continue;
            }

            result.Add(new Aprobacion
            {
                Id = CreateDeterministicGuid($"sagrisa-aprob:{numStr}"),
                NumPedido = numStr,
                CodCliente = reader.GetString(1),
                CodVendedor = reader.GetString(2),
                Monto = Convert.ToDecimal(reader.GetValue(3)),
                Motivo = "Pedido pendiente de aprobación",
                Estado = "pending",
                CreatedAt = reader.GetDateTime(4)
            });
        }

        return result;
    }

    public async Task<Aprobacion?> ObtenerPorPedidoAsync(string numPedido, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(numPedido)) return null;
        var numTrim = numPedido.Trim();

        var meta = await metadataStore.GetApprovalByOrderAsync(numTrim, cancellationToken);
        if (meta is not null) return meta;

        var pending = await ObtenerPendientesAsync(cancellationToken);
        return pending.FirstOrDefault(x => string.Equals(x.NumPedido, numTrim, StringComparison.OrdinalIgnoreCase));
    }

    public Task<Aprobacion> CrearAsync(Aprobacion aprobacion, CancellationToken cancellationToken = default)
        => metadataStore.UpsertApprovalAsync(aprobacion, cancellationToken);

    public async Task<bool> DecidirAsync(string numPedido, string estado, Guid? decididoPor, string? comentario, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(numPedido)) return false;
        var numTrim = numPedido.Trim();

        var existing = await metadataStore.GetApprovalByOrderAsync(numTrim, cancellationToken);
        if (existing is null)
        {
            var fromDb = (await ObtenerPendientesAsync(cancellationToken))
                .FirstOrDefault(x => string.Equals(x.NumPedido, numTrim, StringComparison.OrdinalIgnoreCase));
            if (fromDb is null) return false;
            await metadataStore.UpsertApprovalAsync(fromDb, cancellationToken);
        }

        return await metadataStore.DecideApprovalAsync(numTrim, estado, decididoPor, comentario, cancellationToken);
    }

    private static async Task<bool> ObjectExistsAsync(System.Data.Common.DbConnection conn, string objectName, CancellationToken cancellationToken)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT CASE WHEN OBJECT_ID(@name) IS NOT NULL THEN 1 ELSE 0 END";
        var p = cmd.CreateParameter();
        p.ParameterName = "@name";
        p.Value = objectName;
        cmd.Parameters.Add(p);
        var obj = await cmd.ExecuteScalarAsync(cancellationToken);
        return obj != null && Convert.ToInt32(obj) == 1;
    }

    private static Guid CreateDeterministicGuid(string input)
    {
        var hash = MD5.HashData(Encoding.UTF8.GetBytes(input));
        return new Guid(hash);
    }
}
