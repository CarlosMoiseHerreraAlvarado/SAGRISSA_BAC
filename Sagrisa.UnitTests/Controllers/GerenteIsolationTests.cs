using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Sagrisa.API.Controllers;
using Sagrisa.Application.DTOs.Common;
using Sagrisa.Application.Interfaces.Repositories;
using Sagrisa.Application.Services;
using Sagrisa.Domain.Entities;
using Sagrisa.Domain.Enums;

namespace Sagrisa.UnitTests.Controllers;

public sealed class GerenteIsolationTests
{
    private static readonly Usuario[] SampleUsers =
    [
        new Usuario { Dui = "90000010-1", CodVendedor = "VEND-AGR", Division = "Agrícola" },
        new Usuario { Dui = "90000020-2", CodVendedor = "VEND-VET", Division = "Veterinaria" }
    ];

    private static readonly Cliente[] SampleCustomers =
    [
        new Cliente { CodCliente = "CLI-AGR", NomCliente = "CLIENTE AGRICOLA", Vendedor = "VEND-AGR" },
        new Cliente { CodCliente = "CLI-VET", NomCliente = "CLIENTE VETERINARIA", Vendedor = "VEND-VET" }
    ];

    private static ControllerContext CreateManagerContext(string division, string dui = "80000001-1") =>
        new()
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                [
                    new Claim(ClaimTypes.Role, "Gerente"),
                    new Claim("dui", dui),
                    new Claim("division", division)
                ], "test"))
            }
        };

    [Fact]
    public async Task FacturasController_GerenteAgricola_SoloVeFacturasDeSuDivision()
    {
        var facturaRepo = new Mock<IFacturaRepository>();
        facturaRepo.Setup(x => x.ObtenerTodosAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new Factura { Id = Guid.NewGuid(), NumFactura = "FAC-AGR", CodCliente = "CLI-AGR", TotalFactura = 100m, Saldo = 50m },
                new Factura { Id = Guid.NewGuid(), NumFactura = "FAC-VET", CodCliente = "CLI-VET", TotalFactura = 200m, Saldo = 200m }
            ]);

        var clienteRepo = new Mock<IClienteRepository>();
        clienteRepo.Setup(x => x.ObtenerTodosAsync(It.IsAny<CancellationToken>())).ReturnsAsync(SampleCustomers);
        var usuarioRepo = new Mock<IUsuarioRepository>();
        usuarioRepo.Setup(x => x.ObtenerTodosAsync(It.IsAny<CancellationToken>())).ReturnsAsync(SampleUsers);

        var controller = new FacturasController(
            facturaRepo.Object,
            clienteRepo.Object,
            Mock.Of<IPedidoRepository>(),
            usuarioRepo.Object)
        {
            ControllerContext = CreateManagerContext("Agrícola")
        };

        var result = await controller.Obtener(cancellationToken: CancellationToken.None);
        var ok = Assert.IsType<OkObjectResult>(result);
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(ok.Value));
        var data = doc.RootElement.GetProperty("data");

        Assert.Equal(1, data.GetArrayLength());
        Assert.Equal("FAC-AGR", data[0].GetProperty("number").GetString());
    }

    [Fact]
    public async Task CobrosController_ActualizarEstado_GerenteDeOtraDivision_RetornaForbid()
    {
        var cobroId = Guid.NewGuid();
        var cobroRepo = new Mock<ICobroRepository>();
        cobroRepo.Setup(x => x.ObtenerPorIdAsync(cobroId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Cobro { Id = cobroId, CodCliente = "CLI-VET", Monto = 100m, Status = PaymentStatus.Pending });

        var clienteRepo = new Mock<IClienteRepository>();
        clienteRepo.Setup(x => x.ObtenerTodosAsync(It.IsAny<CancellationToken>())).ReturnsAsync(SampleCustomers);
        var usuarioRepo = new Mock<IUsuarioRepository>();
        usuarioRepo.Setup(x => x.ObtenerTodosAsync(It.IsAny<CancellationToken>())).ReturnsAsync(SampleUsers);

        var controller = new CobrosController(
            cobroRepo.Object,
            Mock.Of<IFacturaRepository>(),
            clienteRepo.Object,
            usuarioRepo.Object)
        {
            ControllerContext = CreateManagerContext("Agrícola")
        };

        var result = await controller.ActualizarEstado(cobroId, new ActualizarCobroEstadoRequest { Status = "Applied" }, CancellationToken.None);

        Assert.IsType<ForbidResult>(result);
        cobroRepo.Verify(x => x.AplicarAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ClienteService_GerenteAgricola_SoloVeClientesDeSuDivision()
    {
        var clienteRepo = new Mock<IClienteRepository>();
        clienteRepo.Setup(x => x.ObtenerTodosAsync(It.IsAny<CancellationToken>())).ReturnsAsync(SampleCustomers);
        var usuarioRepo = new Mock<IUsuarioRepository>();
        usuarioRepo.Setup(x => x.ObtenerTodosAsync(It.IsAny<CancellationToken>())).ReturnsAsync(SampleUsers);

        var service = new ClienteService(clienteRepo.Object, usuarioRepo.Object);
        var result = await service.ObtenerPaginadoParaUsuarioAsync(
            new PaginationFilter(1, 20),
            "Gerente",
            "80000001-1",
            null,
            null,
            CancellationToken.None,
            "Agrícola");

        Assert.True(result.Success);
        Assert.NotNull(result.Data);
        Assert.Single(result.Data!.Items);
        Assert.Equal("CLI-AGR", result.Data.Items.First().CodCliente);
    }

    [Fact]
    public async Task PedidoService_GerenteAgricola_SoloVePedidosDeSuDivision()
    {
        var pedidoRepo = new Mock<IPedidoRepository>();
        pedidoRepo.Setup(x => x.ObtenerTodosAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new Pedido { Id = Guid.NewGuid(), NumPedido = "PED-AGR", CodCliente = "CLI-AGR", CodVendedor = "VEND-AGR", Estatus = "Pendiente" },
                new Pedido { Id = Guid.NewGuid(), NumPedido = "PED-VET", CodCliente = "CLI-VET", CodVendedor = "VEND-VET", Estatus = "Pendiente" }
            ]);
        var clienteRepo = new Mock<IClienteRepository>();
        clienteRepo.Setup(x => x.ObtenerTodosAsync(It.IsAny<CancellationToken>())).ReturnsAsync(SampleCustomers);
        var usuarioRepo = new Mock<IUsuarioRepository>();
        usuarioRepo.Setup(x => x.ObtenerTodosAsync(It.IsAny<CancellationToken>())).ReturnsAsync(SampleUsers);

        var service = new PedidoService(
            pedidoRepo.Object,
            clienteRepo.Object,
            Mock.Of<IProductoRepository>(),
            usuarioRepository: usuarioRepo.Object);

        var result = await service.ObtenerPaginadoParaUsuarioAsync(
            new PaginationFilter(1, 20),
            "Gerente",
            "80000001-1",
            null,
            null,
            null,
            CancellationToken.None,
            "Agrícola");

        Assert.True(result.Success);
        Assert.NotNull(result.Data);
        Assert.Single(result.Data!.Items);
        Assert.Equal("PED-AGR", result.Data.Items.First().NumPedido);
    }
}
