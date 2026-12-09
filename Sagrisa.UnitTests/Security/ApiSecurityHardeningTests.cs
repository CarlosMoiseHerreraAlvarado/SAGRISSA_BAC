using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Sagrisa.API.Controllers;
using Sagrisa.API.Middlewares;
using Sagrisa.Application.DTOs.Auth;
using Sagrisa.Application.DTOs.Pedidos;
using Sagrisa.Application.Interfaces.Repositories;
using Sagrisa.Application.Interfaces.Security;
using Sagrisa.Application.Services;
using Sagrisa.Domain.Entities;
using Sagrisa.Infrastructure.Configuration;
using Xunit;

namespace Sagrisa.UnitTests.Security;

public sealed class ApiSecurityHardeningTests
{
    [Fact]
    public void MicrosoftGraphSettings_DefaultBccRecipients_EstaVacioSinCorreosHardcodeados()
    {
        var settings = new MicrosoftGraphSettings();
        Assert.Empty(settings.BccRecipients);
    }

    [Fact]
    public async Task ExceptionMiddleware_EnProduccion_OcultaMensajeInternoYDevuelveTraceId()
    {
        var env = new Mock<IHostEnvironment>();
        env.SetupGet(e => e.EnvironmentName).Returns(Environments.Production);

        var middleware = new ExceptionMiddleware(
            _ => throw new InvalidOperationException("SQL internal column secret_table.col_x failed"),
            NullLogger<ExceptionMiddleware>.Instance,
            env.Object);

        var ctx = new DefaultHttpContext { TraceIdentifier = "trace-prod-001" };
        ctx.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(ctx);

        Assert.Equal(StatusCodes.Status500InternalServerError, ctx.Response.StatusCode);
        ctx.Response.Body.Position = 0;
        var body = await new StreamReader(ctx.Response.Body).ReadToEndAsync();
        Assert.DoesNotContain("secret_table", body, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("trace-prod-001", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PedidoService_CrearPedidoConIdDeOtroVendedor_RechazaIdor()
    {
        var existingId = Guid.NewGuid();
        var pedidoRepo = new Mock<IPedidoRepository>();
        pedidoRepo.Setup(r => r.ObtenerPorIdAsync(existingId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Pedido
            {
                Id = existingId,
                NumPedido = "230099",
                CodCliente = "SVC9999",
                CodVendedor = "SVOTRO",
                TotalPedido = 999m
            });

        var service = new PedidoService(
            pedidoRepo.Object,
            Mock.Of<IClienteRepository>(),
            Mock.Of<IProductoRepository>());

        var request = new CrearPedidoDto
        {
            Id = existingId,
            CodCliente = "SVC0001",
            Detalles = [new CrearPedidoDetalleDto { CodProducto = "SKU1", Cantidad = 1 }]
        };

        var result = await service.CrearPedidoAsync(request, codVendedorAuth: "SVATACANTE", CancellationToken.None, rolAuth: "Vendedor");

        Assert.False(result.Success);
        Assert.Null(result.Data);
    }

    [Fact]
    public async Task AuthService_ChangePinCuandoRepositorioNoPersiste_RetornaFail()
    {
        var userId = Guid.NewGuid();
        var userRepo = new Mock<IUsuarioRepository>();
        userRepo.Setup(r => r.ObtenerPorIdAsync(userId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Usuario { Id = userId, Dui = "01166175-4", Pin = "1234", IsActive = true });
        userRepo.Setup(r => r.ActualizarPinAsync(userId, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var hasher = new Mock<IPasswordHasher>();
        hasher.Setup(h => h.HashPassword("5678")).Returns("$2a$11$newhash");

        var service = new AuthService(userRepo.Object, hasher.Object, Mock.Of<IJwtTokenGenerator>());
        var result = await service.ChangePinAsync(userId, new ChangePinRequest { PinActual = "1234", NuevoPin = "5678" });

        Assert.False(result.Success);
    }

    [Fact]
    public async Task ManagementController_GoalsResumen_GerenteSinCodVendedor_NoPasaNullARepositorio()
    {
        IReadOnlyCollection<string>? capturedFilter = ["UNSET"];
        var metaRepo = new Mock<IMetaRepository>();
        metaRepo.Setup(r => r.ObtenerRendimientoRealAsync(
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<IReadOnlyCollection<string>?>(), It.IsAny<CancellationToken>()))
            .Callback<int, int, int, IReadOnlyCollection<string>?, CancellationToken>((_, _, _, f, _) => capturedFilter = f)
            .ReturnsAsync(RendimientoRealResultado.Empty);

        var userRepo = new Mock<IUsuarioRepository>();
        userRepo.Setup(r => r.ObtenerTodosAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);

        var controller = new ManagementController(
            Mock.Of<IPedidoRepository>(),
            userRepo.Object,
            Mock.Of<IClienteRepository>(),
            Mock.Of<IFacturaRepository>(),
            Mock.Of<ICobroRepository>(),
            Mock.Of<IAprobacionRepository>(),
            Mock.Of<IAuditEventRepository>(),
            metaRepo.Object)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                    [
                        new Claim(ClaimTypes.Role, "Gerente"),
                        new Claim("division", "Agrícola")
                    ], "test"))
                }
            }
        };

        var result = await controller.GoalsResumen("mensual", "Diciembre", 2026, null, CancellationToken.None);
        Assert.IsType<OkObjectResult>(result);
        Assert.NotNull(capturedFilter);
        Assert.Contains("__NONE__", capturedFilter!);
    }
}
