using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Sagrisa.Application.Interfaces.Services;
using Sagrisa.Infrastructure.Configuration;

namespace Sagrisa.Infrastructure.Services;

public sealed class MicrosoftGraphEmailSender : IGraphEmailSender
{
    private readonly HttpClient _httpClient;
    private readonly MicrosoftGraphSettings _settings;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);

    private string? _cachedToken;
    private DateTimeOffset _tokenExpiresAt = DateTimeOffset.MinValue;

    public MicrosoftGraphEmailSender(HttpClient httpClient, IOptions<MicrosoftGraphSettings> options)
    {
        _httpClient = httpClient;
        _settings = options.Value;
    }

    public async Task SendHtmlEmailAsync(
        string toEmail,
        IReadOnlyCollection<string> bccEmails,
        string subject,
        string htmlBody,
        CancellationToken cancellationToken = default)
    {
        if (!_settings.HasCredentials)
            throw new InvalidOperationException("Credenciales de Microsoft Graph (TenantId, ClientId, ClientSecret, SenderEmail) no configuradas.");

        if (string.IsNullOrWhiteSpace(toEmail))
            throw new ArgumentException("El correo destinatario es obligatorio.", nameof(toEmail));

        var accessToken = await GetAccessTokenAsync(cancellationToken);

        var toList = SplitEmails(toEmail)
            .Select(email => new { emailAddress = new { address = email } })
            .ToArray();

        if (toList.Length == 0)
            throw new ArgumentException("No se encontró un correo destinatario válido.", nameof(toEmail));

        var bccList = (bccEmails ?? [])
            .SelectMany(SplitEmails)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(email => new { emailAddress = new { address = email } })
            .ToArray();

        var payload = new
        {
            message = new
            {
                subject,
                body = new
                {
                    contentType = "HTML",
                    content = htmlBody
                },
                toRecipients = toList,
                bccRecipients = bccList
            },
            saveToSentItems = false
        };

        var graphBase = string.IsNullOrWhiteSpace(_settings.GraphBaseUrl)
            ? "https://graph.microsoft.com"
            : _settings.GraphBaseUrl.Trim().TrimEnd('/');
        var endpoint = $"{graphBase}/v1.0/users/{Uri.EscapeDataString(_settings.SenderEmail.Trim())}/sendMail";
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            var snippet = body.Length > 300 ? body[..300] : body;
            throw new InvalidOperationException($"Microsoft Graph sendMail falló ({(int)response.StatusCode}): {snippet}");
        }
    }

    private async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken)
    {
        if (!string.IsNullOrEmpty(_cachedToken) && DateTimeOffset.UtcNow < _tokenExpiresAt)
            return _cachedToken;

        await _tokenLock.WaitAsync(cancellationToken);
        try
        {
            if (!string.IsNullOrEmpty(_cachedToken) && DateTimeOffset.UtcNow < _tokenExpiresAt)
                return _cachedToken;

            var authorityBase = string.IsNullOrWhiteSpace(_settings.AuthorityBaseUrl)
                ? "https://login.microsoftonline.com"
                : _settings.AuthorityBaseUrl.Trim().TrimEnd('/');
            var tokenEndpoint = $"{authorityBase}/{Uri.EscapeDataString(_settings.TenantId.Trim())}/oauth2/v2.0/token";
            using var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = _settings.ClientId.Trim(),
                ["client_secret"] = _settings.ClientSecret,
                ["scope"] = "https://graph.microsoft.com/.default",
                ["grant_type"] = "client_credentials"
            });

            using var response = await _httpClient.PostAsync(tokenEndpoint, form, cancellationToken);
            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException($"Error al autenticar con Microsoft Entra ID ({(int)response.StatusCode}).");
            }

            using var doc = JsonDocument.Parse(content);
            var token = doc.RootElement.GetProperty("access_token").GetString();
            var expiresIn = doc.RootElement.TryGetProperty("expires_in", out var expEl) && expEl.TryGetInt32(out var secs)
                ? secs
                : 3500;

            if (string.IsNullOrWhiteSpace(token))
                throw new InvalidOperationException("Microsoft Entra ID devolvió un access_token vacío.");

            _cachedToken = token;
            _tokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(Math.Max(60, expiresIn - 120));
            return _cachedToken;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private static IEnumerable<string> SplitEmails(string raw) =>
        raw.Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
           .Where(x => x.Contains('@'));
}
