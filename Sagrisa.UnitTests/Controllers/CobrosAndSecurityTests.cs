using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Sagrisa.API.Controllers;
using Sagrisa.Application.Common;
using Sagrisa.Application.DTOs.Auth;
using Sagrisa.Application.DTOs.Cobros;
using Sagrisa.Application.Interfaces.Repositories;
using Sagrisa.Domain.Common;
using Sagrisa.Domain.Entities;
using Sagrisa.Domain.Enums;
using Sagrisa.Infrastructure.Repositories;

namespace Sagrisa.UnitTests.Controllers;

public sealed class CobrosAndSecurityTests
{
    [Theory]
    [InlineData(310.98, "TRESCIENTOS DIEZ CON 98/100")]
    [InlineData(400.00, "CUATROCIENTOS CON 00/100")]
    [InlineData(1946.00, "MIL NOVECIENTOS CUARENTA Y SEIS CON 00/100")]
    public void MontoEnLetrasHelper_GeneraFormatoExactoSagrisa(decimal monto, string esperado)
    {
        Assert.Equal(esperado, MontoEnLetrasHelper.Convertir(monto));
    }

    [Fact]
    public async Task CobrosController_PostX2MismoId_PrimeroRetorna201YSegundo200SinDuplicar()
    {
        var cobroRepo = new CobroRepository();
        var facturaId = Guid.NewGuid();
        var facturaRepo = new Mock<IFacturaRepository>();
        facturaRepo.Setup(x => x.ObtenerPorIdAsync(facturaId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Factura
            {
                Id = facturaId,
                NumFactura = "FAEL0059199",
                CodCliente = "SVC7320",
                TotalFactura = 500m,
                Saldo = 500m,
                Status = InvoiceStatus.Overdue
            });

        var clienteRepo = new Mock<IClienteRepository>();
        var cliente = new Cliente { CodCliente = "SVC7320", NomCliente = "ABAME, S.A DE C.V.", Vendedor = "SVAARTEAGA" };
        clienteRepo.Setup(x => x.ObtenerTodosAsync(It.IsAny<CancellationToken>())).ReturnsAsync([cliente]);
        clienteRepo.Setup(x => x.ObtenerPorCodigoAsync("SVC7320", It.IsAny<CancellationToken>())).ReturnsAsync(cliente);

        var usuarioRepo = new Mock<IUsuarioRepository>();
        usuarioRepo.Setup(x => x.ObtenerTodosAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);

        var controller = new CobrosController(cobroRepo, facturaRepo.Object, clienteRepo.Object, usuarioRepo.Object)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                    [
                        new Claim(ClaimTypes.Role, "Vendedor"),
                        new Claim("codVendedor", "SVAARTEAGA")
                    ], "test"))
                }
            }
        };

        var requestId = Guid.NewGuid();
        var req = new RegistrarCobroRequest
        {
            Id = requestId,
            CodCliente = "SVC7320",
            Facturas = [new RegistrarCobroFacturaItem { FacturaId = facturaId, NumFactura = "FAEL0059199", MontoAbono = 150m }],
            Pagos = [new RegistrarCobroPagoItem { Tipo = "efectivo", Monto = 150m }],
            Latitud = "13.692940",
            Longitud = "-89.218191"
        };

        // 1er POST -> 201 Created
        var first = await controller.Registrar(req, CancellationToken.None);
        var created = Assert.IsType<ObjectResult>(first);
        Assert.Equal(StatusCodes.Status201Created, created.StatusCode);

        // 2do POST idéntico -> 200 OK y mismo correlativo sin duplicar
        var second = await controller.Registrar(req, CancellationToken.None);
        var ok = Assert.IsType<OkObjectResult>(second);
        Assert.Equal(StatusCodes.Status200OK, ok.StatusCode);

        using var doc1 = JsonDocument.Parse(JsonSerializer.Serialize(created.Value));
        using var doc2 = JsonDocument.Parse(JsonSerializer.Serialize(ok.Value));
        var corr1 = doc1.RootElement.GetProperty("data").GetProperty("correlativo").GetString();
        var corr2 = doc2.RootElement.GetProperty("data").GetProperty("correlativo").GetString();

        Assert.False(string.IsNullOrWhiteSpace(corr1));
        Assert.Equal(corr1, corr2);
    }

    [Fact]
    public async Task CobrosController_GpsInvalidoOAdjuntoNoImagen_RetornaBadRequest()
    {
        var controller = new CobrosController(
            Mock.Of<ICobroRepository>(),
            Mock.Of<IFacturaRepository>(),
            Mock.Of<IClienteRepository>(),
            Mock.Of<IUsuarioRepository>())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, "Vendedor"), new Claim("codVendedor", "SVAARTEAGA")], "test"))
                }
            }
        };

        var badGps = await controller.Registrar(new RegistrarCobroRequest { Latitud = "[object Object]" }, CancellationToken.None);
        Assert.IsType<BadRequestObjectResult>(badGps);

        var badImg = await controller.Registrar(new RegistrarCobroRequest
        {
            ReceiptContentBase64 = Convert.ToBase64String("no-es-imagen"u8.ToArray())
        }, CancellationToken.None);
        Assert.IsType<BadRequestObjectResult>(badImg);
    }

    [Fact]
    public void ClientesController_ExcluyeRolClienteSegunAtlas()
    {
        var auth = typeof(ClientesController)
            .GetCustomAttributes(typeof(AuthorizeAttribute), true)
            .Cast<AuthorizeAttribute>()
            .FirstOrDefault();

        Assert.NotNull(auth);
        Assert.DoesNotContain("Cliente", auth!.Roles!.Split(','), StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task UsuariosController_GerenteAgricola_SoloVeUsuariosDeSuDivision()
    {
        var usuarioRepo = new Mock<IUsuarioRepository>();
        usuarioRepo.Setup(x => x.ObtenerTodosAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new Usuario { Id = Guid.NewGuid(), Dui = "1", Nombre = "Ana Agrícola", Division = "Agrícola", Rol = "Vendedor" },
                new Usuario { Id = Guid.NewGuid(), Dui = "2", Nombre = "Beto Vet", Division = "Veterinaria", Rol = "Vendedor" }
            ]);

        var controller = new UsuariosController(usuarioRepo.Object)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                    [
                        new Claim(ClaimTypes.Role, "Gerente"),
                        new Claim("dui", "80000001-1"),
                        new Claim("division", "Agrícola")
                    ], "test"))
                }
            }
        };

        var result = await controller.ObtenerPaginado();
        var ok = Assert.IsType<OkObjectResult>(result);
        var payload = Assert.IsType<ApiResponse<PagedResult<UserProfileDto>>>(ok.Value);

        Assert.Single(payload.Data!.Items);
        Assert.Equal("Ana Agrícola", payload.Data.Items.First().Nombre);
    }

    [Fact]
    public async Task CobrosController_PagoDivididoEnUnaFactura_ConservaTodosLosMediosDePagoYEncadenaSaldo()
    {
        var cobroRepo = new Mock<ICobroRepository>();
        CalenReciboCommand? capturedCommand = null;
        cobroRepo.Setup(x => x.BuscarDuplicadoAsync(It.IsAny<Guid?>(), It.IsAny<Guid>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Cobro?)null);
        cobroRepo.Setup(x => x.RegistrarReciboAsync(It.IsAny<CalenReciboCommand>(), It.IsAny<CancellationToken>()))
            .Callback<CalenReciboCommand, CancellationToken>((cmd, _) => capturedCommand = cmd)
            .ReturnsAsync((CalenReciboCommand cmd, CancellationToken _) =>
                new CalenReciboResult(
                    "CI004546",
                    false,
                    cmd.Lineas.Select(l => new Cobro
                    {
                        Id = l.CobroItem.CobroId,
                        FacturaId = l.CobroItem.FacturaId,
                        NumFactura = l.NumFactura,
                        CodCliente = cmd.CodCliente,
                        CodVendedor = cmd.CodVendedor,
                        Monto = l.MontoAbono,
                        MetodoPago = l.CobroItem.MetodoPago,
                        Referencia = $"CI004546|{l.Identificador}",
                        Status = PaymentStatus.Pending,
                        CreatedAt = DateTime.UtcNow
                    }).ToList()));

        var facturaId = Guid.NewGuid();
        var facturaRepo = new Mock<IFacturaRepository>();
        facturaRepo.Setup(x => x.ObtenerPorIdAsync(facturaId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Factura { Id = facturaId, NumFactura = "FAEL0059217", CodCliente = "SVC6272", TotalFactura = 100m, Saldo = 100m });

        var clienteRepo = new Mock<IClienteRepository>();
        var cliente = new Cliente { CodCliente = "SVC6272", NomCliente = "CLIENTE TEST", Vendedor = "SVOFIGU" };
        clienteRepo.Setup(x => x.ObtenerTodosAsync(It.IsAny<CancellationToken>())).ReturnsAsync([cliente]);
        clienteRepo.Setup(x => x.ObtenerPorCodigoAsync("SVC6272", It.IsAny<CancellationToken>())).ReturnsAsync(cliente);

        var usuarioRepo = new Mock<IUsuarioRepository>();
        usuarioRepo.Setup(x => x.ObtenerTodosAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);

        var controller = new CobrosController(cobroRepo.Object, facturaRepo.Object, clienteRepo.Object, usuarioRepo.Object)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                    [
                        new Claim(ClaimTypes.Role, "Vendedor"),
                        new Claim("codVendedor", "SVOFIGU")
                    ], "test"))
                }
            }
        };

        var req = new RegistrarCobroRequest
        {
            Id = Guid.NewGuid(),
            CodCliente = "SVC6272",
            Facturas = [new RegistrarCobroFacturaItem { FacturaId = facturaId, NumFactura = "FAEL0059217", MontoAbono = 25m }],
            Pagos =
            [
                new RegistrarCobroPagoItem { Tipo = "efectivo", Monto = 10m },
                new RegistrarCobroPagoItem { Tipo = "cheque", Banco = "AGRICOLA", Referencia = "CHQ-555", Monto = 15m }
            ]
        };

        var res = await controller.Registrar(req, CancellationToken.None);
        var created = Assert.IsType<ObjectResult>(res);
        Assert.Equal(StatusCodes.Status201Created, created.StatusCode);

        Assert.NotNull(capturedCommand);
        Assert.Equal(2, capturedCommand!.Lineas.Count);
        Assert.Equal("Efectivo", capturedCommand.Lineas[0].TipoPagoNombre);
        Assert.Equal(100m, capturedCommand.Lineas[0].SaldoInicial);
        Assert.Equal(10m, capturedCommand.Lineas[0].MontoAbono);
        Assert.Equal(90m, capturedCommand.Lineas[0].SaldoFinal);
        Assert.Equal("Cheque", capturedCommand.Lineas[1].TipoPagoNombre);
        Assert.Equal("AGRICOLA", capturedCommand.Lineas[1].Banco);
        Assert.Equal(90m, capturedCommand.Lineas[1].SaldoInicial);
        Assert.Equal(15m, capturedCommand.Lineas[1].MontoAbono);
        Assert.Equal(75m, capturedCommand.Lineas[1].SaldoFinal);
    }
}
