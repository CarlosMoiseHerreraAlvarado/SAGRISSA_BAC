using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Sagrisa.API.Controllers;
using Sagrisa.Application.DTOs.Common;
using Sagrisa.Application.DTOs.Productos;
using Sagrisa.Application.Interfaces.Services;
using Sagrisa.Domain.Common;

namespace Sagrisa.UnitTests.Controllers;

/// <summary>
/// Cubre el enmascarado de precios del rol Promotor, que se aplica en el
/// servidor además de ocultarse en la UI.
/// </summary>
public sealed class ProductosControllerTests
{
    private const decimal PrecioReal = 10m;

    [Fact]
    public async Task ObtenerPaginado_Promotor_DevuelvePrecioCero()
    {
        var result = await CreateController("Promotor").ObtenerPaginado();

        var payload = UnwrapPaged(result);
        Assert.NotEmpty(payload.Items);
        Assert.All(payload.Items, item => Assert.Equal(0m, item.Precio));
    }

    [Fact]
    public async Task ObtenerPaginado_Vendedor_MantienePrecioReal()
    {
        var result = await CreateController("Vendedor").ObtenerPaginado();

        var payload = UnwrapPaged(result);
        Assert.All(payload.Items, item => Assert.Equal(PrecioReal, item.Precio));
    }

    [Fact]
    public async Task ObtenerPorCodigo_Promotor_DevuelvePrecioCero()
    {
        var result = await CreateController("Promotor").ObtenerPorCodigo("A001", CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        var payload = Assert.IsType<ApiResponse<ProductoDto>>(ok.Value);
        Assert.NotNull(payload.Data);
        Assert.Equal(0m, payload.Data!.Precio);
    }

    [Fact]
    public async Task ObtenerPorCodigo_Vendedor_MantienePrecioReal()
    {
        var result = await CreateController("Vendedor").ObtenerPorCodigo("A001", CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        var payload = Assert.IsType<ApiResponse<ProductoDto>>(ok.Value);
        Assert.NotNull(payload.Data);
        Assert.Equal(PrecioReal, payload.Data!.Precio);
    }

    private static ProductosController CreateController(string role)
    {
        var service = new Mock<IProductoService>();
        service
            .Setup(x => x.ObtenerPaginadoAsync(
                It.IsAny<PaginationFilter>(),
                It.IsAny<string?>(),
                It.IsAny<bool?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(ApiResponse<PagedResult<ProductoDto>>.Ok(new PagedResult<ProductoDto>
            {
                Items = [BuildProducto()],
                PageNumber = 1,
                PageSize = 20,
                TotalCount = 1
            }));
        service
            .Setup(x => x.ObtenerPorCodigoAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ApiResponse<ProductoDto>.Ok(BuildProducto()));

        var controller = new ProductosController(service.Object)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        [new Claim(ClaimTypes.Role, role)], "test"))
                }
            }
        };
        return controller;
    }

    private static ProductoDto BuildProducto() => new()
    {
        Codigo = "A001",
        Nombre = "Producto Demo",
        Precio = PrecioReal,
        Stock = 5,
        Activo = true
    };

    private static PagedResult<ProductoDto> UnwrapPaged(IActionResult result)
    {
        var ok = Assert.IsType<OkObjectResult>(result);
        var payload = Assert.IsType<ApiResponse<PagedResult<ProductoDto>>>(ok.Value);
        Assert.NotNull(payload.Data);
        return payload.Data!;
    }
}
