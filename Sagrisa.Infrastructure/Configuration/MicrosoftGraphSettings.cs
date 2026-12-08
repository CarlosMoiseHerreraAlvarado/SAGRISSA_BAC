namespace Sagrisa.Infrastructure.Configuration;

public sealed class MicrosoftGraphSettings
{
    public const string SectionName = "MicrosoftGraph";

    /// <summary>
    /// Habilita el procesamiento automático en segundo plano de dbo.CorreosPendientes vía Microsoft Graph.
    /// Mantener en false mientras el SQL Agent Job legacy esté activo para evitar correos duplicados.
    /// </summary>
    public bool Enabled { get; set; } = false;

    public string TenantId { get; set; } = string.Empty;
    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;

    /// <summary>
    /// Remitente único autorizado por SAGRISA.
    /// </summary>
    public string SenderEmail { get; set; } = "iabot@sagrisa.com";

    /// <summary>
    /// URL base de Microsoft Entra ID (parametrizable para simulador en QA).
    /// </summary>
    public string AuthorityBaseUrl { get; set; } = "https://login.microsoftonline.com";

    /// <summary>
    /// URL base de Microsoft Graph (parametrizable para simulador en QA).
    /// </summary>
    public string GraphBaseUrl { get; set; } = "https://graph.microsoft.com";

    /// <summary>
    /// Países habilitados para envío real de correo. Los demás se marcan como procesados sin envío,
    /// replicando la regla actual de SAG.ProcesarCorreosPendientes y permitiendo activar otros países sin cambiar código.
    /// </summary>
    public string[] EnabledCountries { get; set; } = ["GUATEMALA"];

    /// <summary>
    /// Copia oculta institucional (BCC) equivalente a SAG.PedidioNuevoCorreo.
    /// </summary>
    public string[] BccRecipients { get; set; } = ["amenjivar@sagrisa.com", "emunoz@sagrisa.com"];

    public int PollIntervalSeconds { get; set; } = 30;
    public int BatchSize { get; set; } = 25;

    public bool HasCredentials =>
        !string.IsNullOrWhiteSpace(TenantId) &&
        !string.IsNullOrWhiteSpace(ClientId) &&
        !string.IsNullOrWhiteSpace(ClientSecret) &&
        !string.IsNullOrWhiteSpace(SenderEmail);
}
