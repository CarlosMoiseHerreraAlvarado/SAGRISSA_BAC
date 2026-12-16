using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Moq;
using Sagrisa.API.Controllers;
using Sagrisa.Application.Common;
using Sagrisa.Application.DTOs.Auth;
using Sagrisa.Application.DTOs.Cobros;
using Sagrisa.Application.Interfaces.Repositories;
using Sagrisa.Application.Interfaces.Services;
using Sagrisa.Domain.Common;
using Sagrisa.Domain.Entities;
using Sagrisa.Domain.Enums;
using Sagrisa.Infrastructure.Persistence;
using Sagrisa.Infrastructure.Repositories;
using Sagrisa.Infrastructure.Repositories.SqlServer;
using Sagrisa.Infrastructure.Services;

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

    [Fact]
    public async Task CobrosController_RechazaFacturasDuplicadasEnElMismoRequest()
    {
        var facturaId = Guid.NewGuid();
        var facturaRepo = new Mock<IFacturaRepository>();
        facturaRepo.Setup(x => x.ObtenerPorIdAsync(facturaId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Factura
            {
                Id = facturaId,
                NumFactura = "FAEL0099101",
                CodCliente = "SVC9910",
                TotalFactura = 200m,
                Saldo = 200m,
                Status = InvoiceStatus.Pending
            });

        var clienteRepo = new Mock<IClienteRepository>();
        var cliente = new Cliente { CodCliente = "SVC9910", NomCliente = "CLIENTE DUP", Vendedor = "SVWLOBO" };
        clienteRepo.Setup(x => x.ObtenerTodosAsync(It.IsAny<CancellationToken>())).ReturnsAsync([cliente]);
        clienteRepo.Setup(x => x.ObtenerPorCodigoAsync("SVC9910", It.IsAny<CancellationToken>())).ReturnsAsync(cliente);

        var usuarioRepo = new Mock<IUsuarioRepository>();
        usuarioRepo.Setup(x => x.ObtenerTodosAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);

        var controller = new CobrosController(new CobroRepository(), facturaRepo.Object, clienteRepo.Object, usuarioRepo.Object)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                    [
                        new Claim(ClaimTypes.Role, "Vendedor"),
                        new Claim("codVendedor", "SVWLOBO")
                    ], "test"))
                }
            }
        };

        var req = new RegistrarCobroRequest
        {
            Id = Guid.NewGuid(),
            CodCliente = "SVC9910",
            Facturas =
            [
                new RegistrarCobroFacturaItem { FacturaId = facturaId, NumFactura = "FAEL0099101", MontoAbono = 120m },
                new RegistrarCobroFacturaItem { FacturaId = facturaId, NumFactura = "FAEL0099101", MontoAbono = 120m }
            ],
            Pagos = [new RegistrarCobroPagoItem { Tipo = "efectivo", Monto = 240m }]
        };

        var res = await controller.Registrar(req, CancellationToken.None);
        var bad = Assert.IsType<BadRequestObjectResult>(res);
        Assert.Contains("duplicada", JsonSerializer.Serialize(bad.Value), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CobrosController_DescuentaAbonosEnTransito_PermiteIdempotenciaYBloquearSobreAbonoConOtroId()
    {
        var cobroRepo = new CobroRepository();
        var facturaId = Guid.NewGuid();
        var factura = new Factura
        {
            Id = facturaId,
            NumFactura = "FAEL0099202",
            CodCliente = "SVC9920",
            TotalFactura = 500m,
            Saldo = 500m,
            FechaEmision = new DateTime(2026, 12, 10, 0, 0, 0, DateTimeKind.Utc),
            Status = InvoiceStatus.Overdue
        };

        var facturaRepo = new Mock<IFacturaRepository>();
        facturaRepo.Setup(x => x.ObtenerPorIdAsync(facturaId, It.IsAny<CancellationToken>())).ReturnsAsync(factura);
        facturaRepo.Setup(x => x.ObtenerPaginadoAsync(1, 200, "SVC9920", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedResult<Factura> { Items = [factura], PageNumber = 1, PageSize = 200, TotalCount = 1 });

        var clienteRepo = new Mock<IClienteRepository>();
        var cliente = new Cliente { CodCliente = "SVC9920", NomCliente = "CLIENTE SALDOS", Vendedor = "SVWLOBO" };
        clienteRepo.Setup(x => x.ObtenerTodosAsync(It.IsAny<CancellationToken>())).ReturnsAsync([cliente]);
        clienteRepo.Setup(x => x.ObtenerPorCodigoAsync("SVC9920", It.IsAny<CancellationToken>())).ReturnsAsync(cliente);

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
                        new Claim("codVendedor", "SVWLOBO")
                    ], "test"))
                }
            }
        };

        var firstId = Guid.NewGuid();
        var firstReq = new RegistrarCobroRequest
        {
            Id = firstId,
            CodCliente = "SVC9920",
            Facturas = [new RegistrarCobroFacturaItem { FacturaId = facturaId, NumFactura = "FAEL0099202", MontoAbono = 350m }],
            Pagos = [new RegistrarCobroPagoItem { Tipo = "efectivo", Monto = 350m }]
        };

        // 1. Primer abono de $350 sobre $500 -> 201 Created
        var r1 = Assert.IsType<ObjectResult>(await controller.Registrar(firstReq, CancellationToken.None));
        Assert.Equal(StatusCodes.Status201Created, r1.StatusCode);

        // 2. Pending-invoices refleja de inmediato $150.00 disponibles aunque GP siga en $500.00
        var pendOk = Assert.IsType<OkObjectResult>(await controller.ObtenerFacturasPendientes("SVC9920", CancellationToken.None));
        using (var pendDoc = JsonDocument.Parse(JsonSerializer.Serialize(pendOk.Value)))
        {
            var arr = pendDoc.RootElement.GetProperty("data");
            Assert.Equal(1, arr.GetArrayLength());
            Assert.Equal(150m, arr[0].GetProperty("balance").GetDecimal());
        }

        // 3. Reintento idempotente con el MISMO Id ($350) sigue devolviendo 200 OK y NO falla por saldo
        var r1Retry = Assert.IsType<OkObjectResult>(await controller.Registrar(firstReq, CancellationToken.None));
        Assert.Equal(StatusCodes.Status200OK, r1Retry.StatusCode);

        // 4. Nuevo cobro con OTRO Id intentando $200 (> $150 disponibles) -> 400 BadRequest
        var overReq = new RegistrarCobroRequest
        {
            Id = Guid.NewGuid(),
            CodCliente = "SVC9920",
            Facturas = [new RegistrarCobroFacturaItem { FacturaId = facturaId, NumFactura = "FAEL0099202", MontoAbono = 200m }],
            Pagos = [new RegistrarCobroPagoItem { Tipo = "efectivo", Monto = 200m }]
        };
        Assert.IsType<BadRequestObjectResult>(await controller.Registrar(overReq, CancellationToken.None));

        // 5. Segundo cobro con OTRO Id por el remanente exacto ($150) -> 201 Created y la factura sale de pending-invoices
        var remReq = new RegistrarCobroRequest
        {
            Id = Guid.NewGuid(),
            CodCliente = "SVC9920",
            Facturas = [new RegistrarCobroFacturaItem { FacturaId = facturaId, NumFactura = "FAEL0099202", MontoAbono = 150m }],
            Pagos = [new RegistrarCobroPagoItem { Tipo = "efectivo", Monto = 150m }]
        };
        var r2 = Assert.IsType<ObjectResult>(await controller.Registrar(remReq, CancellationToken.None));
        Assert.Equal(StatusCodes.Status201Created, r2.StatusCode);

        var pendEmpty = Assert.IsType<OkObjectResult>(await controller.ObtenerFacturasPendientes("SVC9920", CancellationToken.None));
        using (var emptyDoc = JsonDocument.Parse(JsonSerializer.Serialize(pendEmpty.Value)))
        {
            Assert.Equal(0, emptyDoc.RootElement.GetProperty("data").GetArrayLength());
        }
    }

    [Fact]
    public async Task SqlServerCobroRepository_VentanaPending_EsperaResolucionOBloqueaCon409YNuncaLiberaPostCommit()
    {
        var dbOptions = new DbContextOptionsBuilder<SagrisaDbContext>()
            .UseSqlServer("Server=(localdb)\\mssqllocaldb;Database=UnusedUnitTestDb;Trusted_Connection=True;")
            .Options;
        await using var db = new SagrisaDbContext(dbOptions);
        var store = new InMemoryPwaMetadataStore();
        var persistExecutions = 0;

        var repo = new SqlServerCobroRepository(db, store)
        {
            PendingPollMaxAttempts = 6,
            PendingPollDelayMs = 20,
            CustomPersistOverride = (cmd, _) =>
            {
                Interlocked.Increment(ref persistExecutions);
                var corr = "CI009999";
                var cobro = new Cobro
                {
                    Id = cmd.IdempotencyId,
                    CodCliente = cmd.CodCliente,
                    NumFactura = cmd.Lineas[0].NumFactura,
                    Monto = cmd.MontoTotal,
                    Referencia = $"{corr}|Efectivo-1"
                };
                return Task.FromResult<(string, IReadOnlyList<Cobro>)>((corr, [cobro]));
            }
        };

        // Caso A: Otro hilo ya reservó "PENDING" y lo resuelve 40 ms después -> espera y devuelve IsDuplicate=true sin insertar segunda fila.
        var concurrentId = Guid.NewGuid();
        Assert.True(await store.TryReserveIdempotencyAsync("cobro", concurrentId, "PENDING"));

        var cmdConcurrent = BuildSampleCommand(concurrentId, "SVC9930", "FAEL0099301", 75m);
        _ = Task.Run(async () =>
        {
            await Task.Delay(40);
            await store.UpdateIdempotencyReferenceAsync("cobro", concurrentId, "CI009901");
        });

        var resolved = await repo.RegistrarReciboAsync(cmdConcurrent, CancellationToken.None);
        Assert.True(resolved.IsDuplicate);
        Assert.Equal("CI009901", resolved.Correlativo);
        Assert.Equal(0, persistExecutions);

        // Caso B: Si permanece en "PENDING" tras agotar el polling -> lanza CobroEnProcesoException (409) y jamás inserta duplicado.
        var stuckId = Guid.NewGuid();
        Assert.True(await store.TryReserveIdempotencyAsync("cobro", stuckId, "PENDING"));
        await Assert.ThrowsAsync<CobroEnProcesoException>(() =>
            repo.RegistrarReciboAsync(BuildSampleCommand(stuckId, "SVC9930", "FAEL0099302", 80m), CancellationToken.None));
        Assert.Equal(0, persistExecutions);

        // Caso C: Fallo en UpdateIdempotencyReferenceAsync DESPUÉS del commit -> NO llama ReleaseIdempotencyAsync ni lanza error.
        var postCommitId = Guid.NewGuid();
        var mockStore = new Mock<IPwaMetadataStore>();
        mockStore.Setup(x => x.TryReserveIdempotencyAsync("cobro", postCommitId, "PENDING", It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        mockStore.Setup(x => x.UpdateIdempotencyReferenceAsync("cobro", It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Simulated Table Storage transient failure post-commit"));

        var repoFaultyMeta = new SqlServerCobroRepository(db, mockStore.Object)
        {
            CustomPersistOverride = (cmd, _) => Task.FromResult<(string, IReadOnlyList<Cobro>)>(
                ("CI009903", [new Cobro { Id = cmd.IdempotencyId, CodCliente = cmd.CodCliente, Monto = cmd.MontoTotal }]))
        };
        var committed = await repoFaultyMeta.RegistrarReciboAsync(BuildSampleCommand(postCommitId, "SVC9930", "FAEL0099303", 95m), CancellationToken.None);
        Assert.False(committed.IsDuplicate);
        Assert.Equal("CI009903", committed.Correlativo);
        mockStore.Verify(x => x.ReleaseIdempotencyAsync("cobro", postCommitId, It.IsAny<CancellationToken>()), Times.Never);

        // Caso D: Fallo en SQL ANTES del commit -> SÍ llama ReleaseIdempotencyAsync para permitir reintento limpio.
        var preCommitFailId = Guid.NewGuid();
        var repoPreCommitFail = new SqlServerCobroRepository(db, store)
        {
            CustomPersistOverride = (_, _) => throw new InvalidOperationException("Simulated SQL rollback before commit")
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            repoPreCommitFail.RegistrarReciboAsync(BuildSampleCommand(preCommitFailId, "SVC9930", "FAEL0099304", 50m), CancellationToken.None));
        Assert.Null(await store.GetIdempotencyReferenceAsync("cobro", preCommitFailId));
    }

    private static CalenReciboCommand BuildSampleCommand(Guid id, string codCliente, string numFactura, decimal monto) =>
        new(
            IdempotencyId: id,
            CodCliente: codCliente,
            NombreCliente: "CLIENTE TEST",
            CodVendedor: "SVWLOBO",
            MontoTotal: monto,
            MontoLetras: MontoEnLetrasHelper.Convertir(monto),
            Observaciones: null,
            Correo: null,
            Latitud: null,
            Longitud: null,
            FirmaClienteBytes: null,
            FirmaVendedorBytes: null,
            ComprobanteRutaPrincipal: null,
            FirmaDataUrlPrincipal: null,
            Lineas:
            [
                new CalenFacturaLineaCommand(
                    new GuidCobroPair(id, Guid.NewGuid(), monto, PaymentMethod.Efectivo, "EFECTIVO"),
                    numFactura,
                    monto,
                    monto,
                    0m,
                    "Efectivo",
                    null,
                    "Efectivo-1",
                    monto)
            ],
            Evidencias: []);
}
