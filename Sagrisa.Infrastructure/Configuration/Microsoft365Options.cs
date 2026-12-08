using System.Net;

namespace Sagrisa.Infrastructure.Configuration;

public sealed class Microsoft365Options
{
    public const string SectionName = "Microsoft365";
    // The Graph REST simple upload endpoint supports files up to 250 MB.
    // Use decimal bytes so the configured limit never exceeds that published ceiling.
    public const long GraphSimpleUploadMaximumSizeBytes = 250_000_000L;
    public static readonly TimeSpan MaximumRequestTimeout = TimeSpan.FromMinutes(10);

    public MicrosoftGraphOptions Graph { get; set; } = new();
    public OutlookOptions Outlook { get; set; } = new();
    public SharePointOptions SharePoint { get; set; } = new();
    public TeamsWorkflowOptions TeamsWorkflow { get; set; } = new();

    public static bool IsValidRequestTimeout(TimeSpan timeout) =>
        timeout > TimeSpan.Zero && timeout <= MaximumRequestTimeout;
}

public sealed class MicrosoftGraphOptions
{
    public bool Enabled { get; set; }
    public string TenantId { get; set; } = string.Empty;
    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(90);
}

public sealed class OutlookOptions
{
    public bool Enabled { get; set; }
    public string SenderUserId { get; set; } = string.Empty;
}

public sealed class SharePointOptions
{
    public bool Enabled { get; set; }
    public string DriveId { get; set; } = string.Empty;
    public long MaximumSimpleUploadSizeBytes { get; set; } =
        Microsoft365Options.GraphSimpleUploadMaximumSizeBytes;
}

public sealed class TeamsWorkflowOptions
{
    public bool Enabled { get; set; }
    public string WorkflowUrl { get; set; } = string.Empty;
    public string[] AllowedHosts { get; set; } = [];
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(90);

    public bool IsAllowedWorkflowUrl(string? workflowUrl)
    {
        if (!Uri.TryCreate(workflowUrl, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps ||
            uri.Port != 443 ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            AllowedHosts is not { Length: > 0 } ||
            AllowedHosts.Any(allowedHost => !IsValidAllowedHost(allowedHost)))
        {
            return false;
        }

        return AllowedHosts.Any(allowedHost =>
            string.Equals(
                uri.IdnHost.TrimEnd('.'),
                allowedHost.Trim().TrimEnd('.'),
                StringComparison.OrdinalIgnoreCase)) == true;
    }

    private static bool IsValidAllowedHost(string? allowedHost)
    {
        if (string.IsNullOrWhiteSpace(allowedHost))
        {
            return false;
        }

        var host = allowedHost.Trim().TrimEnd('.');
        return !host.Contains('*') &&
               Uri.CheckHostName(host) != UriHostNameType.Unknown &&
               !IsLocalOrPrivateHost(host);
    }

    // ponytail: DNS rebinding remains possible; pin validated addresses in ConnectCallback or enforce egress filtering.
    private static bool IsLocalOrPrivateHost(string host)
    {
        if (IPAddress.TryParse(host, out var address))
        {
            if (address.IsIPv4MappedToIPv6)
            {
                address = address.MapToIPv4();
            }

            var bytes = address.GetAddressBytes();
            if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            {
                return bytes[0] is 0 or 10 or 127 ||
                       (bytes[0] == 100 && bytes[1] is >= 64 and <= 127) ||
                       (bytes[0] == 169 && bytes[1] == 254) ||
                       (bytes[0] == 172 && bytes[1] is >= 16 and <= 31) ||
                       (bytes[0] == 192 && bytes[1] == 168) ||
                       bytes[0] >= 224;
            }

            return address.Equals(IPAddress.IPv6Any) ||
                   address.Equals(IPAddress.IPv6Loopback) ||
                   address.IsIPv6LinkLocal ||
                   address.IsIPv6SiteLocal ||
                   address.IsIPv6Multicast ||
                   (bytes[0] & 0xFE) == 0xFC;
        }

        var normalizedHost = host.TrimEnd('.');
        return !normalizedHost.Contains('.') ||
               normalizedHost.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
               normalizedHost.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
               normalizedHost.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ||
               normalizedHost.EndsWith(".internal", StringComparison.OrdinalIgnoreCase) ||
               normalizedHost.EndsWith(".lan", StringComparison.OrdinalIgnoreCase) ||
               normalizedHost.EndsWith(".home.arpa", StringComparison.OrdinalIgnoreCase);
    }
}
