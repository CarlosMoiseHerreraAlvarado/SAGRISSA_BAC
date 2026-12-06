using System.Data;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Sagrisa.Application.DTOs.Cobros;
using Sagrisa.Application.Interfaces.Repositories;
using Sagrisa.Domain.Common;
using Sagrisa.Domain.Entities;
using Sagrisa.Domain.Enums;
using Sagrisa.Infrastructure.Persistence;

namespace Sagrisa.Infrastructure.Repositories.SqlServer;

public sealed class SqlServerCobroRepository(SagrisaDbContext db) : ICobroRepository
{
    public async Task<IReadOnlyCollection<Cobro>> ObtenerTodosAsync(CancellationToken cancellationToken = default)
        => await db.Cobros.AsNoTracking().OrderByDescending(x => x.CreatedAt).ToListAsync(cancellationToken);

    public async Task<PagedResult<Cobro>> ObtenerPaginadoAsync(int pageNumber, int pageSize, string? codCliente, string? codVendedor, CancellationToken cancellationToken = default)
    {
        var page = Math.Max(1, pageNumber);
        var size = Math.Clamp(pageSize, 1, 200);
        var source = db.Cobros.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(codCliente))
            source = source.Where(x => x.CodCliente == codCliente.Trim());
        if (!string.IsNullOrWhiteSpace(codVendedor))
            source = source.Where(x => x.CodVendedor == codVendedor.Trim());

        var total = await source.CountAsync(cancellationToken);
        var items = await source.OrderByDescending(x => x.CreatedAt)
            .Skip((page - 1) * size)
            .Take(size)
            .ToListAsync(cancellationToken);

