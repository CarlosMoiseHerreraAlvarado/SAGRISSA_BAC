using Moq;
using Sagrisa.Application.DTOs.Common;
using Sagrisa.Application.DTOs.Pedidos;
using Sagrisa.Application.Interfaces.Repositories;
using Sagrisa.Application.Services;
using Sagrisa.Domain.Common;
using Sagrisa.Domain.Entities;
using Sagrisa.Domain.Enums;

namespace Sagrisa.UnitTests.Services
{
    public class PedidoServiceTests
    {
        private readonly Mock<IPedidoRepository> _pedidoRepoMock;
        private readonly Mock<IClienteRepository> _clienteRepoMock;
        private readonly Mock<IProductoRepository> _productoRepoMock;
        private readonly PedidoService _pedidoService;

        public PedidoServiceTests()
        {
            _pedidoRepoMock = new Mock<IPedidoRepository>();
            _clienteRepoMock = new Mock<IClienteRepository>();
            _productoRepoMock = new Mock<IProductoRepository>();

            _pedidoService = new PedidoService(
                _pedidoRepoMock.Object,
                _clienteRepoMock.Object,
                _productoRepoMock.Object);
        }

        [Fact]
        public async Task CrearPedidoAsync_ClienteBloqueado_RetornaFail()
        {
            // Arrange
            var clienteBloqueado = new Cliente
            {
                CodCliente = "C004",
                HOLD = 1 // Bloqueado
            };

            _clienteRepoMock
                .Setup(r => r.ObtenerPorCodigoAsync("C004", It.IsAny<CancellationToken>()))
                .ReturnsAsync(clienteBloqueado);

            var request = new CrearPedidoDto
            {
                CodCliente = "C004",
                Detalles = [new CrearPedidoDetalleDto { CodProducto = "P001", Cantidad = 1 }]
            };

            // Act
            var result = await _pedidoService.CrearPedidoAsync(request, "GTCMARCOS", CancellationToken.None);

            // Assert
            Assert.False(result.Success);
            Assert.Contains("bloqueado", result.Message, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task CrearPedidoAsync_ProductoInactivo_RetornaFail()
        {
            // Arrange
            var cliente = new Cliente { CodCliente = "C001", HOLD = 0, INACTIVE = 0 };
            var productoInactivo = new Producto { Codigo = "P005", Activo = false, Nombre = "Item Descontinuado" };

            _clienteRepoMock
                .Setup(r => r.ObtenerPorCodigoAsync("C001", It.IsAny<CancellationToken>()))
                .ReturnsAsync(cliente);

            _productoRepoMock
                .Setup(r => r.ObtenerPorCodigoAsync("P005", It.IsAny<CancellationToken>()))
                .ReturnsAsync(productoInactivo);

            var request = new CrearPedidoDto
            {
                CodCliente = "C001",
                Detalles = [new CrearPedidoDetalleDto { CodProducto = "P005", Cantidad = 1 }]
            };

            // Act
            var result = await _pedidoService.CrearPedidoAsync(request, "GTCMARCOS", CancellationToken.None);

            // Assert
            Assert.False(result.Success);
            Assert.Contains("inactivo", result.Message, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task ObtenerPorNumeroParaUsuarioAsync_DevuelveNomClienteYCantidadItems()
        {
            // Arrange
            var pedidoId = Guid.NewGuid();
            var pedido = new Pedido
            {
                Id = pedidoId,
                NumPedido = "230075",
                CodCliente = "SVC7320",
                CodVendedor = "SVAARTEAGA",
                Detalles =
                [
                    new PedidoDetalle { Id = Guid.NewGuid(), OrderId = pedidoId, NumPedido = "230075", CodProducto = "SKU-1", NomProducto = "Producto 1", Cantidad = 2, PrecioUnitario = 10m, PrecioTotal = 20m },
                    new PedidoDetalle { Id = Guid.NewGuid(), OrderId = pedidoId, NumPedido = "230075", CodProducto = "SKU-2", NomProducto = "Producto 2", Cantidad = 1, PrecioUnitario = 5m, PrecioTotal = 5m }
                ]
            };

            _pedidoRepoMock.Setup(r => r.ObtenerPorNumeroAsync("230075", It.IsAny<CancellationToken>())).ReturnsAsync(pedido);
            _pedidoRepoMock.Setup(r => r.ObtenerTodosAsync(It.IsAny<CancellationToken>())).ReturnsAsync([pedido]);
            _clienteRepoMock.Setup(r => r.ObtenerPorCodigoAsync("SVC7320", It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Cliente { CodCliente = "SVC7320", NomCliente = "AGROPECUARIA S.A." });

            // Act
            var result = await _pedidoService.ObtenerPorNumeroParaUsuarioAsync("230075", "Vendedor", "SVAARTEAGA", null, "SVAARTEAGA", CancellationToken.None);

            // Assert
            Assert.True(result.Success);
            Assert.NotNull(result.Data);
            Assert.Equal("AGROPECUARIA S.A.", result.Data!.Encabezado.NomCliente);
            Assert.Equal(2, result.Data.Encabezado.CantidadItems);
            Assert.Equal(2, result.Data.Detalle.Count);
        }

        [Fact]
        public async Task CrearPedidoAsync_AceptaSkuOFallbackGuid_YRespetaTpagoYBodega()
        {
            // Arrange
            var prodGuid = Guid.NewGuid();
            var cliente = new Cliente { CodCliente = "SVC7320", NomCliente = "AGROPECUARIA S.A.", Ciudad = "SAN SALVADOR", HOLD = 0, INACTIVE = 0 };
            var prodSku = new Producto { Id = Guid.NewGuid(), Codigo = "SKU-100", Nombre = "Fertilizante", Activo = true, Stock = 50, Precio = 12.50m, Bodega = "CENTRAL" };
            var prodByGuid = new Producto { Id = prodGuid, Codigo = "SKU-200", Nombre = "Herbicida", Activo = true, Stock = 20, Precio = 8.00m, Bodega = "ORIENTAL" };

            _clienteRepoMock.Setup(r => r.ObtenerPorCodigoAsync("SVC7320", It.IsAny<CancellationToken>())).ReturnsAsync(cliente);
            _productoRepoMock.Setup(r => r.ObtenerPorCodigoAsync("SKU-100", It.IsAny<CancellationToken>())).ReturnsAsync(prodSku);
            _productoRepoMock.Setup(r => r.ObtenerPorCodigoAsync(prodGuid.ToString(), It.IsAny<CancellationToken>())).ReturnsAsync((Producto?)null);
            _productoRepoMock.Setup(r => r.ObtenerPorIdAsync(prodGuid, It.IsAny<CancellationToken>())).ReturnsAsync(prodByGuid);
            _pedidoRepoMock.Setup(r => r.ObtenerSiguienteCorrelativoAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync("230078");
            _pedidoRepoMock.Setup(r => r.CrearAsync(It.IsAny<Pedido>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((Pedido p, CancellationToken _) => p);

            var request = new CrearPedidoDto
            {
                CodCliente = "SVC7320",
                Tpago = "CREDITO 30 DIAS",
                Detalles =
                [
                    new CrearPedidoDetalleDto { CodProducto = "SKU-100", Cantidad = 2, Bodega = "PLAGUNA" },
                    new CrearPedidoDetalleDto { CodProducto = prodGuid.ToString(), Cantidad = 3 }
                ]
            };

            // Act
            var result = await _pedidoService.CrearPedidoAsync(request, "SVAARTEAGA", CancellationToken.None);

            // Assert
            Assert.True(result.Success);
            Assert.NotNull(result.Data);
            Assert.Equal("AGROPECUARIA S.A.", result.Data!.Encabezado.NomCliente);
            Assert.Equal("CREDITO 30 DIAS", result.Data.Encabezado.Tpago);
            Assert.Equal(2, result.Data.Encabezado.CantidadItems);
            Assert.Equal("PLAGUNA", result.Data.Detalle[0].Bodega);
            Assert.Equal("SKU-200", result.Data.Detalle[1].CodProducto);
            Assert.Equal("ORIENTAL", result.Data.Detalle[1].Bodega);
        }

        [Fact]
        public async Task CrearPedidoAsync_PrecioIgualOMayorAlBase_ApruebaDirectamenteSinCrearAprobacion()
        {
            // Arrange
            var aprobacionRepo = new Mock<IAprobacionRepository>();
            var service = new PedidoService(
                _pedidoRepoMock.Object,
                _clienteRepoMock.Object,
                _productoRepoMock.Object,
                aprobacionRepository: aprobacionRepo.Object);

            var cliente = new Cliente { CodCliente = "SVC7320", NomCliente = "AGROPECUARIA S.A.", Ciudad = "SAN SALVADOR", HOLD = 0, INACTIVE = 0 };
            var producto = new Producto { Id = Guid.NewGuid(), Codigo = "SKU-100", Nombre = "Fertilizante", Activo = true, Stock = 50, Precio = 12.50m, Bodega = "CENTRAL" };

            _clienteRepoMock.Setup(r => r.ObtenerPorCodigoAsync("SVC7320", It.IsAny<CancellationToken>())).ReturnsAsync(cliente);
            _productoRepoMock.Setup(r => r.ObtenerPorCodigoAsync("SKU-100", It.IsAny<CancellationToken>())).ReturnsAsync(producto);
            _pedidoRepoMock.Setup(r => r.ObtenerSiguienteCorrelativoAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync("230079");
            _pedidoRepoMock.Setup(r => r.CrearAsync(It.IsAny<Pedido>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((Pedido p, CancellationToken _) => p);

            var request = new CrearPedidoDto
            {
                CodCliente = "SVC7320",
                Detalles = [new CrearPedidoDetalleDto { CodProducto = "SKU-100", Cantidad = 2, PrecioUnitario = 12.50m }]
            };

            // Act
            var result = await service.CrearPedidoAsync(request, "SVAARTEAGA", CancellationToken.None);

            // Assert
            Assert.True(result.Success);
            Assert.NotNull(result.Data);
            Assert.Equal(OrderStatus.Approved, result.Data!.Encabezado.Status);
            Assert.Equal("Aprobado", result.Data.Encabezado.Estatus);
            aprobacionRepo.Verify(
                x => x.CrearAsync(It.IsAny<Aprobacion>(), It.IsAny<CancellationToken>()),
                Times.Never);
        }

        [Fact]
        public async Task CrearPedidoAsync_PrecioMenorAlBase_QuedaPendienteYCreaAprobacionGerencial()
        {
            // Arrange
            var aprobacionRepo = new Mock<IAprobacionRepository>();
            var service = new PedidoService(
                _pedidoRepoMock.Object,
                _clienteRepoMock.Object,
                _productoRepoMock.Object,
                aprobacionRepository: aprobacionRepo.Object);

            var cliente = new Cliente { CodCliente = "GTC1001", NomCliente = "FINCA GUATE", Ciudad = "GUATEMALA", HOLD = 0, INACTIVE = 0 };
            var producto = new Producto { Id = Guid.NewGuid(), Codigo = "SKU-100", Nombre = "Fertilizante", Activo = true, Stock = 50, Precio = 20.00m, Bodega = "CENTRAL" };

            _clienteRepoMock.Setup(r => r.ObtenerPorCodigoAsync("GTC1001", It.IsAny<CancellationToken>())).ReturnsAsync(cliente);
            _productoRepoMock.Setup(r => r.ObtenerPorCodigoAsync("SKU-100", It.IsAny<CancellationToken>())).ReturnsAsync(producto);
            _pedidoRepoMock.Setup(r => r.ObtenerSiguienteCorrelativoAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync("114155");
            _pedidoRepoMock.Setup(r => r.CrearAsync(It.IsAny<Pedido>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((Pedido p, CancellationToken _) => p);

            var request = new CrearPedidoDto
            {
                CodCliente = "GTC1001",
                Detalles = [new CrearPedidoDetalleDto { CodProducto = "SKU-100", Cantidad = 3, PrecioUnitario = 18.00m }]
            };

            // Act
            var result = await service.CrearPedidoAsync(request, "GTARODAS", CancellationToken.None);

            // Assert
            Assert.True(result.Success);
            Assert.NotNull(result.Data);
            Assert.Equal(OrderStatus.PendingApproval, result.Data!.Encabezado.Status);
            Assert.Equal("Pendiente", result.Data.Encabezado.Estatus);
            Assert.Equal("GUATEMALA", result.Data.Encabezado.Pais);
            aprobacionRepo.Verify(
                x => x.CrearAsync(
                    It.Is<Aprobacion>(a =>
                        a.Motivo.Contains("debajo del precio base", StringComparison.OrdinalIgnoreCase) &&
                        a.Detalles != null &&
                        a.Detalles.Contains("SKU-100", StringComparison.OrdinalIgnoreCase)),
                    It.IsAny<CancellationToken>()),
                Times.Once);
        }

        [Fact]
        public async Task CrearPedidoAsync_VendedorConClienteDeOtroVendedor_RetornaFail()
        {
            var clienteAjeno = new Cliente
            {
                CodCliente = "SVC1931",
                NomCliente = "CLIENTE AJENO",
                Vendedor = "SVCRAMI",
                HOLD = 0,
                INACTIVE = 0
            };

            _clienteRepoMock
                .Setup(r => r.ObtenerPorCodigoAsync("SVC1931", It.IsAny<CancellationToken>()))
                .ReturnsAsync(clienteAjeno);

            var request = new CrearPedidoDto
            {
                CodCliente = "SVC1931",
                Detalles = [new CrearPedidoDetalleDto { CodProducto = "SKU-1", Cantidad = 1 }]
            };

            var result = await _pedidoService.CrearPedidoAsync(request, "SVAARTEAGA", CancellationToken.None, "Vendedor");

            Assert.False(result.Success);
            Assert.Contains("no pertenece a tu cartera", result.Message, StringComparison.OrdinalIgnoreCase);
            _pedidoRepoMock.Verify(r => r.CrearAsync(It.IsAny<Pedido>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [Fact]
        public async Task CrearPedidoAsync_VendedorConClienteSinVendedorAsignado_RetornaFail()
        {
            var clienteSinVendedor = new Cliente
            {
                CodCliente = "SVC0001",
                NomCliente = "CLIENTE SIN VENDEDOR",
                Vendedor = null,
                HOLD = 0,
                INACTIVE = 0
            };

            _clienteRepoMock
                .Setup(r => r.ObtenerPorCodigoAsync("SVC0001", It.IsAny<CancellationToken>()))
                .ReturnsAsync(clienteSinVendedor);

            var request = new CrearPedidoDto
            {
                CodCliente = "SVC0001",
                Detalles = [new CrearPedidoDetalleDto { CodProducto = "SKU-1", Cantidad = 1 }]
            };

            var result = await _pedidoService.CrearPedidoAsync(request, "SVAARTEAGA", CancellationToken.None, "Vendedor");

            Assert.False(result.Success);
            Assert.Contains("no pertenece a tu cartera", result.Message, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task CrearPedidoAsync_VendedorConClientePropio_RetornaOk()
        {
            var clientePropio = new Cliente
            {
                CodCliente = "SVC7320",
                NomCliente = "CLIENTE PROPIO",
                Ciudad = "SAN SALVADOR",
                Vendedor = "SVAARTEAGA",
                HOLD = 0,
                INACTIVE = 0
            };
            var producto = new Producto
            {
                Id = Guid.NewGuid(),
                Codigo = "SKU-100",
                Nombre = "Fertilizante",
                Activo = true,
                Stock = 50,
                Precio = 20.00m,
                Bodega = "CENTRAL"
            };

            _clienteRepoMock.Setup(r => r.ObtenerPorCodigoAsync("SVC7320", It.IsAny<CancellationToken>())).ReturnsAsync(clientePropio);
            _productoRepoMock.Setup(r => r.ObtenerPorCodigoAsync("SKU-100", It.IsAny<CancellationToken>())).ReturnsAsync(producto);
            _pedidoRepoMock.Setup(r => r.ObtenerSiguienteCorrelativoAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync("114200");
            _pedidoRepoMock.Setup(r => r.CrearAsync(It.IsAny<Pedido>(), It.IsAny<CancellationToken>())).ReturnsAsync((Pedido p, CancellationToken _) => p);

            var request = new CrearPedidoDto
            {
                CodCliente = "SVC7320",
                Detalles = [new CrearPedidoDetalleDto { CodProducto = "SKU-100", Cantidad = 2, PrecioUnitario = 20.00m }]
            };

            var result = await _pedidoService.CrearPedidoAsync(request, "SVAARTEAGA", CancellationToken.None, "Vendedor");

            Assert.True(result.Success);
            Assert.NotNull(result.Data);
            Assert.Equal("SVC7320", result.Data!.Encabezado.CodCliente);
        }

        [Fact]
        public async Task ObtenerPorNumeroParaUsuarioAsync_CuandoIdEsEnriquecidoDesdeMetadataStore_PermiteAccesoPorAlcanceYNumPedido()
        {
            var pwaOrderId = Guid.NewGuid();
            var deterministicId = Guid.NewGuid();
            var pedidoEnriquecido = new Pedido
            {
                Id = pwaOrderId,
                NumPedido = "230088",
                CodCliente = "SVC0069",
                CodVendedor = "SVAPORTILLO",
                Detalles =
                [
                    new PedidoDetalle { Id = Guid.NewGuid(), OrderId = pwaOrderId, NumPedido = "230088", CodProducto = "AMEEC0047", NomProducto = "STICKERS", Cantidad = 2, PrecioUnitario = 0.12m, PrecioTotal = 0.24m }
                ]
            };
            var pedidoEnListado = new Pedido
            {
                Id = deterministicId,
                NumPedido = "230088",
                CodCliente = "SVC0069",
                CodVendedor = "SVAPORTILLO"
            };

            _pedidoRepoMock.Setup(r => r.ObtenerPorNumeroAsync("230088", It.IsAny<CancellationToken>())).ReturnsAsync(pedidoEnriquecido);
            _pedidoRepoMock.Setup(r => r.ObtenerTodosAsync(It.IsAny<CancellationToken>())).ReturnsAsync([pedidoEnListado]);
            _clienteRepoMock.Setup(r => r.ObtenerPorCodigoAsync("SVC0069", It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Cliente { CodCliente = "SVC0069", NomCliente = "PEDRO JUAN ALVAREZ LOPEZ" });

            var result = await _pedidoService.ObtenerPorNumeroParaUsuarioAsync("230088", "Vendedor", "04548275-0", null, "SVAPORTILLO", CancellationToken.None);

            Assert.True(result.Success);
            Assert.NotNull(result.Data);
            Assert.Equal("230088", result.Data!.Encabezado.NumPedido);
            Assert.Equal(pwaOrderId, result.Data.Encabezado.Id);
            Assert.Equal(pwaOrderId, result.Data.Detalle[0].OrderId);
        }

        [Fact]
        public async Task ObtenerPorNumeroParaUsuarioAsync_CuandoPedidoPerteneceAOtroVendedor_RetornaFail()
        {
            var pedidoAjeno = new Pedido
            {
                Id = Guid.NewGuid(),
                NumPedido = "230088",
                CodCliente = "SVC0069",
                CodVendedor = "SVAPORTILLO"
            };

            _pedidoRepoMock.Setup(r => r.ObtenerPorNumeroAsync("230088", It.IsAny<CancellationToken>())).ReturnsAsync(pedidoAjeno);
            _pedidoRepoMock.Setup(r => r.ObtenerTodosAsync(It.IsAny<CancellationToken>())).ReturnsAsync([pedidoAjeno]);

            var result = await _pedidoService.ObtenerPorNumeroParaUsuarioAsync("230088", "Vendedor", "99999999-9", null, "OTROVENDEDOR", CancellationToken.None);

            Assert.False(result.Success);
            Assert.Contains("no pertenece al alcance", result.Message, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task ObtenerPaginadoParaUsuarioAsync_CuandoRepositorioRetornaPaginadoSql_UsaAlcanceSqlYRetornaNombresCliente()
        {
            var pedidoHistorico = new Pedido
            {
                Id = Guid.NewGuid(),
                NumPedido = "117710",
                CodCliente = "SVC0069",
                CodVendedor = "SVWLOBO",
                FechaPedido = new DateTime(2026, 12, 15, 9, 47, 18, DateTimeKind.Utc),
                TotalPedido = 8086.40m,
                Estatus = "Procesado",
                Status = OrderStatus.Fulfilled,
                Detalles =
                [
                    new PedidoDetalle { Id = Guid.NewGuid(), NumPedido = "117710", CodProducto = "SKU-1", NomProducto = "Producto H", Cantidad = 2, PrecioUnitario = 10m, PrecioTotal = 20m }
                ]
            };

            _clienteRepoMock.Setup(r => r.ObtenerTodosAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync([new Cliente { CodCliente = "SVC0069", NomCliente = "CLIENTE HISTORICO S.A." }]);
            _pedidoRepoMock.Setup(r => r.ObtenerPaginadoAlcanceAsync(
                    1,
                    200,
                    It.Is<IReadOnlyCollection<string>?>(s => s != null && s.Contains("SVWLOBO")),
                    null,
                    null,
                    null,
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(new PagedResult<Pedido>
                {
                    Items = [pedidoHistorico],
                    PageNumber = 1,
                    PageSize = 200,
                    TotalCount = 14694
                });

            var result = await _pedidoService.ObtenerPaginadoParaUsuarioAsync(
                new PaginationFilter(1, 200),
                "Vendedor",
                "04008570-7",
                null,
                "SVWLOBO",
                null,
                CancellationToken.None);

            Assert.True(result.Success);
            Assert.NotNull(result.Data);
            Assert.Equal(14694, result.Data!.TotalCount);
            var item = Assert.Single(result.Data.Items);
            Assert.Equal("117710", item.NumPedido);
            Assert.Equal("CLIENTE HISTORICO S.A.", item.NomCliente);
            Assert.Equal("Procesado", item.Estatus);
            Assert.Equal(1, item.CantidadItems);
            _pedidoRepoMock.Verify(r => r.ObtenerTodosAsync(It.IsAny<CancellationToken>()), Times.Never);
        }

        [Fact]
        public async Task ObtenerPorNumeroParaUsuarioAsync_CuandoPedidoHistoricoNoEstaEnObtenerTodos_PermiteAccesoAlVendedor()
        {
            var pedidoHistorico = new Pedido
            {
                Id = Guid.NewGuid(),
                NumPedido = "117710",
                CodCliente = "SVC0069",
                CodVendedor = "SVWLOBO",
                Estatus = "Procesado",
                Status = OrderStatus.Fulfilled
            };

            _pedidoRepoMock.Setup(r => r.ObtenerPorNumeroAsync("117710", It.IsAny<CancellationToken>())).ReturnsAsync(pedidoHistorico);
            _pedidoRepoMock.Setup(r => r.ObtenerTodosAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
            _clienteRepoMock.Setup(r => r.ObtenerPorCodigoAsync("SVC0069", It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Cliente { CodCliente = "SVC0069", NomCliente = "CLIENTE HISTORICO S.A." });

            var result = await _pedidoService.ObtenerPorNumeroParaUsuarioAsync("117710", "Vendedor", "04008570-7", null, "SVWLOBO", CancellationToken.None);

            Assert.True(result.Success);
            Assert.NotNull(result.Data);
            Assert.Equal("117710", result.Data!.Encabezado.NumPedido);
            Assert.Equal("Procesado", result.Data.Encabezado.Estatus);
        }

        [Fact]
        public async Task CrearPedidoAsync_CuandoPrecioCoincideConListaEspecialCliente_NoRequiereAutorizacion()
        {
            var prod = new Producto { Id = Guid.NewGuid(), Codigo = "P010", Nombre = "PROD ESPECIAL", Precio = 100m, Stock = 50, Activo = true, Bodega = "CENTRAL" };
            var cli = new Cliente { CodCliente = "SVC0010", NomCliente = "CLIENTE VIP", Vendedor = "SVWLOBO", INACTIVE = 0, HOLD = 0 };

            _clienteRepoMock.Setup(r => r.ObtenerPorCodigoAsync("SVC0010", It.IsAny<CancellationToken>())).ReturnsAsync(cli);
            _productoRepoMock.Setup(r => r.ObtenerPorCodigoAsync("P010", It.IsAny<CancellationToken>())).ReturnsAsync(prod);
            _pedidoRepoMock.Setup(r => r.ObtenerSiguienteCorrelativoAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync("237375");
            _pedidoRepoMock.Setup(r => r.ObtenerPrecioEspecialClienteAsync("SVC0010", "P010", 5m, "EL SALVADOR", It.IsAny<CancellationToken>())).ReturnsAsync(85m);
            _pedidoRepoMock.Setup(r => r.CrearAsync(It.IsAny<Pedido>(), It.IsAny<CancellationToken>())).ReturnsAsync((Pedido p, CancellationToken _) => p);

            var req = new CrearPedidoDto
            {
                CodCliente = "SVC0010",
                CodVendedor = "SVWLOBO",
                Detalles = [new CrearPedidoDetalleDto { CodProducto = "P010", Cantidad = 5, PrecioUnitario = 85m }]
            };

            var result = await _pedidoService.CrearPedidoAsync(req, "SVWLOBO", CancellationToken.None, "Vendedor");

            Assert.True(result.Success);
            Assert.NotNull(result.Data);
            Assert.Equal("Aprobado", result.Data!.Encabezado.Estatus);
            Assert.Equal(OrderStatus.Approved, result.Data.Encabezado.Status);
        }
    }
}
