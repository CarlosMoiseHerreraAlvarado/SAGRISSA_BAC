namespace Sagrisa.Infrastructure.Configuration;

public sealed class PwaStorageSettings
{
    public const string SectionName = "PwaStorage";

    /// <summary>
    /// Cadena de conexión a Azure Storage (Table Storage) o Azurite ("UseDevelopmentStorage=true").
    /// Si está vacía en Development, se usa el store en memoria local.
    /// </summary>
    public string ConnectionString { get; set; } = string.Empty;

    public string TableName { get; set; } = "SagrisaPwaMetadata";

    public bool HasConnectionString => !string.IsNullOrWhiteSpace(ConnectionString);
}
