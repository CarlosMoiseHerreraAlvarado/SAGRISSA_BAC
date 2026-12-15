using System.Data;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Sagrisa.Application.Interfaces.Repositories;
using Sagrisa.Domain.Common;
using Sagrisa.Domain.Entities;
using Sagrisa.Infrastructure.Persistence;

namespace Sagrisa.Infrastructure.Repositories.SqlServer;

/// <summary>
/// Repositorio SQL Server de usuarios y clientes sobre dbo.UsuariosMovil, dbo.UsuariosMovil_Nueva y dbo.WS_Cliente.
/// </summary>
public sealed class SqlServerUsuarioRepository(SagrisaDbContext db) : IUsuarioRepository
{
    public async Task<IReadOnlyCollection<Usuario>> ObtenerTodosAsync(CancellationToken cancellationToken = default)
    {
        var nativeUsers = await TryLoadNativeStaffAsync(cancellationToken);
        if (nativeUsers is not null)
        {
            return nativeUsers.OrderBy(x => x.Nombre).ToList();
        }

        return await db.Usuarios.AsNoTracking().OrderBy(x => x.Nombre).ToListAsync(cancellationToken);
    }

    public async Task<PagedResult<Usuario>> ObtenerPaginadoAsync(int pageNumber, int pageSize, string? query, CancellationToken cancellationToken = default)
    {
        var page = Math.Max(1, pageNumber);
        var size = Math.Clamp(pageSize, 1, 200);
        var nativeUsers = await TryLoadNativeStaffAsync(cancellationToken);

        if (nativeUsers is not null)
        {
            IEnumerable<Usuario> filtered = nativeUsers;
            if (!string.IsNullOrWhiteSpace(query))
            {
                var q = query.Trim();
                filtered = filtered.Where(x =>
                    x.Nombre.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    x.Dui.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    (x.CodVendedor != null && x.CodVendedor.Contains(q, StringComparison.OrdinalIgnoreCase)) ||
                    (x.DocPersonal != null && x.DocPersonal.Contains(q, StringComparison.OrdinalIgnoreCase)));
            }

            var ordered = filtered.OrderBy(x => x.Nombre).ToList();
            return new PagedResult<Usuario>
            {
                Items = ordered.Skip((page - 1) * size).Take(size).ToList(),
                PageNumber = page,
                PageSize = size,
                TotalCount = ordered.Count
            };
        }

        var source = db.Usuarios.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(query))
        {
            var value = query.Trim();
            source = source.Where(x =>
                EF.Functions.Like(x.Nombre, $"%{value}%") ||
                EF.Functions.Like(x.Dui, $"%{value}%") ||
                (x.CodVendedor != null && EF.Functions.Like(x.CodVendedor, $"%{value}%")));
        }

