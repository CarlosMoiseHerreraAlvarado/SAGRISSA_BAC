using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Sagrisa.API.Controllers;
using Sagrisa.Application.Interfaces.Repositories;
using Sagrisa.Domain.Common;
using Sagrisa.Domain.Entities;
using Sagrisa.Domain.Enums;

namespace Sagrisa.UnitTests.Controllers;

public sealed class AccountsControllerTests
{
    private static AccountsController CreateController(
        string role,
        string codVendedor,
        IEnumerable<Cliente> clientes,
        IEnumerable<Factura>? facturas = null)
    {
        var facturaList = facturas?.ToList() ?? [];
        var facturaRepo = new Mock<IFacturaRepository>();
        facturaRepo.Setup(x => x.ObtenerTodosAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(facturaList);
        facturaRepo.Setup(x => x.ObtenerPorClientesAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<string> codes, int page, int size, CancellationToken _) => new PagedResult<Factura>
            {
                Items = facturaList.Where(f => codes.Contains(f.CodCliente)).ToList(),
                PageNumber = page,
                PageSize = size,
                TotalCount = facturaList.Count(f => codes.Contains(f.CodCliente))
            });

        var pedidoRepo = new Mock<IPedidoRepository>();
        pedidoRepo.Setup(x => x.ObtenerTodosAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var clienteRepo = new Mock<IClienteRepository>();
        clienteRepo.Setup(x => x.ObtenerTodosAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(clientes.ToList());

        var cobroRepo = new Mock<ICobroRepository>();
        cobroRepo.Setup(x => x.ObtenerTodosAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var usuarioRepo = new Mock<IUsuarioRepository>();
        usuarioRepo.Setup(x => x.ObtenerTodosAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var controller = new AccountsController(
            facturaRepo.Object,
            pedidoRepo.Object,
            clienteRepo.Object,
            cobroRepo.Object,
            usuarioRepo.Object);

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                [
                    new Claim(ClaimTypes.Role, role),
                    new Claim("codVendedor", codVendedor)
                ], "test"))
            }
        };

        return controller;
    }

    [Fact]
    public async Task ObtenerResumen_VendedorSinCodCliente_RetornaCarteraConsolidadaDeSusClientes()
    {
        var clientes = new[]
        {
            new Cliente { CodCliente = "SVC7320", NomCliente = "CLIENTE PROPIO", Vendedor = "SVAARTEAGA", MontoCredito = 10000m },
            new Cliente { CodCliente = "SVC1931", NomCliente = "CLIENTE AJENO", Vendedor = "SVCRAMI", MontoCredito = 50000m }
        };
        var facturas = new[]
        {
            new Factura { NumFactura = "FAC-1", CodCliente = "SVC7320", TotalFactura = 2500m, Saldo = 2500m, Status = InvoiceStatus.Overdue, FechaVencimiento = DateTime.UtcNow.AddDays(-10) },
            new Factura { NumFactura = "FAC-2", CodCliente = "SVC1931", TotalFactura = 15000m, Saldo = 15000m, Status = InvoiceStatus.Overdue, FechaVencimiento = DateTime.UtcNow.AddDays(-10) }
        };

        var controller = CreateController("Vendedor", "SVAARTEAGA", clientes, facturas);

        var result = await controller.ObtenerResumen(null, CancellationToken.None);
        var okResult = Assert.IsType<OkObjectResult>(result);

        var json = JsonSerializer.Serialize(okResult.Value);
        using var doc = JsonDocument.Parse(json);
        var data = doc.RootElement.GetProperty("data");

        Assert.Equal(10000m, data.GetProperty("CreditLine").GetDecimal());
        Assert.Equal(2500m, data.GetProperty("TotalDebt").GetDecimal());
        Assert.Equal(7500m, data.GetProperty("AvailableCredit").GetDecimal());
        Assert.Equal(1, data.GetProperty("PendingInvoices").GetInt32());
    }

    [Fact]
    public async Task ObtenerResumen_VendedorConCodClienteAjeno_RetornaForbid()
    {
        var clientes = new[]
        {
            new Cliente { CodCliente = "SVC7320", NomCliente = "CLIENTE PROPIO", Vendedor = "SVAARTEAGA" },
            new Cliente { CodCliente = "SVC1931", NomCliente = "CLIENTE AJENO", Vendedor = "SVCRAMI" }
        };

        var controller = CreateController("Vendedor", "SVAARTEAGA", clientes);

        var result = await controller.ObtenerResumen("SVC1931", CancellationToken.None);

        Assert.IsType<ForbidResult>(result);
    }

    [Fact]
    public async Task ObtenerResumen_GerenteDeOtraDivision_RetornaForbid()
    {
        var facturaRepo = new Mock<IFacturaRepository>();
        facturaRepo.Setup(x => x.ObtenerTodosAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var pedidoRepo = new Mock<IPedidoRepository>();
        pedidoRepo.Setup(x => x.ObtenerTodosAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var cobroRepo = new Mock<ICobroRepository>();
        cobroRepo.Setup(x => x.ObtenerTodosAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);

        var clienteRepo = new Mock<IClienteRepository>();
        clienteRepo.Setup(x => x.ObtenerTodosAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new Cliente { CodCliente = "CLI-AGR", Vendedor = "VEND-AGR" },
                new Cliente { CodCliente = "CLI-VET", Vendedor = "VEND-VET" }
            ]);

        var usuarioRepo = new Mock<IUsuarioRepository>();
        usuarioRepo.Setup(x => x.ObtenerTodosAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new Usuario { Dui = "90000010-1", CodVendedor = "VEND-AGR", Division = "Agrícola" },
                new Usuario { Dui = "90000020-2", CodVendedor = "VEND-VET", Division = "Veterinaria" }
            ]);

        var controller = new AccountsController(
            facturaRepo.Object,
            pedidoRepo.Object,
            clienteRepo.Object,
            cobroRepo.Object,
            usuarioRepo.Object);
        controller.ControllerContext = new ControllerContext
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
        };

        var result = await controller.ObtenerResumen("CLI-VET", CancellationToken.None);

        Assert.IsType<ForbidResult>(result);
    }
}
