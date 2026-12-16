using System.Data.Common;
using System.Data;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Moq.Protected;
using Sagrisa.Application.DTOs.Cobros;
using Sagrisa.Application.Interfaces.Services;
using Sagrisa.Infrastructure.Configuration;
using Sagrisa.Infrastructure.Persistence;
using Sagrisa.Infrastructure.Services;
using Xunit;

namespace Sagrisa.UnitTests;

public class MicrosoftGraphMailTests
{
    private sealed record RecordingCommand(
        Mock<DbConnection> Connection,
        Mock<DbCommand> Command,
        List<DbParameter> Parameters);

    private sealed record NotifierRecording(
        Mock<DbConnection> Connection,
        List<Mock<DbCommand>> Commands,
        List<DbParameter> Parameters);

    private sealed class TestDbTransaction(DbConnection connection) : DbTransaction
    {
        public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;
        protected override DbConnection? DbConnection => connection;
        public override void Commit() { }
        public override void Rollback() { }
    }

    private static RecordingCommand CreateRecordingCommand(object? scalarResult = null)
    {
        var values = new List<DbParameter>();
        var parameters = new Mock<DbParameterCollection>();
        parameters.Setup(x => x.Add(It.IsAny<object>()))
            .Callback<object>(value => values.Add((DbParameter)value))
            .Returns(() => values.Count - 1);

        var command = new Mock<DbCommand>();
        command.SetupProperty(x => x.CommandText);
        command.Protected().SetupGet<DbParameterCollection>("DbParameterCollection").Returns(parameters.Object);
        command.Protected().Setup<DbParameter>("CreateDbParameter").Returns(() =>
        {
            var parameter = new Mock<DbParameter>();
            parameter.SetupProperty(x => x.ParameterName);
            parameter.SetupProperty(x => x.Value);
            parameter.SetupProperty(x => x.Size);
            parameter.SetupProperty(x => x.DbType);
            parameter.SetupProperty(x => x.Precision);
            parameter.SetupProperty(x => x.Scale);
            return parameter.Object;
        });
        command.Setup(x => x.ExecuteNonQueryAsync(It.IsAny<CancellationToken>())).ReturnsAsync(1);
        command.Setup(x => x.ExecuteScalarAsync(It.IsAny<CancellationToken>())).ReturnsAsync(scalarResult);

        var connection = new Mock<DbConnection>();
        connection.Protected().Setup<DbCommand>("CreateDbCommand").Returns(command.Object);
        return new RecordingCommand(connection, command, values);
    }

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
    public void CorreosPendientesProcessor_GuatemalaAndElSalvadorEnabledByDefault_AndBuildsHtmlSafely()
    {
        var settings = Options.Create(new MicrosoftGraphSettings
        {
            EnabledCountries = ["GUATEMALA", "EL SALVADOR"]
        });

        var processor = new CorreosPendientesProcessor(
            null!,
            null!,
            settings,
            NullLogger<CorreosPendientesProcessor>.Instance);

        Assert.True(processor.IsCountryEnabled("GUATEMALA"));
        Assert.True(processor.IsCountryEnabled("GT"));
        Assert.True(processor.IsCountryEnabled("EL SALVADOR"));
        Assert.True(processor.IsCountryEnabled("SV"));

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
    public void CorreosPendientesProcessor_ConfigurationCannotEnableOtherCountries()
    {
        var processor = new CorreosPendientesProcessor(
            null!, null!,
            Options.Create(new MicrosoftGraphSettings { EnabledCountries = ["GUATEMALA", "EL SALVADOR", "HONDURAS"] }),
            NullLogger<CorreosPendientesProcessor>.Instance);

        Assert.True(processor.IsCountryEnabled("GT"));
        Assert.True(processor.IsCountryEnabled("GUATEMALA"));
        Assert.True(processor.IsCountryEnabled("SV"));
        Assert.True(processor.IsCountryEnabled("EL SALVADOR"));
        Assert.False(processor.IsCountryEnabled("HONDURAS"));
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

    [Fact]
    public void CorreosPendientesProcessor_ResolveActiveSenderEmail_PrefersOutlookWhenConfigured()
    {
        var graphSettings = Options.Create(new MicrosoftGraphSettings
        {
            SenderEmail = "legacy@sagrisa.com"
        });
        var m365Settings = Options.Create(new Microsoft365Options
        {
            Outlook = new OutlookOptions { Enabled = true, SenderUserId = "iabot@sagrisa.com" }
        });

        var fallbackProcessor = new CorreosPendientesProcessor(
            null!,
            null!,
            graphSettings,
            NullLogger<CorreosPendientesProcessor>.Instance);

        var m365Processor = new CorreosPendientesProcessor(
            null!,
            null!,
            graphSettings,
            NullLogger<CorreosPendientesProcessor>.Instance,
            outlookEmailSender: new StubOutlookEmailSender(),
            m365Options: m365Settings);

        Assert.Equal("legacy@sagrisa.com", fallbackProcessor.ResolveActiveSenderEmail());
        Assert.Equal("iabot@sagrisa.com", m365Processor.ResolveActiveSenderEmail());
    }

    private sealed class StubOutlookEmailSender : Sagrisa.Application.Interfaces.Services.IOutlookEmailSender
    {
        public Task SendAsync(Sagrisa.Application.DTOs.Microsoft365.OutlookEmailRequest request, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    [Fact]
    public void CorreosPendientesProcessor_BuildPendingSelectQuery_AppliesOptionalCutoffs()
    {
        var defaultSql = CorreosPendientesProcessor.BuildPendingSelectQuery(null, null);
        Assert.DoesNotContain("@MinimumPendingId", defaultSql);
        Assert.DoesNotContain("@MinimumFechaRegistro", defaultSql);

        var cutoffSql = CorreosPendientesProcessor.BuildPendingSelectQuery(105432, new DateTime(2026, 12, 16, 0, 0, 0));
        Assert.Contains("AND Id > @MinimumPendingId", cutoffSql);
        Assert.Contains("AND FechaRegistro >= @MinimumFechaRegistro", cutoffSql);
    }

    [Fact]
    public async Task TryInsertBitacoraAsync_MapsSuccessfulSendFields_WithoutRealDatabase()
    {
        var processor = new CorreosPendientesProcessor(
            null!, null!, Options.Create(new MicrosoftGraphSettings()),
            NullLogger<CorreosPendientesProcessor>.Instance);
        var recording = CreateRecordingCommand();
        var fechaRegistro = new DateTime(2026, 12, 15, 10, 30, 0);

        await InvokeTryInsertBitacoraAsync(
            processor, recording.Connection.Object, 114154m, fechaRegistro, true, null,
            " GUATEMALA ", " vendedor@sagrisa.com ", " iabot@sagrisa.com ");

        var command = recording.Command.Object;
        Assert.Contains("INSERT INTO dbo.BitacoraCorreosEnviados", command.CommandText);
        Assert.Contains("NumPedido, FechaRegistro, FechaProcesado, MensajeError, Pais, CorreoDestino, CorreoEnvia", command.CommandText);
        Assert.Contains("CASE WHEN @SetFechaProcesado = 1 THEN GETDATE() ELSE NULL END", command.CommandText);
        var values = recording.Parameters.ToDictionary(x => x.ParameterName, x => x.Value);

        Assert.Equal(114154m, values["@NumPedido"]);
        Assert.Equal(fechaRegistro, values["@FechaRegistro"]);
        Assert.Equal(1, values["@SetFechaProcesado"]);
        Assert.Same(DBNull.Value, values["@MensajeError"]);
        Assert.Equal("GUATEMALA", values["@Pais"]);
        Assert.Equal("vendedor@sagrisa.com", values["@CorreoDestino"]);
        Assert.Equal("iabot@sagrisa.com", values["@CorreoEnvia"]);
        recording.Command.Verify(x => x.ExecuteNonQueryAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task TryInsertBitacoraAsync_MapsFailureAndTruncatesToMovilColumnLengths()
    {
        var processor = new CorreosPendientesProcessor(
            null!, null!, Options.Create(new MicrosoftGraphSettings()),
            NullLogger<CorreosPendientesProcessor>.Instance);
        var recording = CreateRecordingCommand();
        var error = new string('E', 510);
        var country = new string('G', 55);
        var destination = new string('D', 510);
        var sender = new string('S', 510);

        await InvokeTryInsertBitacoraAsync(
            processor, recording.Connection.Object, 114155m, new DateTime(2026, 12, 15, 11, 0, 0), false,
            $"  {error}  ", $"  {country}  ", $"  {destination}  ", $"  {sender}  ");

        var values = recording.Parameters.ToDictionary(x => x.ParameterName, x => x.Value);

        Assert.Equal(0, values["@SetFechaProcesado"]);
        Assert.Equal(error[..500], values["@MensajeError"]);
        Assert.Equal(country[..50], values["@Pais"]);
        Assert.Equal(destination[..500], values["@CorreoDestino"]);
        Assert.Equal(sender[..500], values["@CorreoEnvia"]);
        recording.Command.Verify(x => x.ExecuteNonQueryAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(0, false)]
    public async Task CanInsertBitacoraAsync_RequiresTableAndInsertPermission(int scalarResult, bool expected)
    {
        var recording = CreateRecordingCommand(scalarResult);

        var allowed = await InvokeCanInsertBitacoraAsync(recording.Connection.Object);

        Assert.Equal(expected, allowed);
        Assert.Contains("OBJECT_ID('dbo.BitacoraCorreosEnviados', 'U')", recording.Command.Object.CommandText);
        Assert.Contains("HAS_PERMS_BY_NAME('dbo.BitacoraCorreosEnviados', 'OBJECT', 'INSERT')", recording.Command.Object.CommandText);
        recording.Command.Verify(x => x.ExecuteScalarAsync(It.IsAny<CancellationToken>()), Times.Once);
        recording.Command.Verify(x => x.ExecuteNonQueryAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task TryInsertBitacoraAsync_DoesNotFailMailProcessingWhenLogInsertFails()
    {
        var processor = new CorreosPendientesProcessor(
            null!, null!, Options.Create(new MicrosoftGraphSettings()),
            NullLogger<CorreosPendientesProcessor>.Instance);
        var recording = CreateRecordingCommand();
        recording.Command.Setup(x => x.ExecuteNonQueryAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Simulated insert failure."));

        var exception = await Record.ExceptionAsync(() => InvokeTryInsertBitacoraAsync(
            processor, recording.Connection.Object, 114156m, new DateTime(2026, 12, 15, 12, 0, 0), true, null,
            "GUATEMALA", "vendedor@sagrisa.com", "iabot@sagrisa.com"));

        Assert.Null(exception);
        recording.Command.Verify(x => x.ExecuteNonQueryAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CobroEmailNotifier_InvalidCorrelationCannotReachGraph()
    {
        var options = new DbContextOptionsBuilder<SagrisaDbContext>()
            .UseSqlServer("Server=tcp:127.0.0.1,1;Database=NeverConnected;User Id=test;Password=invalid;Encrypt=False;Connect Timeout=1;")
            .Options;
        await using var db = new SagrisaDbContext(options);
        var graphSender = new Mock<IGraphEmailSender>();
        var notifier = CreateCobroEmailNotifier(db, graphSender.Object);

        var result = await notifier.SendPendingAsync(CreateCobroEmailReceipt() with { Correlativo = "CI1234567890123456789" });

        Assert.False(result.Sent);
        Assert.False(result.LogRecorded);
        graphSender.Verify(x => x.SendHtmlEmailAsync(
            It.IsAny<string>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void CobroEmailNotifier_ReceiptHtmlEscapesClientDataAndReflectsAppliedPayment()
    {
        var method = typeof(CobroEmailNotifier).GetMethod("BuildReceiptHtml", BindingFlags.NonPublic | BindingFlags.Static)!;
        var html = (string)method.Invoke(null, [CreateCobroEmailReceipt()])!;

        Assert.Contains("Comprobante de cobro aplicado", html);
        Assert.Contains("ACME &amp; HIJOS", html);
        Assert.Contains("GUATEMALA", html);
    }

    [Fact]
    public async Task CobroEmailNotifier_ClaimsExistingElSalvadorIntentBeforeGraphAndClosesItAfterSuccess()
    {
        var recording = CreateNotifierRecording(claimed: true, recipient: "cliente@example.test", country: "EL SALVADOR");
        await using var db = CreateDbContext(recording.Connection.Object);
        var graphSender = new Mock<IGraphEmailSender>();
        graphSender.Setup(x => x.SendHtmlEmailAsync(
                It.IsAny<string>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var notifier = CreateCobroEmailNotifier(db, graphSender.Object);

        var result = await notifier.SendPendingAsync(CreateCobroEmailReceipt());

        Assert.True(result.Sent, result.Message);
        Assert.True(result.LogRecorded, result.Message);
        Assert.Contains("UPDATE dbo.BitacoraCorreosEnviadosCobros", recording.Commands[1].Object.CommandText);
        Assert.Contains("FechaProcesado IS NULL", recording.Commands[1].Object.CommandText);
        Assert.Contains("MensajeError IS NULL", recording.Commands[1].Object.CommandText);
        Assert.Contains("N'EL SALVADOR'", recording.Commands[1].Object.CommandText);
        Assert.Contains("SET FechaProcesado = GETDATE(), MensajeError = @MensajeError", recording.Commands[3].Object.CommandText);
        Assert.DoesNotContain("INSERT INTO dbo.BitacoraCorreosEnviadosCobros", string.Join("\n", recording.Commands.Select(x => x.Object.CommandText)));
        graphSender.Verify(x => x.SendHtmlEmailAsync(
            "cliente@example.test", It.IsAny<IReadOnlyCollection<string>>(),
            "Comprobante de cobro CI000123",
            It.Is<string>(body => body.Contains("EL SALVADOR") && body.Contains("ACME &amp; HIJOS")),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CobroEmailNotifier_GraphFailureClosesIntentForManualReview()
    {
        var recording = CreateNotifierRecording(claimed: true, recipient: "cliente@example.test", country: "GUATEMALA");
        await using var db = CreateDbContext(recording.Connection.Object);
        var graphSender = new Mock<IGraphEmailSender>();
        graphSender.Setup(x => x.SendHtmlEmailAsync(
                It.IsAny<string>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Simulated Graph failure."));
        var notifier = CreateCobroEmailNotifier(db, graphSender.Object);

        var result = await notifier.SendPendingAsync(CreateCobroEmailReceipt());

        Assert.False(result.Sent);
        Assert.True(result.LogRecorded);
        Assert.Contains("FechaProcesado IS NULL", recording.Commands[3].Object.CommandText);
        Assert.Contains("MensajeError = @ClaimMarker", recording.Commands[3].Object.CommandText);
        Assert.Equal("Simulated Graph failure.", recording.Parameters.Single(x => x.ParameterName == "@MensajeError").Value);
    }

    [Fact]
    public async Task CobroEmailNotifier_DoesNotSendWhenThereIsNoPendingIntent()
    {
        var recording = CreateNotifierRecording(claimed: false, recipient: null, country: null);
        await using var db = CreateDbContext(recording.Connection.Object);
        var graphSender = new Mock<IGraphEmailSender>();
        var notifier = CreateCobroEmailNotifier(db, graphSender.Object);

        var result = await notifier.SendPendingAsync(CreateCobroEmailReceipt());

        Assert.False(result.Sent);
        Assert.False(result.LogRecorded);
        graphSender.Verify(x => x.SendHtmlEmailAsync(
            It.IsAny<string>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<CancellationToken>()), Times.Never);
        Assert.Equal(2, recording.Commands.Count);
    }

    private static SagrisaDbContext CreateDbContext(DbConnection connection)
    {
        var options = new DbContextOptionsBuilder<SagrisaDbContext>()
            .UseSqlServer(connection)
            .Options;
        return new SagrisaDbContext(options);
    }

    private static NotifierRecording CreateNotifierRecording(bool claimed, string? recipient, string? country)
    {
        var commands = new List<Mock<DbCommand>>();
        var parameters = new List<DbParameter>();
        var connection = new Mock<DbConnection>();
        connection.SetupGet(x => x.State).Returns(ConnectionState.Open);
        connection.Protected()
            .Setup<ValueTask<DbTransaction>>("BeginDbTransactionAsync", ItExpr.IsAny<IsolationLevel>(), ItExpr.IsAny<CancellationToken>())
            .Returns(new ValueTask<DbTransaction>(new TestDbTransaction(connection.Object)));

        connection.Protected().Setup<DbCommand>("CreateDbCommand").Returns(() =>
        {
            var values = new List<DbParameter>();
            var collection = new Mock<DbParameterCollection>();
            collection.Setup(x => x.Add(It.IsAny<object>()))
                .Callback<object>(value =>
                {
                    var parameter = (DbParameter)value;
                    values.Add(parameter);
                    parameters.Add(parameter);
                })
                .Returns(() => values.Count - 1);
            var command = new Mock<DbCommand>();
            command.SetupProperty(x => x.CommandText);
            command.Protected().SetupGet<DbParameterCollection>("DbParameterCollection").Returns(collection.Object);
            command.Protected().Setup<DbParameter>("CreateDbParameter").Returns(() =>
            {
                var parameter = new Mock<DbParameter>();
                parameter.SetupProperty(x => x.ParameterName);
                parameter.SetupProperty(x => x.Value);
                parameter.SetupProperty(x => x.Size);
                parameter.SetupProperty(x => x.DbType);
                parameter.SetupProperty(x => x.Precision);
                parameter.SetupProperty(x => x.Scale);
                return parameter.Object;
            });
            command.Setup(x => x.ExecuteScalarAsync(It.IsAny<CancellationToken>())).ReturnsAsync(0);
            command.Setup(x => x.ExecuteNonQueryAsync(It.IsAny<CancellationToken>())).ReturnsAsync(1);

            var reader = new Mock<DbDataReader>();
            var firstRead = claimed;
            reader.Setup(x => x.ReadAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() =>
            {
                var current = firstRead;
                firstRead = false;
                return current;
            });
            reader.Setup(x => x.IsDBNull(0)).Returns(recipient is null);
            reader.Setup(x => x.IsDBNull(1)).Returns(country is null);
            reader.Setup(x => x.GetString(0)).Returns(recipient ?? string.Empty);
            reader.Setup(x => x.GetString(1)).Returns(country ?? string.Empty);
            command.Protected()
                .Setup<Task<DbDataReader>>("ExecuteDbDataReaderAsync", ItExpr.IsAny<CommandBehavior>(), ItExpr.IsAny<CancellationToken>())
                .ReturnsAsync(reader.Object);

            commands.Add(command);
            return command.Object;
        });

        return new NotifierRecording(connection, commands, parameters);
    }

    private static CobroEmailNotifier CreateCobroEmailNotifier(
        SagrisaDbContext db,
        IGraphEmailSender graphSender,
        MicrosoftGraphSettings? graphOptions = null) =>
        new(
            db,
            Options.Create(graphOptions ?? new MicrosoftGraphSettings
            {
                Enabled = true,
                TenantId = "test-tenant",
                ClientId = "test-client",
                ClientSecret = "test-secret",
                SenderEmail = "iabot@sagrisa.com"
            }),
            Options.Create(new Microsoft365Options()),
            NullLogger<CobroEmailNotifier>.Instance,
            graphSender);

    private static CobroEmailReceipt CreateCobroEmailReceipt() =>
        new(
            "CI000123",
            "cliente@example.test",
            "ACME & HIJOS",
            125.50m,
            "CIENTO VEINTICINCO CON 50/100",
            [new CobroEmailReceiptLine("FAEL0059199", 125.50m)],
            "GUATEMALA",
            new DateTime(2026, 12, 16, 10, 0, 0));

    private static Task InvokeTryInsertBitacoraAsync(
        CorreosPendientesProcessor processor,
        DbConnection connection,
        decimal numPedido,
        DateTime fechaRegistro,
        bool processed,
        string? error,
        string? pais,
        string? destination,
        string? sender)
    {
        var method = typeof(CorreosPendientesProcessor).GetMethod(
            "TryInsertBitacoraAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        return (Task)method.Invoke(processor,
        [connection, numPedido, fechaRegistro, processed, error, pais, destination, sender, CancellationToken.None])!;
    }

    private static Task<bool> InvokeCanInsertBitacoraAsync(DbConnection connection)
    {
        var method = typeof(CorreosPendientesProcessor).GetMethod(
            "CanInsertBitacoraAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
        return (Task<bool>)method.Invoke(null, [connection, CancellationToken.None])!;
    }
}