        var total = await source.CountAsync(cancellationToken);
        var items = await source.OrderBy(x => x.Nombre)
            .Skip((page - 1) * size)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        return new PagedResult<Usuario>
        {
            Items = items,
            PageNumber = page,
            PageSize = size,
            TotalCount = total
        };
    }

    public async Task<Usuario?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var nativeUsers = await TryLoadNativeStaffAsync(cancellationToken);
        if (nativeUsers is not null)
        {
            var staff = nativeUsers.FirstOrDefault(x => x.Id == id);
            if (staff is not null) return staff;

            return await TryFindNativeClientByIdAsync(id, cancellationToken);
        }

        return await db.Usuarios.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
    }

    public async Task<Usuario?> ObtenerPorCodVendedorAsync(string codVendedor, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(codVendedor)) return null;
        var key = codVendedor.Trim();

        var nativeUsers = await TryLoadNativeStaffAsync(cancellationToken);
        if (nativeUsers is not null)
        {
            var staff = nativeUsers.FirstOrDefault(x =>
                string.Equals(x.CodVendedor, key, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(x.Dui, key, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(x.DocPersonal, key, StringComparison.OrdinalIgnoreCase));
            if (staff is not null) return staff;

            return await TryFindNativeClientAsync(key, cancellationToken);
        }

        return await db.Usuarios.AsNoTracking().FirstOrDefaultAsync(x => x.CodVendedor == key, cancellationToken);
    }

    public async Task<Usuario?> ObtenerPorDuiAsync(string dui, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(dui)) return null;
        var key = dui.Trim();
        var keyDigits = new string(key.Where(char.IsDigit).ToArray());

        var nativeUsers = await TryLoadNativeStaffAsync(cancellationToken);
        if (nativeUsers is not null)
        {
            var staff = nativeUsers.FirstOrDefault(x =>
                string.Equals(x.Dui, key, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(x.CodVendedor, key, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(x.DocPersonal, key, StringComparison.OrdinalIgnoreCase) ||
                (keyDigits.Length >= 8 && (
                    DigitsOnly(x.Dui) == keyDigits ||
                    DigitsOnly(x.DocPersonal) == keyDigits)));
            if (staff is not null) return staff;

            return await TryFindNativeClientAsync(key, cancellationToken);
        }

        return await db.Usuarios.AsNoTracking().FirstOrDefaultAsync(x => x.Dui == key, cancellationToken);
    }

    public async Task<bool> ActualizarPinAsync(Guid id, string pinHash, CancellationToken cancellationToken = default)
    {
        // No sobrescribir las tablas nativas de Movil durante la auto-migración BCrypt en login.
        var nativeUsers = await TryLoadNativeStaffAsync(cancellationToken);
        if (nativeUsers is not null)
        {
            return false;
        }

        var usuario = await db.Usuarios.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (usuario is null) return false;

        usuario.PinHash = pinHash;
        usuario.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<Usuario> CrearAsync(Usuario usuario, CancellationToken cancellationToken = default)
    {
        if (usuario.Id == Guid.Empty) usuario.Id = Guid.NewGuid();
        db.Usuarios.Add(usuario);
        await db.SaveChangesAsync(cancellationToken);
        return usuario;
    }

    private async Task<List<Usuario>?> TryLoadNativeStaffAsync(CancellationToken cancellationToken)
    {
        var conn = db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
        {
            await conn.OpenAsync(cancellationToken);
        }

        var hasNative = await SqlObjectMetadataCache.CanSelectAsync(conn, "dbo.UsuariosMovil", cancellationToken);
        if (!hasNative) return null;
        var hasNativeNueva = await SqlObjectMetadataCache.CanSelectAsync(conn, "dbo.UsuariosMovil_Nueva", cancellationToken);

        var unionNuevaSql = hasNativeNueva ? @"
    UNION ALL

    SELECT
        2 AS SourcePriority,
        LTRIM(RTRIM(Pin)) AS Pin,
        LTRIM(RTRIM(Nombre)) AS Nombre,
        LTRIM(RTRIM(Division)) AS Division,
        LTRIM(RTRIM(Pais)) AS Pais,
        LTRIM(RTRIM(CodVendedor)) AS CodVendedor,
        LTRIM(RTRIM(Cargo)) AS Cargo,
        LTRIM(RTRIM(email)) AS Email,
        LTRIM(RTRIM(Cambiado)) AS Cambiado,
        LTRIM(RTRIM(Dui)) AS Dui,
        LTRIM(RTRIM(DocPersonal)) AS DocPersonal,
        FechaSesion,
        LTRIM(RTRIM(GerenciadoPor)) AS GerenciadoPor,
        LTRIM(RTRIM(SupervisadoPor)) AS SupervisadoPor,
        LTRIM(RTRIM(Rol)) AS Rol
    FROM dbo.UsuariosMovil_Nueva
    WHERE Nombre IS NOT NULL AND LTRIM(RTRIM(Nombre)) <> ''
      AND UPPER(LTRIM(RTRIM(Nombre))) NOT LIKE '%PRUEBA%'
      AND Pin IS NOT NULL AND LTRIM(RTRIM(Pin)) <> ''" : string.Empty;

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $@"
WITH RawStaff AS (
    SELECT
        1 AS SourcePriority,
        LTRIM(RTRIM(Pin)) AS Pin,
        LTRIM(RTRIM(Nombre)) AS Nombre,
        LTRIM(RTRIM(Division)) AS Division,
        LTRIM(RTRIM(Pais)) AS Pais,
        LTRIM(RTRIM(CodVendedor)) AS CodVendedor,
        LTRIM(RTRIM(Cargo)) AS Cargo,
        LTRIM(RTRIM(email)) AS Email,
        LTRIM(RTRIM(Cambiado)) AS Cambiado,
        LTRIM(RTRIM(Dui)) AS Dui,
        LTRIM(RTRIM(DocPersonal)) AS DocPersonal,
        FechaSesion,
        LTRIM(RTRIM(GerenciadoPor)) AS GerenciadoPor,
        LTRIM(RTRIM(SupervisadoPor)) AS SupervisadoPor,
        LTRIM(RTRIM(Rol)) AS Rol
    FROM dbo.UsuariosMovil
    WHERE Nombre IS NOT NULL AND LTRIM(RTRIM(Nombre)) <> ''
      AND Pin IS NOT NULL AND LTRIM(RTRIM(Pin)) <> ''
{unionNuevaSql}
)
SELECT
    Pin, Nombre, Division, Pais, CodVendedor, Cargo, Email, Cambiado,
    Dui, DocPersonal, FechaSesion, GerenciadoPor, SupervisadoPor, Rol, SourcePriority
FROM RawStaff;";

        var candidates = new List<(Usuario User, int RoleRank, int SourcePriority)>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var pin = ReadTrimmed(reader, 0);
            var nombre = ReadTrimmed(reader, 1);
            if (string.IsNullOrWhiteSpace(nombre) || string.IsNullOrWhiteSpace(pin)) continue;

            var division = ReadTrimmed(reader, 2);
            var pais = ReadTrimmed(reader, 3);
            var codVendedor = ReadTrimmed(reader, 4);
            var cargo = ReadTrimmed(reader, 5);
            var email = ReadTrimmed(reader, 6);
            var cambiado = ReadTrimmed(reader, 7) ?? "N";
            var dui = ReadTrimmed(reader, 8);
            var docPersonal = ReadTrimmed(reader, 9);
            var fechaSesion = reader.IsDBNull(10) ? (DateTime?)null : reader.GetDateTime(10);
            var gerenciadoPor = ReadTrimmed(reader, 11);
            var supervisadoPor = ReadTrimmed(reader, 12);
            var rawRol = ReadTrimmed(reader, 13);
            var sourcePriority = reader.GetInt32(14);

            // Descartar registros de prueba explícitos del legado (SVPRUEBA, GTPRUEBA, USUARIO DE PRUEBA)
            if (string.Equals(codVendedor, "SVPRUEBA", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(codVendedor, "GTPRUEBA", StringComparison.OrdinalIgnoreCase) ||
                nombre.Contains("PRUEBA", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var (mappedRole, roleRank) = MapNativeRole(rawRol, cargo);
            var primaryKey = FirstNonEmpty(codVendedor, dui, docPersonal, email, nombre)!;
            var effectiveDui = FirstNonEmpty(dui, docPersonal, codVendedor, primaryKey)!;

            var user = new Usuario
            {
                Id = DeterministicGuid($"staff:{primaryKey.ToUpperInvariant()}"),
                Dui = effectiveDui,
                Pin = pin,
                PinHash = null,
                Nombre = nombre,
                Division = NormalizeDivisionLabel(division),
                Pais = pais,
                CodVendedor = codVendedor,
                Cargo = cargo,
                Email = email,
                Cambiado = cambiado,
                DocPersonal = docPersonal,
                FechaSesion = fechaSesion,
                GerenciadoPor = gerenciadoPor,
                SupervisadoPor = supervisadoPor,
                Rol = mappedRole,
                IsActive = true,
                IsOfflineCapable = string.Equals(mappedRole, "Vendedor", StringComparison.OrdinalIgnoreCase)
            };

            candidates.Add((user, roleRank, sourcePriority));
        }

        // Agrupar por identidad real: priorizar primero el rol jerárquico explícito (DIR > ADM > GTE > SUP > PRO > VEN)
        // y luego la tabla operativa principal UsuariosMovil (SourcePriority = 1) para conservar el PIN vigente.
        var deduplicated = candidates
            .GroupBy(c => (c.User.CodVendedor ?? c.User.Dui).ToUpperInvariant(), StringComparer.OrdinalIgnoreCase)
            .Select(g => g
                .OrderBy(x => x.RoleRank)
                .ThenBy(x => x.SourcePriority)
                .ThenByDescending(x => !string.IsNullOrWhiteSpace(x.User.Dui) && x.User.Dui != x.User.CodVendedor)
                .First().User)
            .ToList();

        return deduplicated;
    }

    public static string BuildNativeClientSelectSql(bool hasSv, bool hasGt, bool filterByIdentifier)
        => BuildNativeClientSelectSql(
            hasSv ? "dbo.TClientes" : null,
            hasGt ? "dbo.TClientesGT" : null,
            filterByIdentifier);

    public static string BuildNativeClientSelectSql(string? svTableName, string? gtTableName, bool filterByIdentifier)
    {
        var joins = new List<string>(2);
        var nameCandidates = new List<string>(4);
        var emailCandidates = new List<string>(3) { "NULLIF(LTRIM(RTRIM(w.Correo)), '')" };

        if (!string.IsNullOrWhiteSpace(gtTableName))
        {
            joins.Add($"LEFT JOIN {gtTableName} gt ON UPPER(LTRIM(RTRIM(w.CodCliente))) LIKE 'GT%' AND LTRIM(RTRIM(gt.CodCliente)) = LTRIM(RTRIM(w.CodCliente))");
            nameCandidates.Add("NULLIF(LTRIM(RTRIM(gt.NomCliente)), '')");
            emailCandidates.Add("NULLIF(LTRIM(RTRIM(gt.Correo)), '')");
        }

        if (!string.IsNullOrWhiteSpace(svTableName))
        {
            joins.Add($"LEFT JOIN {svTableName} sv ON UPPER(LTRIM(RTRIM(w.CodCliente))) NOT LIKE 'GT%' AND LTRIM(RTRIM(sv.CodCliente)) = LTRIM(RTRIM(w.CodCliente))");
            nameCandidates.Add("NULLIF(LTRIM(RTRIM(sv.NomCliente)), '')");
            emailCandidates.Add("NULLIF(LTRIM(RTRIM(sv.Correo)), '')");
        }

        nameCandidates.Add("NULLIF(LTRIM(RTRIM(w.Billing_Name)), '')");
        nameCandidates.Add("LTRIM(RTRIM(w.CodCliente))");

        var nombreExpr = $"COALESCE({string.Join(", ", nameCandidates)})";
        var correoExpr = emailCandidates.Count > 1
            ? $"COALESCE({string.Join(", ", emailCandidates)})"
            : emailCandidates[0];
        var joinSql = joins.Count > 0 ? "\n" + string.Join("\n", joins) : string.Empty;
        var topSql = filterByIdentifier ? "TOP 1 " : string.Empty;
        var idFilterSql = filterByIdentifier
            ? "\n  AND (LTRIM(RTRIM(w.CodCliente)) = @id OR LTRIM(RTRIM(w.Dui)) = @id)"
            : string.Empty;

        return $@"
SELECT {topSql}
    LTRIM(RTRIM(w.CodCliente)) AS CodCliente,
    LTRIM(RTRIM(w.Password)) AS Clave,
    {nombreExpr} AS Nombre,
    {correoExpr} AS Correo,
    LTRIM(RTRIM(ISNULL(w.Dui, w.CodCliente))) AS Dui
FROM dbo.WS_Cliente w{joinSql}
WHERE w.Password IS NOT NULL AND LTRIM(RTRIM(w.Password)) <> ''{idFilterSql};";
    }

    private async Task<Usuario?> TryFindNativeClientAsync(string identifier, CancellationToken cancellationToken)
    {
        var conn = db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
        {
            await conn.OpenAsync(cancellationToken);
        }

        if (!await SqlObjectMetadataCache.CanSelectAsync(conn, "dbo.WS_Cliente", cancellationToken))
            return null;

        var (svTable, gtTable) = await ResolveNativeClientTablesAsync(conn, cancellationToken);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = BuildNativeClientSelectSql(svTable, gtTable, filterByIdentifier: true);
        var p = cmd.CreateParameter();
        p.ParameterName = "@id";
        p.Value = identifier.Trim();
        cmd.Parameters.Add(p);

        System.Data.Common.DbDataReader reader;
        try
        {
            reader = await cmd.ExecuteReaderAsync(cancellationToken);
        }
        catch (System.Data.Common.DbException)
        {
            await using var fallbackCmd = conn.CreateCommand();
            fallbackCmd.CommandText = BuildNativeClientSelectSql((string?)null, (string?)null, filterByIdentifier: true);
            var fp = fallbackCmd.CreateParameter();
            fp.ParameterName = "@id";
            fp.Value = identifier.Trim();
            fallbackCmd.Parameters.Add(fp);
            reader = await fallbackCmd.ExecuteReaderAsync(cancellationToken);
        }
        await using var disposableReader = reader;
        if (!await reader.ReadAsync(cancellationToken)) return null;

        var codCliente = ReadTrimmed(reader, 0);
        var clave = ReadTrimmed(reader, 1);
        if (string.IsNullOrWhiteSpace(codCliente) || string.IsNullOrWhiteSpace(clave)) return null;

        var nombre = ReadTrimmed(reader, 2) ?? codCliente;
        var correo = ReadTrimmed(reader, 3);

        return new Usuario
        {
            Id = DeterministicGuid($"client:{codCliente.ToUpperInvariant()}"),
            Dui = codCliente, // Alinea con TClientes/TClientesGT CodCliente para el alcance propio del Cliente
            Pin = clave,
            PinHash = null,
            Nombre = nombre,
            Pais = codCliente.StartsWith("GT", StringComparison.OrdinalIgnoreCase) ? "GUATEMALA" : "EL SALVADOR",
            CodVendedor = null,
            Cargo = "CLIENTE",
            Email = correo,
            Rol = "Cliente",
            IsActive = true,
            IsOfflineCapable = false
        };
    }

    private async Task<Usuario?> TryFindNativeClientByIdAsync(Guid id, CancellationToken cancellationToken)
    {
        var conn = db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
        {
            await conn.OpenAsync(cancellationToken);
        }

        if (!await SqlObjectMetadataCache.CanSelectAsync(conn, "dbo.WS_Cliente", cancellationToken))
            return null;

        var (svTable, gtTable) = await ResolveNativeClientTablesAsync(conn, cancellationToken);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = BuildNativeClientSelectSql(svTable, gtTable, filterByIdentifier: false);

        System.Data.Common.DbDataReader reader;
        try
        {
            reader = await cmd.ExecuteReaderAsync(cancellationToken);
        }
        catch (System.Data.Common.DbException)
        {
            await using var fallbackCmd = conn.CreateCommand();
            fallbackCmd.CommandText = BuildNativeClientSelectSql((string?)null, (string?)null, filterByIdentifier: false);
            reader = await fallbackCmd.ExecuteReaderAsync(cancellationToken);
        }
        await using var disposableReader = reader;
        while (await reader.ReadAsync(cancellationToken))
        {
            var codCliente = ReadTrimmed(reader, 0);
            var clave = ReadTrimmed(reader, 1);
            if (string.IsNullOrWhiteSpace(codCliente) || string.IsNullOrWhiteSpace(clave)) continue;

            var candidateId = DeterministicGuid($"client:{codCliente.ToUpperInvariant()}");
            if (candidateId != id) continue;

            return new Usuario
            {
                Id = candidateId,
                Dui = codCliente,
                Pin = clave,
                Nombre = ReadTrimmed(reader, 2) ?? codCliente,
                Pais = codCliente.StartsWith("GT", StringComparison.OrdinalIgnoreCase) ? "GUATEMALA" : "EL SALVADOR",
                Cargo = "CLIENTE",
                Email = ReadTrimmed(reader, 3),
                Rol = "Cliente",
                IsActive = true,
                IsOfflineCapable = false
            };
        }

        return null;
    }

    private static async Task<(string? SvTable, string? GtTable)> ResolveNativeClientTablesAsync(
        System.Data.Common.DbConnection conn,
        CancellationToken cancellationToken)
    {
        var svTable = await SqlObjectMetadataCache.CanSelectAsync(conn, "dbo.TClientes", cancellationToken)
            ? "dbo.TClientes"
            : (await SqlObjectMetadataCache.CanSelectAsync(conn, "dbo.ClientesSV", cancellationToken)
                ? "dbo.ClientesSV"
                : null);

        var gtTable = await SqlObjectMetadataCache.CanSelectAsync(conn, "dbo.TClientesGT", cancellationToken)
            ? "dbo.TClientesGT"
            : (await SqlObjectMetadataCache.CanSelectAsync(conn, "dbo.ClientesGT", cancellationToken)
                ? "dbo.ClientesGT"
                : null);

        return (svTable, gtTable);
    }

    private static (string RoleName, int Rank) MapNativeRole(string? rawRol, string? cargo)
    {
        var r = (rawRol ?? string.Empty).Trim().ToUpperInvariant();
        var c = (cargo ?? string.Empty).Trim().ToUpperInvariant();

        if (r is "DIR" or "DIRECTOR")
            return ("Director", 1);
        if (r is "ADM" or "ADMIN")
            return ("Admin", 2);
        if (r is "GTE" or "GERENTE" || c.StartsWith("GTE", StringComparison.Ordinal))
            return ("Gerente", 3);
        if (r is "SUP" or "SUPERVISOR" || c.StartsWith("SUP", StringComparison.Ordinal))
            return ("Supervisor", 4);
        if (r is "PRO" or "PROMOTOR" || c.StartsWith("PROM", StringComparison.Ordinal))
            return ("Promotor", 5);

        return ("Vendedor", 6);
    }

    private static string? NormalizeDivisionLabel(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var upper = raw.Trim().ToUpperInvariant();
        if (upper.StartsWith("AGRI", StringComparison.Ordinal)) return "Agrícola";
        if (upper.StartsWith("VET", StringComparison.Ordinal)) return "Veterinaria";
        if (upper.StartsWith("IND", StringComparison.Ordinal)) return "Industrial";
        if (upper.StartsWith("TAL", StringComparison.Ordinal)) return "Talleres";
        if (upper.StartsWith("PRO", StringComparison.Ordinal)) return "Proyectos";
        return raw.Trim();
    }

    private static string? ReadTrimmed(IDataRecord record, int index)
    {
        if (record.IsDBNull(index)) return null;
        var val = record.GetValue(index)?.ToString()?.Trim();
        return string.IsNullOrWhiteSpace(val) ? null : val;
    }

    private static string DigitsOnly(string? input) =>
        string.IsNullOrWhiteSpace(input) ? string.Empty : new string(input.Where(char.IsDigit).ToArray());

    private static string? FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();

    private static Guid DeterministicGuid(string key)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"sagrisa-native:{key}"));
        Span<byte> bytes = stackalloc byte[16];
        hash.AsSpan(0, 16).CopyTo(bytes);
        return new Guid(bytes);
    }
}
