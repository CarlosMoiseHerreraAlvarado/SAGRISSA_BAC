namespace Sagrisa.Infrastructure.Configuration;

public sealed class MicrosoftGraphSettings
{
    public const string SectionName = "MicrosoftGraph";

    public bool Enabled { get; set; } = false;

    public string TenantId { get; set; } = string.Empty;
    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;

    public string SenderEmail { get; set; } = "iabot@sagrisa.com";

    public string AuthorityBaseUrl { get; set; } = "https://login.microsoftonline.com";

    public string GraphBaseUrl { get; set; } = "https://graph.microsoft.com";

    public string[] EnabledCountries { get; set; } = ["GUATEMALA", "EL SALVADOR"];

    public string[] BccRecipients { get; set; } = [];

    public int PollIntervalSeconds { get; set; } = 30;
    public int BatchSize { get; set; } = 25;

    public int? MinimumPendingId { get; set; }
    public DateTime? MinimumFechaRegistro { get; set; }

    public bool HasCredentials =>
        !string.IsNullOrWhiteSpace(TenantId) &&
        !string.IsNullOrWhiteSpace(ClientId) &&
        !string.IsNullOrWhiteSpace(ClientSecret) &&
        !string.IsNullOrWhiteSpace(SenderEmail);
}
