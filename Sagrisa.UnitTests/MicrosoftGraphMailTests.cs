using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Sagrisa.Infrastructure.Configuration;
using Sagrisa.Infrastructure.Services;
using Xunit;

namespace Sagrisa.UnitTests;

public class MicrosoftGraphMailTests
{
    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Url, string Body)> Calls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            Calls.Add((request.Method, request.RequestUri?.ToString() ?? string.Empty, body));
            return handler(request);
        }
    }

    [Fact]
    public async Task MicrosoftGraphEmailSender_AcquiresToken_AndSendsFromIabot()
    {
        var handler = new StubHttpMessageHandler(req =>
        {
            if (req.RequestUri!.AbsoluteUri.Contains("/oauth2/v2.0/token"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"access_token":"fake-graph-token","expires_in":3600}""", Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.Accepted);
        });

        var settings = Options.Create(new MicrosoftGraphSettings
        {
            Enabled = true,
            TenantId = "tenant-123",
            ClientId = "client-456",
            ClientSecret = "secret-789",
            SenderEmail = "iabot@sagrisa.com",
            EnabledCountries = ["GUATEMALA"],
            BccRecipients = ["amenjivar@sagrisa.com", "emunoz@sagrisa.com"]
        });

        using var httpClient = new HttpClient(handler);
        var sender = new MicrosoftGraphEmailSender(httpClient, settings);

        await sender.SendHtmlEmailAsync(
            "vendedor@sagrisa.com",
            ["amenjivar@sagrisa.com", "emunoz@sagrisa.com"],
            "Pedido Móvil No: 114154",
            "<h3>Pedido 114154</h3>");

        // Second call should reuse cached token (only 1 token request total)
        await sender.SendHtmlEmailAsync(
            "vendedor@sagrisa.com",
            ["emunoz@sagrisa.com"],
            "Pedido Móvil No: 114155",
            "<h3>Pedido 114155</h3>");

        Assert.Equal(3, handler.Calls.Count);
        Assert.Contains("login.microsoftonline.com/tenant-123/oauth2/v2.0/token", handler.Calls[0].Url);
        Assert.Contains("graph.microsoft.com/v1.0/users/iabot%40sagrisa.com/sendMail", handler.Calls[1].Url);

        using var payload = JsonDocument.Parse(handler.Calls[1].Body);
        var msg = payload.RootElement.GetProperty("message");
        Assert.Equal("Pedido Móvil No: 114154", msg.GetProperty("subject").GetString());
        Assert.Equal("vendedor@sagrisa.com", msg.GetProperty("toRecipients")[0].GetProperty("emailAddress").GetProperty("address").GetString());
        Assert.Equal(2, msg.GetProperty("bccRecipients").GetArrayLength());
    }

    [Fact]
    public void CorreosPendientesProcessor_OnlyGuatemalaEnabledByDefault_AndBuildsHtmlSafely()
    {
        var settings = Options.Create(new MicrosoftGraphSettings
        {
            EnabledCountries = ["GUATEMALA"]
        });

        var processor = new CorreosPendientesProcessor(
            null!,
            null!,
            settings,
            NullLogger<CorreosPendientesProcessor>.Instance);

        Assert.True(processor.IsCountryEnabled("GUATEMALA"));
        Assert.True(processor.IsCountryEnabled("GT"));
        Assert.False(processor.IsCountryEnabled("EL SALVADOR"));
        Assert.False(processor.IsCountryEnabled("SV"));

        var html = CorreosPendientesProcessor.BuildPedidoEmailHtml(
            114154m,
            [new PedidoCorreoRow(114154m, "GTC0001", "GTARODAS", new DateTime(2026, 12, 7, 10, 30, 0), 1250.50m, "arodas@sagrisa.com")],
            [new PedidoCorreoRow(114153m, "GTC0002", "GTARODAS", new DateTime(2026, 12, 6, 9, 0, 0), 400m, null)]);

        Assert.Contains("Se ha generado un nuevo Pedido Móvil: 114154", html);
        Assert.Contains("Pedidos pendientes de transferir a GP: 1", html);
        Assert.Contains("GTC0001", html);
        Assert.Contains("114153", html);
        Assert.Contains("1,250.50", html);
    }

    [Fact]
    public async Task MicrosoftGraphEmailSender_UsesCustomAuthorityAndGraphBaseUrls_ForQaSimulator()
    {
        var handler = new StubHttpMessageHandler(req =>
        {
            if (req.RequestUri!.AbsoluteUri.Contains("/oauth2/v2.0/token"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"access_token":"qa-token","expires_in":3600}""", Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.Accepted);
        });

        var settings = Options.Create(new MicrosoftGraphSettings
        {
            Enabled = true,
            TenantId = "qa-tenant",
            ClientId = "qa-client",
            ClientSecret = "qa-secret",
            SenderEmail = "iabot@sagrisa.com",
            AuthorityBaseUrl = "http://127.0.0.1:5099/auth/",
            GraphBaseUrl = "http://127.0.0.1:5099/graph/"
        });

        using var httpClient = new HttpClient(handler);
        var sender = new MicrosoftGraphEmailSender(httpClient, settings);

        await sender.SendHtmlEmailAsync("qa@sagrisa.com", [], "Test QA", "<p>OK</p>");

        Assert.Equal(2, handler.Calls.Count);
        Assert.Equal("http://127.0.0.1:5099/auth/qa-tenant/oauth2/v2.0/token", handler.Calls[0].Url);
        Assert.Equal("http://127.0.0.1:5099/graph/v1.0/users/iabot%40sagrisa.com/sendMail", handler.Calls[1].Url);
    }

    [Fact]
    public void CorreosPendientesBackgroundService_GateAceptaMicrosoft365SinDuplicarSecretos()
    {
        var graphEmpty = new MicrosoftGraphSettings { Enabled = true };
        var m365Enabled = new Microsoft365Options
        {
            Graph = new MicrosoftGraphOptions { Enabled = true, TenantId = "t", ClientId = "c", ClientSecret = "s" },
            Outlook = new OutlookOptions { Enabled = true, SenderUserId = "iabot@sagrisa.com" }
        };
        var m365Disabled = new Microsoft365Options();

        Assert.True(Sagrisa.API.Workers.CorreosPendientesBackgroundService.HasActiveEmailCredentials(graphEmpty, m365Enabled));
        Assert.False(Sagrisa.API.Workers.CorreosPendientesBackgroundService.HasActiveEmailCredentials(graphEmpty, m365Disabled));
    }

    [Fact]
    public void TestController_RequiereRolAdminODirector_SinAllowAnonymous()
    {
        var type = typeof(Sagrisa.API.Controllers.TestController);
        var allowAnon = type.GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AllowAnonymousAttribute), true);
        var authorize = type.GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), true)
            .Cast<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>()
            .FirstOrDefault();

        Assert.Empty(allowAnon);
        Assert.NotNull(authorize);
        Assert.Equal("Admin,Director", authorize!.Roles);
    }
}
