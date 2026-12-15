using System.Collections.Concurrent;
using System.Data.Common;

namespace Sagrisa.Infrastructure.Repositories.SqlServer;

/// <summary>
/// Caché por proceso de verificaciones OBJECT_ID(...) en SQL Server, particionada por (DataSource, Database, ObjectName, ObjectType).
/// Evita 2 a 4 roundtrips SQL repetitivos por cada petición HTTP sobre el esquema estable de Movil.
/// </summary>
internal static class SqlObjectMetadataCache
{
    private static readonly ConcurrentDictionary<string, bool> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, DateTime> DeniedCooldowns = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan DeniedCooldownWindow = TimeSpan.FromSeconds(15);

    public static async Task<bool> ExistsAsync(
        DbConnection conn,
        string objectName,
        string? objectType,
        CancellationToken cancellationToken,
        DbTransaction? tx = null)
    {
        var key = $"{conn.DataSource}|{conn.Database}|{objectName.Trim()}|{(objectType ?? "*").Trim()}";
        if (Cache.TryGetValue(key, out var cached))
            return cached;

        using var cmd = conn.CreateCommand();
        if (tx is not null) cmd.Transaction = tx;
        cmd.CommandText = string.IsNullOrWhiteSpace(objectType)
            ? "SELECT CASE WHEN OBJECT_ID(@name) IS NOT NULL THEN 1 ELSE 0 END"
            : "SELECT CASE WHEN OBJECT_ID(@name, @type) IS NOT NULL THEN 1 ELSE 0 END";

        var pName = cmd.CreateParameter();
        pName.ParameterName = "@name";
        pName.Value = objectName;
        cmd.Parameters.Add(pName);

        if (!string.IsNullOrWhiteSpace(objectType))
        {
            var pType = cmd.CreateParameter();
            pType.ParameterName = "@type";
            pType.Value = objectType;
            cmd.Parameters.Add(pType);
        }

        var obj = await cmd.ExecuteScalarAsync(cancellationToken);
        var exists = obj != null && Convert.ToInt32(obj) == 1;
        Cache[key] = exists;
        return exists;
    }

    public static async Task<bool> ColumnExistsAsync(
        DbConnection conn,
        string objectName,
        string columnName,
        CancellationToken cancellationToken,
        DbTransaction? tx = null)
    {
        var key = $"COL|{conn.DataSource}|{conn.Database}|{objectName.Trim()}|{columnName.Trim()}";
        if (Cache.TryGetValue(key, out var cached))
            return cached;

        using var cmd = conn.CreateCommand();
        if (tx is not null) cmd.Transaction = tx;
        cmd.CommandText = "SELECT CASE WHEN COL_LENGTH(@obj, @col) IS NOT NULL THEN 1 ELSE 0 END";

        var pObj = cmd.CreateParameter();
        pObj.ParameterName = "@obj";
        pObj.Value = objectName;
        cmd.Parameters.Add(pObj);

        var pCol = cmd.CreateParameter();
        pCol.ParameterName = "@col";
        pCol.Value = columnName;
        cmd.Parameters.Add(pCol);

        var obj = await cmd.ExecuteScalarAsync(cancellationToken);
        var exists = obj != null && Convert.ToInt32(obj) == 1;
        Cache[key] = exists;
        return exists;
    }

    public static async Task<bool> CanSelectAsync(
        DbConnection conn,
        string objectName,
        CancellationToken cancellationToken,
        DbTransaction? tx = null)
    {
        var key = $"SEL|{conn.DataSource}|{conn.Database}|{objectName.Trim()}";
        if (Cache.TryGetValue(key, out var cachedAllowed) && cachedAllowed)
            return true;

        if (DeniedCooldowns.TryGetValue(key, out var retryAtUtc) && DateTime.UtcNow < retryAtUtc)
            return false;

        using var cmd = conn.CreateCommand();
        if (tx is not null) cmd.Transaction = tx;
        cmd.CommandText = "SELECT CASE WHEN OBJECT_ID(@name) IS NOT NULL AND HAS_PERMS_BY_NAME(@name, 'OBJECT', 'SELECT') = 1 THEN 1 ELSE 0 END";

        var pName = cmd.CreateParameter();
        pName.ParameterName = "@name";
        pName.Value = objectName;
        cmd.Parameters.Add(pName);

        var obj = await cmd.ExecuteScalarAsync(cancellationToken);
        var canSelect = obj != null && Convert.ToInt32(obj) == 1;
        if (canSelect)
        {
            DeniedCooldowns.TryRemove(key, out _);
            Cache[key] = true;
            return true;
        }

        DeniedCooldowns[key] = DateTime.UtcNow.Add(DeniedCooldownWindow);
        return false;
    }

    public static void Clear()
    {
        Cache.Clear();
        DeniedCooldowns.Clear();
    }
}
