using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Sagrisa.API.Controllers;
using Sagrisa.Application.Interfaces.Repositories;
using Sagrisa.Domain.Entities;
using Sagrisa.Domain.Enums;

namespace Sagrisa.UnitTests.Controllers;

public sealed class ManagementControllerTests
{
    [Fact]
    public async Task ApprovalDecision_SupervisorDeOtroEquipo_NoActualizaPedido()
    {
        var targetOrder = new Pedido
        {
            Id = Guid.NewGuid(),
            NumPedido = "ORD-OTHER",
            CodVendedor = "SELLER-OTHER",
            Estatus = "Pendiente"
        };
        var pedidos = new Mock<IPedidoRepository>();
        pedidos.Setup(x => x.ObtenerPorNumeroAsync(targetOrder.NumPedido, It.IsAny<CancellationToken>()))
            .ReturnsAsync(targetOrder);
        pedidos.Setup(x => x.ObtenerTodosAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([targetOrder]);

        var usuarios = new Mock<IUsuarioRepository>();
        usuarios.Setup(x => x.ObtenerTodosAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Usuario
            {
                Dui = "90000002-2",
                CodVendedor = targetOrder.CodVendedor,
                SupervisadoPor = "90000003-3"
            }]);

        var controller = new ManagementController(
            pedidos.Object,
            usuarios.Object,
            Mock.Of<IClienteRepository>(),
            Mock.Of<IFacturaRepository>(),
            Mock.Of<ICobroRepository>(),
            Mock.Of<IAprobacionRepository>(),
            Mock.Of<IAuditEventRepository>(),
            Mock.Of<IMetaRepository>());
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                [
                    new Claim("dui", "90000001-1"),
                    new Claim(ClaimTypes.Role, "Supervisor")
                ], "test"))
            }
        };

        var result = await controller.ApprovalDecision(
            targetOrder.NumPedido,
            new ApprovalDecisionRequest { Decision = "approve" },
            CancellationToken.None);

        Assert.IsType<ForbidResult>(result);
        pedidos.Verify(
            x => x.ActualizarEstadoAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task Analytics_GerenteAgricola_FiltraPorAreaAgricola()
    {
        var orderAgricola = new Pedido
        {
            Id = Guid.NewGuid(),
            NumPedido = "ORD-AGR",
            CodVendedor = "VEND-AGR",
            FechaPedido = DateTime.UtcNow,
            TotalPedido = 500m,
            Status = OrderStatus.Approved,
            Estatus = "Aprobado",
            Pais = "SV",
            Detalles = []
        };
        var orderVeterinaria = new Pedido
        {
            Id = Guid.NewGuid(),
            NumPedido = "ORD-VET",
            CodVendedor = "VEND-VET",
            FechaPedido = DateTime.UtcNow,
            TotalPedido = 1200m,
            Status = OrderStatus.Approved,
            Estatus = "Aprobado",
            Pais = "SV",
            Detalles = []
        };

        var pedidos = new Mock<IPedidoRepository>();
        pedidos.Setup(x => x.ObtenerTodosAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([orderAgricola, orderVeterinaria]);

        var usuarios = new Mock<IUsuarioRepository>();
        usuarios.Setup(x => x.ObtenerTodosAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new Usuario { CodVendedor = "VEND-AGR", Division = "AGRICOLA", Nombre = "Vendedor Agrícola" },
                new Usuario { CodVendedor = "VEND-VET", Division = "VETERINARIA", Nombre = "Vendedor Veterinaria" }
            ]);

        var facturas = new Mock<IFacturaRepository>();
        facturas.Setup(x => x.ObtenerTodosAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var cobros = new Mock<ICobroRepository>();
        cobros.Setup(x => x.ObtenerTodosAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var controller = new ManagementController(
            pedidos.Object,
            usuarios.Object,
            Mock.Of<IClienteRepository>(),
            facturas.Object,
            cobros.Object,
            Mock.Of<IAprobacionRepository>(),
            Mock.Of<IAuditEventRepository>(),
            Mock.Of<IMetaRepository>());

        // Gerente con Claim de Division "AGRICOLA"
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                [
                    new Claim("dui", "12345678-9"),
                    new Claim(ClaimTypes.Role, "Gerente"),
                    new Claim("division", "AGRICOLA")
                ], "test"))
            }
        };

        var result = await controller.Analytics(null, CancellationToken.None);
        var okResult = Assert.IsType<OkObjectResult>(result);

        var json = JsonSerializer.Serialize(okResult.Value);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.True(root.GetProperty("success").GetBoolean());
        var data = root.GetProperty("data");
        Assert.Equal(500m, data.GetProperty("totalRevenue").GetDecimal());
        Assert.Equal(1, data.GetProperty("totalOrders").GetInt32());
    }

    [Fact]
    public async Task Team_BusquedaPorVendedor_FiltraPorNombreOCodigo()
    {
        var usuarios = new Mock<IUsuarioRepository>();
        usuarios.Setup(x => x.ObtenerTodosAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new Usuario { Id = Guid.NewGuid(), CodVendedor = "SVWLOBO", Nombre = "Walter Wilfredo Lobo", Division = "VETERINARIA" },
                new Usuario { Id = Guid.NewGuid(), CodVendedor = "SVJPEREZ", Nombre = "Juan Perez", Division = "AGRICOLA" }
            ]);

        var pedidos = new Mock<IPedidoRepository>();
        pedidos.Setup(x => x.ObtenerTodosAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var controller = new ManagementController(
            pedidos.Object,
            usuarios.Object,
            Mock.Of<IClienteRepository>(),
            Mock.Of<IFacturaRepository>(),
            Mock.Of<ICobroRepository>(),
            Mock.Of<IAprobacionRepository>(),
            Mock.Of<IAuditEventRepository>(),
            Mock.Of<IMetaRepository>());

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                [
                    new Claim("dui", "12345678-9"),
                    new Claim(ClaimTypes.Role, "Admin")
                ], "test"))
            }
        };

        var result = await controller.Team("lobo", null, cancellationToken: CancellationToken.None);
        var okResult = Assert.IsType<OkObjectResult>(result);

        var json = JsonSerializer.Serialize(okResult.Value);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.True(root.GetProperty("success").GetBoolean());
        Assert.Equal(1, root.GetProperty("data").GetArrayLength());
    }

    [Fact]
    public async Task Analytics_Director_RetornaMetricasDirector()
    {
        var pedidoRepo = new Mock<IPedidoRepository>();
        pedidoRepo.Setup(r => r.ObtenerTodosAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new Pedido
                {
                    NumPedido = "P-100",
                    CodCliente = "SVC0941",
                    CodVendedor = "SVLCHIQUILLO",
                    Pais = "SV",
                    FechaPedido = DateTime.UtcNow,
                    TotalPedido = 1250m,
                    Status = OrderStatus.PendingApproval,
                    Estatus = "Pendiente",
                    Detalles = [new PedidoDetalle { CodProducto = "SKU-1", NomProducto = "Producto A", Cantidad = 5, PrecioUnitario = 250m, PrecioTotal = 1250m }]
                }
            ]);

        var clienteRepo = new Mock<IClienteRepository>();
        clienteRepo.Setup(r => r.ObtenerTodosAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Cliente { CodCliente = "SVC0941", NomCliente = "Cliente Real SV", Clase = "DIRECTO" }]);

        var metaRepo = new Mock<IMetaRepository>();
        metaRepo.Setup(r => r.ObtenerRendimientoRealAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<IReadOnlyCollection<string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RendimientoRealResultado(
                [new VentaMetaMensual("SV", "USD", "SVLCHIQUILLO", "AGR", DateTime.UtcNow.Year, DateTime.UtcNow.Month, 5000m, 6000m)],
                []));

        var controller = new ManagementController(
            pedidoRepo.Object,
            Mock.Of<IUsuarioRepository>(),
            clienteRepo.Object,
            Mock.Of<IFacturaRepository>(),
            Mock.Of<ICobroRepository>(),
            Mock.Of<IAprobacionRepository>(),
            Mock.Of<IAuditEventRepository>(),
            metaRepo.Object);

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                [
                    new Claim("dui", "11111111-1"),
                    new Claim(ClaimTypes.Role, "Director")
                ], "test"))
            }
        };

        var result = await controller.Analytics(null, CancellationToken.None);
        var okResult = Assert.IsType<OkObjectResult>(result);

        var json = JsonSerializer.Serialize(okResult.Value);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.True(root.GetProperty("success").GetBoolean());
        var data = root.GetProperty("data");
        Assert.True(data.TryGetProperty("regionalCollections", out var regCol));
        Assert.True(data.TryGetProperty("topClients", out var topCli));
        Assert.True(data.TryGetProperty("articleClasses", out var artCls));
        Assert.True(data.TryGetProperty("budgetByCountry", out var budCou));
        Assert.True(data.TryGetProperty("budgetByArea", out var budArea));

        Assert.Equal(2, regCol.GetArrayLength());
        Assert.Equal(1, topCli.GetArrayLength());
        Assert.Equal(1, artCls.GetArrayLength());
        Assert.Equal(1, budCou.GetArrayLength());
        Assert.Equal(1, budArea.GetArrayLength());
    }

    [Fact]
    public void ApprovalDecision_AtributoAuthorize_RestringidoSoloAAdminYGerente()
    {
        var decisionMethod = typeof(ManagementController).GetMethod(nameof(ManagementController.ApprovalDecision));
        var approvalsMethod = typeof(ManagementController).GetMethod(nameof(ManagementController.Approvals));

        Assert.NotNull(decisionMethod);
        Assert.NotNull(approvalsMethod);

        var decisionAuth = decisionMethod!.GetCustomAttribute<AuthorizeAttribute>();
        var approvalsAuth = approvalsMethod!.GetCustomAttribute<AuthorizeAttribute>();

        Assert.NotNull(decisionAuth);
        Assert.Equal("Admin,Gerente", decisionAuth!.Roles);

        Assert.NotNull(approvalsAuth);
        Assert.Equal("Admin,Gerente,Supervisor", approvalsAuth!.Roles);
        Assert.DoesNotContain("Director", approvalsAuth.Roles!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Goals_VendedorSinMetasPersonales_RetornaListaVaciaSinFallbackDe780Mil()
    {
        var metasRepo = new Mock<IMetaRepository>();
        metasRepo.Setup(x => x.ObtenerAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new MetaComercial
                {
                    Id = Guid.NewGuid(),
                    VendedorCodigo = "OTRO-VEND",
                    DivisionCodigo = "Agrícola",
                    PeriodoTipo = "mensual",
                    Proyeccion = 50000m,
                    PeriodoInicio = DateTime.UtcNow.AddDays(-5),
                    PeriodoFin = DateTime.UtcNow.AddDays(25)
                }
            ]);

        var pedidosRepo = new Mock<IPedidoRepository>();
        pedidosRepo.Setup(x => x.ObtenerTodosAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var usuariosRepo = new Mock<IUsuarioRepository>();
        usuariosRepo.Setup(x => x.ObtenerTodosAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var cobrosRepo = new Mock<ICobroRepository>();
        cobrosRepo.Setup(x => x.ObtenerTodosAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);

        var controller = new ManagementController(
            pedidosRepo.Object,
            usuariosRepo.Object,
            Mock.Of<IClienteRepository>(),
            Mock.Of<IFacturaRepository>(),
            cobrosRepo.Object,
            Mock.Of<IAprobacionRepository>(),
            Mock.Of<IAuditEventRepository>(),
            metasRepo.Object);
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                [
                    new Claim("codVendedor", "SVAARTEAGA"),
                    new Claim(ClaimTypes.Role, "Vendedor")
                ], "test"))
            }
        };

        var result = await controller.Goals(periodo: "mensual", cancellationToken: CancellationToken.None);
        var okResult = Assert.IsType<OkObjectResult>(result);

        var json = JsonSerializer.Serialize(okResult.Value);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.True(root.GetProperty("success").GetBoolean());
        Assert.Equal(0, root.GetProperty("data").GetArrayLength());
    }

    [Fact]
    public async Task Goals_VendedorConMetas_FiltraSoloMetasDelVendedor()
    {
        var metasRepo = new Mock<IMetaRepository>();
        metasRepo.Setup(x => x.ObtenerAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new MetaComercial
                {
                    Id = Guid.NewGuid(),
                    VendedorCodigo = "SVAARTEAGA",
                    DivisionCodigo = "Agrícola",
                    PeriodoTipo = "mensual",
                    Proyeccion = 25000m,
                    PeriodoInicio = DateTime.UtcNow.AddDays(-5),
                    PeriodoFin = DateTime.UtcNow.AddDays(25)
                },
                new MetaComercial
                {
                    Id = Guid.NewGuid(),
                    VendedorCodigo = "SVCRAMI",
                    DivisionCodigo = "Veterinaria",
                    PeriodoTipo = "mensual",
                    Proyeccion = 90000m,
                    PeriodoInicio = DateTime.UtcNow.AddDays(-5),
                    PeriodoFin = DateTime.UtcNow.AddDays(25)
                }
            ]);

        var pedidosRepo = new Mock<IPedidoRepository>();
        pedidosRepo.Setup(x => x.ObtenerTodosAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var usuariosRepo = new Mock<IUsuarioRepository>();
        usuariosRepo.Setup(x => x.ObtenerTodosAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var cobrosRepo = new Mock<ICobroRepository>();
        cobrosRepo.Setup(x => x.ObtenerTodosAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);

        var controller = new ManagementController(
            pedidosRepo.Object,
            usuariosRepo.Object,
            Mock.Of<IClienteRepository>(),
            Mock.Of<IFacturaRepository>(),
            cobrosRepo.Object,
            Mock.Of<IAprobacionRepository>(),
            Mock.Of<IAuditEventRepository>(),
            metasRepo.Object);
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                [
                    new Claim("codVendedor", "SVAARTEAGA"),
                    new Claim(ClaimTypes.Role, "Vendedor")
                ], "test"))
            }
        };

        var result = await controller.Goals(periodo: "mensual", cancellationToken: CancellationToken.None);
        var okResult = Assert.IsType<OkObjectResult>(result);

        var json = JsonSerializer.Serialize(okResult.Value);
        using var doc = JsonDocument.Parse(json);
        var data = doc.RootElement.GetProperty("data");

        Assert.Equal(1, data.GetArrayLength());
        Assert.Equal("Agrícola", data[0].GetProperty("name").GetString());
        Assert.Equal(25000m, data[0].GetProperty("target").GetDecimal());
    }

    [Fact]
    public async Task ApprovalDecision_GerenteDeOtraDivision_RetornaForbidYSinActualizar()
    {
        var targetOrder = new Pedido
        {
            Id = Guid.NewGuid(),
            NumPedido = "ORD-VET-99",
            CodVendedor = "VEND-VET",
            Estatus = "Pendiente"
        };
        var pedidos = new Mock<IPedidoRepository>();
        pedidos.Setup(x => x.ObtenerPorNumeroAsync(targetOrder.NumPedido, It.IsAny<CancellationToken>()))
            .ReturnsAsync(targetOrder);
        pedidos.Setup(x => x.ObtenerTodosAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([targetOrder]);

        var usuarios = new Mock<IUsuarioRepository>();
        usuarios.Setup(x => x.ObtenerTodosAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new Usuario { Dui = "90000010-1", CodVendedor = "VEND-AGR", Division = "Agrícola" },
                new Usuario { Dui = "90000020-2", CodVendedor = "VEND-VET", Division = "Veterinaria" }
            ]);

        var controller = new ManagementController(
            pedidos.Object,
            usuarios.Object,
            Mock.Of<IClienteRepository>(),
            Mock.Of<IFacturaRepository>(),
            Mock.Of<ICobroRepository>(),
            Mock.Of<IAprobacionRepository>(),
            Mock.Of<IAuditEventRepository>(),
            Mock.Of<IMetaRepository>());
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                [
                    new Claim("dui", "80000001-1"),
                    new Claim("division", "Agrícola"),
                    new Claim(ClaimTypes.Role, "Gerente")
                ], "test"))
            }
        };

        var result = await controller.ApprovalDecision(
            targetOrder.NumPedido,
            new ApprovalDecisionRequest { Decision = "approve" },
            CancellationToken.None);

        Assert.IsType<ForbidResult>(result);
        pedidos.Verify(
            x => x.ActualizarEstadoAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task DownloadReport_GerenteAgricola_SoloIncluyeFacturasDeSuDivision()
    {
        var usuarios = new Mock<IUsuarioRepository>();
        usuarios.Setup(x => x.ObtenerTodosAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new Usuario { Dui = "90000010-1", CodVendedor = "VEND-AGR", Division = "Agrícola" },
                new Usuario { Dui = "90000020-2", CodVendedor = "VEND-VET", Division = "Veterinaria" }
            ]);

        var clientes = new Mock<IClienteRepository>();
        clientes.Setup(x => x.ObtenerTodosAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new Cliente { CodCliente = "CLI-AGR", Vendedor = "VEND-AGR" },
                new Cliente { CodCliente = "CLI-VET", Vendedor = "VEND-VET" }
            ]);

        var facturas = new Mock<IFacturaRepository>();
        facturas.Setup(x => x.ObtenerTodosAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new Factura { NumFactura = "FAC-AGR-1", CodCliente = "CLI-AGR", TotalFactura = 100m, Saldo = 100m },
                new Factura { NumFactura = "FAC-VET-2", CodCliente = "CLI-VET", TotalFactura = 500m, Saldo = 500m }
            ]);

        var controller = new ManagementController(
            Mock.Of<IPedidoRepository>(),
            usuarios.Object,
            clientes.Object,
            facturas.Object,
            Mock.Of<ICobroRepository>(),
            Mock.Of<IAprobacionRepository>(),
            Mock.Of<IAuditEventRepository>(),
            Mock.Of<IMetaRepository>());
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                [
                    new Claim("dui", "80000001-1"),
                    new Claim("division", "Agrícola"),
                    new Claim(ClaimTypes.Role, "Gerente")
                ], "test"))
            }
        };

        var result = await controller.DownloadReport("invoices", CancellationToken.None);
        var file = Assert.IsType<FileContentResult>(result);
        var csv = System.Text.Encoding.UTF8.GetString(file.FileContents);

        Assert.Contains("FAC-AGR-1", csv);
        Assert.DoesNotContain("FAC-VET-2", csv);
    }

    [Theory]
    [InlineData("Director")]
    [InlineData("Gerente")]
    [InlineData("Supervisor")]
    [InlineData("Admin")]
    public async Task Goals_PeriodoVacioSinMetasNiVentasReales_RetornaListaVaciaSinFallbackDe780Mil(string role)
    {
        var metasRepo = new Mock<IMetaRepository>();
        metasRepo.Setup(x => x.ObtenerAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        metasRepo.Setup(x => x.ObtenerRendimientoRealAsync(
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<IReadOnlyCollection<string>?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(RendimientoRealResultado.Empty);

        var pedidosRepo = new Mock<IPedidoRepository>();
        var usuariosRepo = new Mock<IUsuarioRepository>();
        usuariosRepo.Setup(x => x.ObtenerTodosAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var cobrosRepo = new Mock<ICobroRepository>();

        var controller = new ManagementController(
            pedidosRepo.Object,
            usuariosRepo.Object,
            Mock.Of<IClienteRepository>(),
            Mock.Of<IFacturaRepository>(),
            cobrosRepo.Object,
            Mock.Of<IAprobacionRepository>(),
            Mock.Of<IAuditEventRepository>(),
            metasRepo.Object);

        var claims = new List<Claim>
        {
            new("dui", "70000001-1"),
            new(ClaimTypes.Role, role)
        };
        if (role is "Gerente" or "Supervisor")
        {
            claims.Add(new Claim("division", "Agrícola"));
        }

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test"))
            }
        };

        var result = await controller.Goals(periodo: "mensual", cancellationToken: CancellationToken.None);
        var okResult = Assert.IsType<OkObjectResult>(result);

        var json = JsonSerializer.Serialize(okResult.Value);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.True(root.GetProperty("success").GetBoolean());
        Assert.Equal(0, root.GetProperty("data").GetArrayLength());

        pedidosRepo.Verify(x => x.ObtenerTodosAsync(It.IsAny<CancellationToken>()), Times.Never);
        cobrosRepo.Verify(x => x.ObtenerTodosAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Goals_GerenteConEquipoVacioOVendedorInexistente_PasaCentinelaNoneYNoNull()
    {
        var capturedFilters = new List<IReadOnlyCollection<string>?>();
        var metasRepo = new Mock<IMetaRepository>();
        metasRepo.Setup(x => x.ObtenerAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        metasRepo.Setup(x => x.ObtenerRendimientoRealAsync(
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<IReadOnlyCollection<string>?>(),
                It.IsAny<CancellationToken>()))
            .Callback<int, int, int, IReadOnlyCollection<string>?, CancellationToken>((_, _, _, filter, _) => capturedFilters.Add(filter))
            .ReturnsAsync(RendimientoRealResultado.Empty);

        var usuariosRepo = new Mock<IUsuarioRepository>();
        usuariosRepo.Setup(x => x.ObtenerTodosAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new Usuario { Dui = "90000020-2", CodVendedor = "VEND-VET", Division = "Veterinaria", Nombre = "Vendedor Vet" }
            ]);

        var controller = new ManagementController(
            Mock.Of<IPedidoRepository>(),
            usuariosRepo.Object,
            Mock.Of<IClienteRepository>(),
            Mock.Of<IFacturaRepository>(),
            Mock.Of<ICobroRepository>(),
            Mock.Of<IAprobacionRepository>(),
            Mock.Of<IAuditEventRepository>(),
            metasRepo.Object);

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                [
                    new Claim("dui", "80000001-1"),
                    new Claim("division", "Agrícola"),
                    new Claim(ClaimTypes.Role, "Gerente")
                ], "test"))
            }
        };

        // Caso 1: Gerente sin vendedores en su división (usersBySeller vacío)
        await controller.Goals(periodo: "mensual", cancellationToken: CancellationToken.None);

        // Caso 2: Gerente con vendedores en su división pero consulta ?vendedor=INEXISTENTE
        usuariosRepo.Setup(x => x.ObtenerTodosAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new Usuario { Dui = "90000010-1", CodVendedor = "VEND-AGR", Division = "Agrícola", Nombre = "Vendedor Agr" }
            ]);
        await controller.Goals(vendedor: "INEXISTENTE", periodo: "mensual", cancellationToken: CancellationToken.None);

        Assert.Equal(2, capturedFilters.Count);
        foreach (var filter in capturedFilters)
        {
            Assert.NotNull(filter);
            Assert.Equal(["__NONE__"], filter!);
        }
    }
}