        return new PagedResult<Cobro>
        {
            Items = items,
            PageNumber = page,
            PageSize = size,
            TotalCount = total
        };
    }

    public async Task<PagedResult<Cobro>> ObtenerPorClientesAsync(IReadOnlyCollection<string> codClientes, int pageNumber = 1, int pageSize = 50, string? codVendedor = null, CancellationToken cancellationToken = default)
    {
        var page = Math.Max(1, pageNumber);
        var size = Math.Clamp(pageSize, 1, 200);
        if (codClientes is null || codClientes.Count == 0)
        {
            return new PagedResult<Cobro> { Items = [], PageNumber = page, PageSize = size, TotalCount = 0 };
        }

        var normalized = codClientes
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => c.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (normalized.Count == 0)
        {
            return new PagedResult<Cobro> { Items = [], PageNumber = page, PageSize = size, TotalCount = 0 };
        }

        var source = db.Cobros.AsNoTracking().Where(x => normalized.Contains(x.CodCliente));
        if (!string.IsNullOrWhiteSpace(codVendedor))
        {
            source = source.Where(x => x.CodVendedor == codVendedor.Trim());
        }

        var total = await source.CountAsync(cancellationToken);
        var items = await source.OrderByDescending(x => x.CreatedAt)
            .Skip((page - 1) * size)
            .Take(size)
            .ToListAsync(cancellationToken);

        return new PagedResult<Cobro>
        {
            Items = items,
            PageNumber = page,
            PageSize = size,
            TotalCount = total
        };
    }

    public Task<Cobro?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default)
        => db.Cobros.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, cancellationToken);

    public async Task<Cobro?> BuscarDuplicadoAsync(Guid? id, Guid facturaId, string? referencia, CancellationToken cancellationToken = default)
    {
        var refTrim = string.IsNullOrWhiteSpace(referencia) ? null : referencia.Trim();
        if (id.HasValue && refTrim is not null)
        {
            return await db.Cobros.AsNoTracking()
                .FirstOrDefaultAsync(x => x.Id == id.Value || (x.FacturaId == facturaId && x.Referencia == refTrim), cancellationToken);
        }
        if (id.HasValue)
        {
            return await db.Cobros.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id.Value, cancellationToken);
        }
        if (refTrim is not null)
        {
            return await db.Cobros.AsNoTracking().FirstOrDefaultAsync(x => x.FacturaId == facturaId && x.Referencia == refTrim, cancellationToken);
        }
        return null;
    }

    public async Task<Cobro> CrearAsync(Cobro cobro, CancellationToken cancellationToken = default)
    {
        if (cobro.Id == Guid.Empty) cobro.Id = Guid.NewGuid();
        db.Cobros.Add(cobro);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return cobro;
        }
        catch (DbUpdateException)
        {
            db.Entry(cobro).State = EntityState.Detached;
            var existing = await db.Cobros.AsNoTracking().FirstOrDefaultAsync(x =>
                x.Id == cobro.Id || (cobro.Referencia != null && x.FacturaId == cobro.FacturaId && x.Referencia == cobro.Referencia), cancellationToken);
            if (existing is not null) return existing;
            throw;
        }
    }

    public async Task<CalenReciboResult> RegistrarReciboAsync(CalenReciboCommand command, CancellationToken cancellationToken = default)
    {
        var strategy = db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            var existing = await db.Cobros.AsNoTracking().FirstOrDefaultAsync(x => x.Id == command.IdempotencyId, cancellationToken);
            if (existing is not null)
            {
                var corrExistente = ExtractCorrelativo(existing.Referencia) ?? existing.Referencia ?? string.Empty;
                var prefix = string.IsNullOrWhiteSpace(corrExistente) ? null : $"{corrExistente}|";
                var related = prefix is not null
                    ? await db.Cobros.AsNoTracking().Where(x => x.Referencia != null && x.Referencia.StartsWith(prefix)).ToListAsync(cancellationToken)
                    : [existing];
                return new CalenReciboResult(corrExistente, true, related.Count > 0 ? related : [existing]);
            }

            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);

            // Segunda verificación dentro de la transacción para evitar condición de carrera en POST x2 simultáneo
            var insideTxExisting = await db.Cobros.AsNoTracking().FirstOrDefaultAsync(x => x.Id == command.IdempotencyId, cancellationToken);
            if (insideTxExisting is not null)
            {
                await transaction.RollbackAsync(cancellationToken);
                var corrExistente = ExtractCorrelativo(insideTxExisting.Referencia) ?? insideTxExisting.Referencia ?? string.Empty;
                return new CalenReciboResult(corrExistente, true, [insideTxExisting]);
            }

            string correlativo;
            if (db.Database.IsSqlServer())
            {
                var conn = db.Database.GetDbConnection();
                var dbTx = transaction.GetDbTransaction();
                correlativo = await ObtenerYReservarCorrelativoCobroSqlServerAsync(conn, dbTx, cancellationToken);
                await InsertarTablasCalenSqlServerAsync(conn, dbTx, correlativo, command, cancellationToken);
            }
            else
            {
                correlativo = $"CI{DateTime.UtcNow:yyMMddHHmm}";
            }

            var created = new List<Cobro>(command.Lineas.Count);
            var now = DateTime.UtcNow;
            foreach (var linea in command.Lineas)
            {
                var refCompuesta = string.IsNullOrWhiteSpace(linea.CobroItem.Referencia)
                    ? $"{correlativo}|{linea.Identificador}"
                    : $"{correlativo}|{linea.Identificador}|{linea.CobroItem.Referencia}";
                if (refCompuesta.Length > 100) refCompuesta = refCompuesta[..100];

                var cobro = new Cobro
                {
                    Id = linea.CobroItem.CobroId,
                    FacturaId = linea.CobroItem.FacturaId,
                    NumFactura = linea.NumFactura,
                    CodCliente = command.CodCliente,
                    CodVendedor = command.CodVendedor,
                    Monto = linea.MontoAbono,
                    MetodoPago = linea.CobroItem.MetodoPago,
                    Referencia = refCompuesta,
                    ComprobanteUrl = command.ComprobanteRutaPrincipal,
                    FirmaUrl = command.FirmaDataUrlPrincipal,
                    Status = PaymentStatus.Pending,
                    Notas = command.Observaciones,
                    CreatedAt = now
                };
                db.Cobros.Add(cobro);
                created.Add(cobro);
            }

            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new CalenReciboResult(correlativo, false, created);
        });
    }

    public async Task<Cobro?> AplicarAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var strategy = db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            var cobro = await db.Cobros.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
            if (cobro is null)
            {
                await transaction.RollbackAsync(cancellationToken);
                return null;
            }
            if (cobro.Status == PaymentStatus.Applied)
            {
                await transaction.CommitAsync(cancellationToken);
                return cobro;
            }

            var factura = await db.Facturas.FirstOrDefaultAsync(x => x.Id == cobro.FacturaId, cancellationToken);
            if (factura is null || cobro.Monto <= 0 || cobro.Monto > factura.Saldo)
            {
                await transaction.RollbackAsync(cancellationToken);
                return null;
            }

            factura.Saldo -= cobro.Monto;
            factura.Status = factura.Saldo == 0 ? InvoiceStatus.Paid : InvoiceStatus.Partial;
            var cliente = await db.Clientes.FirstOrDefaultAsync(x => x.CodCliente == cobro.CodCliente, cancellationToken);
            if (cliente is not null)
            {
                cliente.TotalDeuda = Math.Max(0, cliente.TotalDeuda - cobro.Monto);
                cliente.SaldoCredito = cliente.MontoCredito - cliente.TotalDeuda;
            }
            cobro.Status = PaymentStatus.Applied;
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return cobro;
        });
    }

    public async Task<bool> ActualizarEstadoAsync(Guid id, PaymentStatus status, CancellationToken cancellationToken = default)
    {
        var cobro = await db.Cobros.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (cobro is null) return false;
        cobro.Status = status;
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    private static async Task<string> ObtenerYReservarCorrelativoCobroSqlServerAsync(
        System.Data.Common.DbConnection conn,
        System.Data.Common.DbTransaction dbTx,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = dbTx;
        cmd.CommandText = @"
IF OBJECT_ID('dbo.CorrelativosApp', 'U') IS NOT NULL
BEGIN
    DECLARE @raw varchar(50);
    SELECT @raw = Correlativo
    FROM dbo.CorrelativosApp WITH (UPDLOCK, HOLDLOCK)
    WHERE App = 'Planeador';

    DECLARE @num int = TRY_CONVERT(int, REPLACE(UPPER(ISNULL(@raw, '')), 'CI', ''));

    IF OBJECT_ID('dbo.CalenReportCobros', 'U') IS NOT NULL
    BEGIN
        DECLARE @maxExistente int;
        SELECT @maxExistente = MAX(TRY_CONVERT(int, SUBSTRING(Correlativo, 3, 20)))
        FROM dbo.CalenReportCobros WITH (UPDLOCK, HOLDLOCK)
        WHERE Correlativo LIKE 'CI[0-9]%';

        IF @num IS NULL OR (@maxExistente IS NOT NULL AND @num <= @maxExistente)
            SET @num = ISNULL(@maxExistente, 3857) + 1;
    END
    ELSE IF @num IS NULL OR @num <= 0
    BEGIN
        SET @num = 1;
    END

    DECLARE @assigned varchar(50) = 'CI' + RIGHT('000000' + CONVERT(varchar(20), @num), 6);
    DECLARE @nextFormatted varchar(50) = 'CI' + RIGHT('000000' + CONVERT(varchar(20), @num + 1), 6);

    IF EXISTS (SELECT 1 FROM dbo.CorrelativosApp WHERE App = 'Planeador')
        UPDATE dbo.CorrelativosApp SET Correlativo = @nextFormatted WHERE App = 'Planeador';
    ELSE
        INSERT INTO dbo.CorrelativosApp (Correlativo, App) VALUES (@nextFormatted, 'Planeador');

    SELECT @assigned;
END
ELSE
BEGIN
    SELECT 'CI' + FORMAT(GETUTCDATE(), 'yyMMddHHmm');
END";
        var scalar = await cmd.ExecuteScalarAsync(cancellationToken);
        return scalar?.ToString() ?? $"CI{DateTime.UtcNow:yyMMddHHmm}";
    }

    private static async Task InsertarTablasCalenSqlServerAsync(
        System.Data.Common.DbConnection conn,
        System.Data.Common.DbTransaction dbTx,
        string correlativo,
        CalenReciboCommand command,
        CancellationToken cancellationToken)
    {
        var montoTexto = command.MontoTotal.ToString("0.##", CultureInfo.InvariantCulture);
        if (montoTexto.Length > 10)
        {
            montoTexto = decimal.Round(command.MontoTotal, 0, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture);
            if (montoTexto.Length > 10) montoTexto = montoTexto[..10];
        }

        await using (var cmdCobro = conn.CreateCommand())
        {
            cmdCobro.Transaction = dbTx;
            cmdCobro.CommandText = @"
IF OBJECT_ID('dbo.CalenReportCobros', 'U') IS NOT NULL
BEGIN
    INSERT INTO dbo.CalenReportCobros (
        Correlativo, NombreCliente, CodigoCliente, Fecha, Montototal, MontoLetras,
        Estado, Observaciones, CodigoVendedor, Firma, Latitud, Longitud,
        FirmaVendedor, Macro, Correo, CodigoMot
    )
    VALUES (
        @Correlativo, @NombreCliente, @CodigoCliente, CAST(GETUTCDATE() AS date), @MontoTotal, @MontoLetras,
        'Pendiente', @Observaciones, @CodigoVendedor, @Firma, @Latitud, @Longitud,
        @FirmaVendedor, NULL, @Correo, NULL
    );
END";
            AddParam(cmdCobro, "@Correlativo", Truncate(correlativo, 50));
            AddParam(cmdCobro, "@NombreCliente", Truncate(command.NombreCliente, 100));
            AddParam(cmdCobro, "@CodigoCliente", Truncate(command.CodCliente, 50));
            AddParam(cmdCobro, "@MontoTotal", montoTexto);
            AddParam(cmdCobro, "@MontoLetras", Truncate(command.MontoLetras, 500));
            AddParam(cmdCobro, "@Observaciones", TruncateOrNull(command.Observaciones, 500));
            AddParam(cmdCobro, "@CodigoVendedor", Truncate(command.CodVendedor, 50));
            AddBinaryParam(cmdCobro, "@Firma", command.FirmaClienteBytes);
            AddParam(cmdCobro, "@Latitud", TruncateOrNull(command.Latitud, 50));
            AddParam(cmdCobro, "@Longitud", TruncateOrNull(command.Longitud, 50));
            AddBinaryParam(cmdCobro, "@FirmaVendedor", command.FirmaVendedorBytes);
            AddParam(cmdCobro, "@Correo", TruncateOrNull(command.Correo, 150));
            await cmdCobro.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var linea in command.Lineas)
        {
            await using var cmdFac = conn.CreateCommand();
            cmdFac.Transaction = dbTx;
            cmdFac.CommandText = @"
IF OBJECT_ID('dbo.CalenReportFacturas', 'U') IS NOT NULL
BEGIN
    INSERT INTO dbo.CalenReportFacturas (
        Correlativo, Factura, CodigoCliente, SaldoI, MontoAbono, SaldoFactura,
        Banco, Estado, Tipo, Posicion, NCheque, BancoEnvio, Identificador, NTarjeta
    )
    VALUES (
        @Correlativo, @Factura, @CodigoCliente, @SaldoI, @MontoAbono, @SaldoFactura,
        @Banco, 'Pendiente', @Tipo, NULL, NULL, NULL, @Identificador, NULL
    );
END";
            AddParam(cmdFac, "@Correlativo", Truncate(correlativo, 50));
            AddParam(cmdFac, "@Factura", Truncate(linea.NumFactura, 100));
            AddParam(cmdFac, "@CodigoCliente", Truncate(command.CodCliente, 50));
            AddDecimalParam(cmdFac, "@SaldoI", linea.SaldoInicial);
            AddDecimalParam(cmdFac, "@MontoAbono", linea.MontoAbono);
            AddDecimalParam(cmdFac, "@SaldoFactura", linea.SaldoFinal);
            AddParam(cmdFac, "@Banco", TruncateOrNull(linea.Banco, 25));
            AddParam(cmdFac, "@Tipo", Truncate(linea.TipoPagoNombre, 50));
            AddParam(cmdFac, "@Identificador", Truncate(linea.Identificador, 100));
            await cmdFac.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var evi in command.Evidencias)
        {
            await using var cmdEvi = conn.CreateCommand();
            cmdEvi.Transaction = dbTx;
            cmdEvi.CommandText = @"
IF OBJECT_ID('dbo.CalenlEvidenciaCobrosFactura', 'U') IS NOT NULL
BEGIN
    INSERT INTO dbo.CalenlEvidenciaCobrosFactura (Correlativo, RutaEvidencia, IdentificadorPago)
    VALUES (@Correlativo, @RutaEvidencia, @IdentificadorPago);
END";
            AddParam(cmdEvi, "@Correlativo", Truncate(correlativo, 50));
            AddParam(cmdEvi, "@RutaEvidencia", Truncate(evi.RutaEvidencia, 500));
            AddParam(cmdEvi, "@IdentificadorPago", Truncate(evi.IdentificadorPago, 50));
            await cmdEvi.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static void AddParam(System.Data.Common.DbCommand cmd, string name, object? value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.Value = value ?? DBNull.Value;
        cmd.Parameters.Add(p);
    }

    private static void AddDecimalParam(System.Data.Common.DbCommand cmd, string name, decimal value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.DbType = DbType.Decimal;
        p.Value = decimal.Round(value, 2, MidpointRounding.AwayFromZero);
        cmd.Parameters.Add(p);
    }

    private static void AddBinaryParam(System.Data.Common.DbCommand cmd, string name, byte[]? value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.DbType = DbType.Binary;
        p.Value = value is { Length: > 0 } ? value : DBNull.Value;
        cmd.Parameters.Add(p);
    }

    private static string Truncate(string value, int maxLen) =>
        value.Length <= maxLen ? value : value[..maxLen];

    private static string? TruncateOrNull(string? value, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        return trimmed.Length <= maxLen ? trimmed : trimmed[..maxLen];
    }

    private static string? ExtractCorrelativo(string? referencia)
    {
        if (string.IsNullOrWhiteSpace(referencia)) return null;
        var idx = referencia.IndexOf('|');
        return idx > 0 ? referencia[..idx].Trim() : null;
    }
}

