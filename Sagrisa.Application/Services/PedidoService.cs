using Sagrisa.Application.DTOs.Common;
using Sagrisa.Application.DTOs.Pedidos;
using Sagrisa.Application.Interfaces.Repositories;
using Sagrisa.Application.Interfaces.Services;
using Sagrisa.Domain.Common;
using Sagrisa.Domain.Entities;
using Sagrisa.Domain.Enums;

namespace Sagrisa.Application.Services;

public class PedidoService : IPedidoService
{
    private readonly IPedidoRepository _pedidoRepository;
    private readonly IClienteRepository _clienteRepository;
    private readonly IProductoRepository _productoRepository;
    private readonly IUsuarioRepository? _usuarioRepository;
    private readonly IAprobacionRepository? _aprobacionRepository;

    public PedidoService(IPedidoRepository pedidoRepository, IClienteRepository clienteRepository, IProductoRepository productoRepository, IUsuarioRepository? usuarioRepository = null, IAprobacionRepository? aprobacionRepository = null)
    {
        _pedidoRepository = pedidoRepository;
        _clienteRepository = clienteRepository;
        _productoRepository = productoRepository;
        _usuarioRepository = usuarioRepository;
        _aprobacionRepository = aprobacionRepository;
    }

    public async Task<ApiResponse<IReadOnlyCollection<PedidoEncabezadoDto>>> ObtenerTodosAsync(CancellationToken cancellationToken = default)
    {
        var pedidos = await _pedidoRepository.ObtenerTodosAsync(cancellationToken);
        var clienteNames = await ObtenerMapaNombresClientesAsync(cancellationToken);
        return ApiResponse<IReadOnlyCollection<PedidoEncabezadoDto>>.Ok(
            pedidos.Select(p => MapToEncabezadoDto(p, ObtenerNombreCliente(clienteNames, p.CodCliente))).ToList());
    }

    public async Task<ApiResponse<PagedResult<PedidoEncabezadoDto>>> ObtenerPaginadoAsync(PaginationFilter filter, string? codVendedor = null, string? codCliente = null, CancellationToken cancellationToken = default)
    {
        var paged = await _pedidoRepository.ObtenerPaginadoAsync(filter.PageNumber, filter.PageSize, codVendedor, codCliente, cancellationToken);
        var clienteNames = await ObtenerMapaNombresClientesAsync(cancellationToken);
        return ApiResponse<PagedResult<PedidoEncabezadoDto>>.Ok(new PagedResult<PedidoEncabezadoDto>
        {
            Items = paged.Items.Select(p => MapToEncabezadoDto(p, ObtenerNombreCliente(clienteNames, p.CodCliente))).ToList(),
            PageNumber = paged.PageNumber,
            PageSize = paged.PageSize,
            TotalCount = paged.TotalCount
        });
    }

    public async Task<ApiResponse<PedidoDetalladoResponseDto>> ObtenerPorNumeroAsync(string numero, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(numero)) return ApiResponse<PedidoDetalladoResponseDto>.Fail("El número de pedido es obligatorio.");
        var pedido = await _pedidoRepository.ObtenerPorNumeroAsync(numero.Trim(), cancellationToken);
        if (pedido is null) return ApiResponse<PedidoDetalladoResponseDto>.Fail($"Pedido '{numero}' no encontrado.");
        var cliente = await _clienteRepository.ObtenerPorCodigoAsync(pedido.CodCliente, cancellationToken);
        return ApiResponse<PedidoDetalladoResponseDto>.Ok(MapToDetalladoResponseDto(pedido, cliente?.NomCliente));
    }

    public async Task<ApiResponse<PedidoDetalladoResponseDto>> CrearPedidoAsync(CrearPedidoDto request, string? codVendedorAuth = null, CancellationToken cancellationToken = default, string? rolAuth = null)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.CodCliente)) return ApiResponse<PedidoDetalladoResponseDto>.Fail("El código de cliente es obligatorio.");
        if (request.Detalles is null || request.Detalles.Count == 0) return ApiResponse<PedidoDetalladoResponseDto>.Fail("El pedido debe contener al menos un producto.");
        if (request.Detalles.Any(x => string.IsNullOrWhiteSpace(x.CodProducto))) return ApiResponse<PedidoDetalladoResponseDto>.Fail("Cada línea debe indicar un producto.");
        if (request.Detalles.Any(x => x.Cantidad <= 0)) return ApiResponse<PedidoDetalladoResponseDto>.Fail("La cantidad de cada producto debe ser mayor que cero.");
        if (request.Detalles.Any(x => x.PrecioUnitario.HasValue && x.PrecioUnitario.Value < 0)) return ApiResponse<PedidoDetalladoResponseDto>.Fail("El precio unitario no puede ser negativo.");
        if (request.Latitud.HasValue && (request.Latitud.Value < -90m || request.Latitud.Value > 90m))
            return ApiResponse<PedidoDetalladoResponseDto>.Fail("La latitud GPS debe estar entre -90 y 90.");
        if (request.Longitud.HasValue && (request.Longitud.Value < -180m || request.Longitud.Value > 180m))
            return ApiResponse<PedidoDetalladoResponseDto>.Fail("La longitud GPS debe estar entre -180 y 180.");

        var authenticatedSeller = FirstNonEmpty(codVendedorAuth);

        if (request.Id.HasValue)
        {
            var existing = await _pedidoRepository.ObtenerPorIdAsync(request.Id.Value, cancellationToken);
            if (existing is not null)
            {
                var isAdmin = string.Equals(rolAuth, "Admin", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(rolAuth, "Director", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(authenticatedSeller, "admin", StringComparison.OrdinalIgnoreCase);

                if (!isAdmin &&
                    (authenticatedSeller is null || !string.Equals(existing.CodVendedor, authenticatedSeller, StringComparison.OrdinalIgnoreCase)))
                {
                    return ApiResponse<PedidoDetalladoResponseDto>.Fail("No tienes permiso para acceder al pedido indicado.");
                }

                var existingClient = await _clienteRepository.ObtenerPorCodigoAsync(existing.CodCliente, cancellationToken);
                return ApiResponse<PedidoDetalladoResponseDto>.Ok(MapToDetalladoResponseDto(existing, existingClient?.NomCliente), "El pedido ya estaba registrado.");
            }
        }

        var cliente = await _clienteRepository.ObtenerPorCodigoAsync(request.CodCliente.Trim(), cancellationToken);
        if (cliente is null) return ApiResponse<PedidoDetalladoResponseDto>.Fail($"El cliente '{request.CodCliente}' no existe.");
        if (cliente.EstaInactivo) return ApiResponse<PedidoDetalladoResponseDto>.Fail($"El cliente '{request.CodCliente}' está inactivo.");
        if (cliente.EstaBloqueado) return ApiResponse<PedidoDetalladoResponseDto>.Fail($"El cliente '{request.CodCliente}' se encuentra bloqueado (HOLD) para pedidos.");

        var clientSeller = FirstNonEmpty(cliente.Vendedor);
        if (string.Equals(rolAuth, "Vendedor", StringComparison.OrdinalIgnoreCase))
        {
            if (authenticatedSeller is null || !string.Equals(clientSeller, authenticatedSeller, StringComparison.OrdinalIgnoreCase))
            {
                return ApiResponse<PedidoDetalladoResponseDto>.Fail($"El cliente '{cliente.CodCliente}' no pertenece a tu cartera asignada.");
            }
        }
        else if (authenticatedSeller is not null && clientSeller is not null && !string.Equals(authenticatedSeller, "admin", StringComparison.OrdinalIgnoreCase) && !string.Equals(clientSeller, authenticatedSeller, StringComparison.OrdinalIgnoreCase))
        {
            return ApiResponse<PedidoDetalladoResponseDto>.Fail($"El cliente '{cliente.CodCliente}' no pertenece a tu cartera asignada.");
        }

        var requestedSeller = FirstNonEmpty(request.CodVendedor);
        if (authenticatedSeller is not null && requestedSeller is not null && !string.Equals(authenticatedSeller, requestedSeller, StringComparison.OrdinalIgnoreCase))
            return ApiResponse<PedidoDetalladoResponseDto>.Fail("El vendedor del pedido no coincide con la sesión activa.");
        var vendedor = authenticatedSeller ?? requestedSeller ?? FirstNonEmpty(cliente.Vendedor) ?? "PWA";
        var paisCliente = cliente.CodCliente.StartsWith("GT", StringComparison.OrdinalIgnoreCase)
            || vendedor.StartsWith("GT", StringComparison.OrdinalIgnoreCase)
            ? "GUATEMALA"
            : "EL SALVADOR";
        var pedidoId = request.Id.GetValueOrDefault(Guid.NewGuid());
        var correlativo = await _pedidoRepository.ObtenerSiguienteCorrelativoAsync(paisCliente, cancellationToken);
        var detalles = new List<PedidoDetalle>();
        var lineasBajoPrecioBase = new List<string>();
        decimal totalCalculado = 0m;

        foreach (var item in request.Detalles)
        {
            var prodKey = item.CodProducto.Trim();
            var producto = await _productoRepository.ObtenerPorCodigoAsync(prodKey, cancellationToken);
            if (producto is null && Guid.TryParse(prodKey, out var prodGuid))
            {
                producto = await _productoRepository.ObtenerPorIdAsync(prodGuid, cancellationToken);
            }
            if (producto is null) return ApiResponse<PedidoDetalladoResponseDto>.Fail($"El producto '{item.CodProducto}' no existe en el catálogo.");
            if (!producto.Activo) return ApiResponse<PedidoDetalladoResponseDto>.Fail($"El producto '{producto.Nombre}' ({producto.Codigo}) está inactivo/descontinuado.");
            if (item.Cantidad > producto.Stock) return ApiResponse<PedidoDetalladoResponseDto>.Fail($"El producto '{producto.Nombre}' no tiene inventario suficiente. Disponible: {producto.Stock}.");

            var precioBase = decimal.Round(producto.Precio, 2, MidpointRounding.AwayFromZero);
            var precioUnitario = item.PrecioUnitario is > 0
                ? decimal.Round(item.PrecioUnitario.Value, 2, MidpointRounding.AwayFromZero)
                : precioBase;
            if (precioBase > 0m && precioUnitario < precioBase)
            {
                var precioEspecial = await _pedidoRepository.ObtenerPrecioEspecialClienteAsync(
                    cliente.CodCliente,
                    producto.Codigo,
                    item.Cantidad,
                    paisCliente,
                    cancellationToken);
                var minAutorizado = precioEspecial is > 0m
                    ? Math.Min(precioBase, decimal.Round(precioEspecial.Value, 2, MidpointRounding.AwayFromZero))
                    : precioBase;
                if (minAutorizado > 0m && precioUnitario < minAutorizado)
                {
                    var descuentoPct = decimal.Round(((minAutorizado - precioUnitario) / minAutorizado) * 100m, 1, MidpointRounding.AwayFromZero);
                    lineasBajoPrecioBase.Add($"{producto.Codigo}: Base ${minAutorizado:0.00} -> ${precioUnitario:0.00} (-{descuentoPct:0.0}%)");
                }
            }

            var precioTotal = decimal.Round(item.Cantidad * precioUnitario, 2, MidpointRounding.AwayFromZero);
            totalCalculado += precioTotal;
            detalles.Add(new PedidoDetalle
            {
                Id = item.Id.GetValueOrDefault(Guid.NewGuid()), OrderId = pedidoId, NumPedido = correlativo, CodCliente = cliente.CodCliente,
                CodProducto = producto.Codigo, NomProducto = producto.Nombre, Presentacion = FirstNonEmpty(producto.Presentacion) ?? "Unidad",
                Cantidad = item.Cantidad, PrecioUnitario = precioUnitario, PrecioTotal = precioTotal, CodVendedor = vendedor,
                Bodega = FirstNonEmpty(item.Bodega, producto.Bodega) ?? "B01", Origen = "PWA", CreatedAt = DateTime.UtcNow
            });
        }

        var requiereAprobacion = lineasBajoPrecioBase.Count > 0;
        var now = DateTime.UtcNow;
        var nuevoPedido = new Pedido
        {
            Id = pedidoId, NumPedido = correlativo, CodCliente = cliente.CodCliente, CodVendedor = vendedor,
            Tpago = FirstNonEmpty(request.Tpago) ?? "Contado", FechaPedido = now, FechaEntrega = NormalizeDeliveryDate(request.FechaEntrega) ?? now.AddDays(2),
            PlazoEntregaPedido = 2, Observacion = request.Observacion ?? string.Empty, TotalPedido = totalCalculado, Pais = paisCliente,
            DireccionEntrega = request.DireccionEntrega ?? cliente.Direccion, Latitud = request.Latitud, Longitud = request.Longitud,
            Status = requiereAprobacion ? OrderStatus.PendingApproval : OrderStatus.Approved,
            EstCorr = "A", FechHoraInsert = now, Origen = "PWA",
            Estatus = requiereAprobacion ? "Pendiente" : "Aprobado",
            CreatedAt = now, UpdatedAt = now, Detalles = detalles
        };

        var creado = await _pedidoRepository.CrearAsync(nuevoPedido, cancellationToken);
        if (requiereAprobacion && _aprobacionRepository is not null)
        {
            await _aprobacionRepository.CrearAsync(new Aprobacion
            {
                NumPedido = creado.NumPedido,
                CodCliente = creado.CodCliente,
                CodVendedor = creado.CodVendedor,
                Monto = creado.TotalPedido,
                Motivo = "Venta por debajo del precio base",
                Detalles = string.Join(" | ", lineasBajoPrecioBase),
                Estado = "pending",
                CreatedAt = now
            }, cancellationToken);
        }

        var message = requiereAprobacion
            ? "Pedido registrado y enviado a autorización gerencial por precio debajo del precio base."
            : "Pedido registrado exitosamente.";
        return ApiResponse<PedidoDetalladoResponseDto>.Ok(MapToDetalladoResponseDto(creado, cliente.NomCliente), message);
    }

    public async Task<ApiResponse<PagedResult<PedidoEncabezadoDto>>> ObtenerPaginadoParaUsuarioAsync(PaginationFilter filter, string? rol, string? dui, Guid? userId, string? codVendedor, string? codCliente, CancellationToken cancellationToken = default, string? division = null)
    {
        var page = Math.Max(1, filter.PageNumber);
        var size = Math.Clamp(filter.PageSize, 1, 500);
        var scope = await ResolveOrderScopeAsync(rol, dui, userId, codVendedor, codCliente, division, cancellationToken);
        if (!scope.IsAllowed || scope.SellerCodes is { Count: 0 })
        {
            return ApiResponse<PagedResult<PedidoEncabezadoDto>>.Ok(new PagedResult<PedidoEncabezadoDto>
            {
                Items = [],
                PageNumber = page,
                PageSize = size,
                TotalCount = 0
            });
        }

        var clienteNames = await ObtenerMapaNombresClientesAsync(cancellationToken);
        List<string>? matchedClientCodes = null;
        if (!string.IsNullOrWhiteSpace(filter.Query))
        {
            var qTrim = filter.Query.Trim();
            matchedClientCodes = clienteNames
                .Where(kvp => kvp.Value.Contains(qTrim, StringComparison.OrdinalIgnoreCase))
                .Select(kvp => kvp.Key)
                .Take(50)
                .ToList();
        }

        var sqlPaged = await _pedidoRepository.ObtenerPaginadoAlcanceAsync(
            page,
            size,
            scope.SellerCodes,
            scope.CustomerCode,
            filter.Query,
            matchedClientCodes,
            cancellationToken);

        if (sqlPaged is not null)
        {
            return ApiResponse<PagedResult<PedidoEncabezadoDto>>.Ok(new PagedResult<PedidoEncabezadoDto>
            {
                Items = sqlPaged.Items.Select(p => MapToEncabezadoDto(p, ObtenerNombreCliente(clienteNames, p.CodCliente))).ToList(),
                PageNumber = sqlPaged.PageNumber,
                PageSize = sqlPaged.PageSize,
                TotalCount = sqlPaged.TotalCount
            });
        }

        var pedidos = await ObtenerAlcanceAsync(rol, dui, userId, codVendedor, division, cancellationToken);
        if (Sagrisa.Application.Common.DivisionScopeHelper.IsGlobalPrivileged(rol) ||
            Sagrisa.Application.Common.DivisionScopeHelper.IsDivisionManager(rol))
        {
            if (!string.IsNullOrWhiteSpace(codVendedor))
                pedidos = pedidos.Where(x => string.Equals(x.CodVendedor, codVendedor.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
            if (!string.IsNullOrWhiteSpace(codCliente))
                pedidos = pedidos.Where(x => string.Equals(x.CodCliente, codCliente.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
        }

        if (!string.IsNullOrWhiteSpace(filter.Query))
        {
            var value = filter.Query.Trim();
            pedidos = pedidos.Where(x => x.NumPedido.Contains(value, StringComparison.OrdinalIgnoreCase)
                || x.CodCliente.Contains(value, StringComparison.OrdinalIgnoreCase)
                || (ObtenerNombreCliente(clienteNames, x.CodCliente)?.Contains(value, StringComparison.OrdinalIgnoreCase) ?? false)
                || x.CodVendedor.Contains(value, StringComparison.OrdinalIgnoreCase)
                || x.Estatus.Contains(value, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        var list = pedidos.OrderByDescending(x => x.FechaPedido).ToList();
        return ApiResponse<PagedResult<PedidoEncabezadoDto>>.Ok(new PagedResult<PedidoEncabezadoDto>
        {
            Items = list.Skip((page - 1) * size).Take(size).Select(p => MapToEncabezadoDto(p, ObtenerNombreCliente(clienteNames, p.CodCliente))).ToList(),
            PageNumber = page,
            PageSize = size,
            TotalCount = list.Count
        });
    }

    public async Task<ApiResponse<PedidoDetalladoResponseDto>> ObtenerPorNumeroParaUsuarioAsync(string numero, string? rol, string? dui, Guid? userId, string? codVendedor, CancellationToken cancellationToken = default, string? division = null)
    {
        if (string.IsNullOrWhiteSpace(numero)) return ApiResponse<PedidoDetalladoResponseDto>.Fail("El número de pedido es obligatorio.");
        var numTrim = numero.Trim();
        var pedido = await _pedidoRepository.ObtenerPorNumeroAsync(numTrim, cancellationToken);
        if (pedido is null && Guid.TryParse(numTrim, out var orderGuid))
        {
            pedido = await _pedidoRepository.ObtenerPorIdAsync(orderGuid, cancellationToken);
        }
        if (pedido is null) return ApiResponse<PedidoDetalladoResponseDto>.Fail($"Pedido '{numero}' no encontrado.");
        if (!await IsOrderInUserScopeAsync(pedido, rol, dui, userId, codVendedor, division, cancellationToken))
            return ApiResponse<PedidoDetalladoResponseDto>.Fail("El pedido no pertenece al alcance del usuario.");

        var cliente = await _clienteRepository.ObtenerPorCodigoAsync(pedido.CodCliente, cancellationToken);
        return ApiResponse<PedidoDetalladoResponseDto>.Ok(MapToDetalladoResponseDto(pedido, cliente?.NomCliente));
    }

    private sealed record OrderScope(bool IsAllowed, IReadOnlyCollection<string>? SellerCodes, string? CustomerCode);

    private async Task<OrderScope> ResolveOrderScopeAsync(
        string? rol,
        string? dui,
        Guid? userId,
        string? codVendedor,
        string? codCliente,
        string? division,
        CancellationToken cancellationToken)
    {
        if (Sagrisa.Application.Common.DivisionScopeHelper.IsGlobalPrivileged(rol))
        {
            return new OrderScope(
                true,
                string.IsNullOrWhiteSpace(codVendedor) ? null : [codVendedor.Trim()],
                string.IsNullOrWhiteSpace(codCliente) ? null : codCliente.Trim());
        }

        if (Sagrisa.Application.Common.DivisionScopeHelper.IsDivisionManager(rol))
        {
            if (_usuarioRepository is null) return new OrderScope(false, null, null);
            var users = await _usuarioRepository.ObtenerTodosAsync(cancellationToken);
            var sellers = Sagrisa.Application.Common.DivisionScopeHelper.GetManagerSellerCodes(users, division, dui);
            IReadOnlyCollection<string> scopedSellers = string.IsNullOrWhiteSpace(codVendedor)
                ? sellers.ToList()
                : (sellers.Contains(codVendedor.Trim()) ? [codVendedor.Trim()] : []);
            return new OrderScope(true, scopedSellers, string.IsNullOrWhiteSpace(codCliente) ? null : codCliente.Trim());
        }

        if (string.Equals(rol, "Cliente", StringComparison.OrdinalIgnoreCase))
        {
            var cliente = (await _clienteRepository.ObtenerTodosAsync(cancellationToken))
                .FirstOrDefault(x => string.Equals(x.Dui, dui, StringComparison.OrdinalIgnoreCase) || (userId.HasValue && x.ProfileId == userId));
            return cliente is null
                ? new OrderScope(false, null, null)
                : new OrderScope(true, null, cliente.CodCliente.Trim());
        }

        if (string.Equals(rol, "Vendedor", StringComparison.OrdinalIgnoreCase))
        {
            return string.IsNullOrWhiteSpace(codVendedor)
                ? new OrderScope(false, null, null)
                : new OrderScope(true, [codVendedor.Trim()], null);
        }

        if (string.Equals(rol, "Supervisor", StringComparison.OrdinalIgnoreCase) && _usuarioRepository is not null)
        {
            var users = await _usuarioRepository.ObtenerTodosAsync(cancellationToken);
            var sellers = Sagrisa.Application.Common.DivisionScopeHelper.GetSupervisorSellerCodes(users, dui);
            return new OrderScope(true, sellers.ToList(), null);
        }

        return new OrderScope(false, null, null);
    }

    private async Task<bool> IsOrderInUserScopeAsync(
        Pedido pedido,
        string? rol,
        string? dui,
        Guid? userId,
        string? codVendedor,
        string? division,
        CancellationToken cancellationToken)
    {
        var scope = await ResolveOrderScopeAsync(rol, dui, userId, codVendedor, null, division, cancellationToken);
        if (!scope.IsAllowed)
            return false;

        if (scope.SellerCodes is not null &&
            !scope.SellerCodes.Any(s => string.Equals(s, pedido.CodVendedor?.Trim(), StringComparison.OrdinalIgnoreCase)))
            return false;

        if (!string.IsNullOrWhiteSpace(scope.CustomerCode) &&
            !string.Equals(scope.CustomerCode, pedido.CodCliente?.Trim(), StringComparison.OrdinalIgnoreCase))
            return false;

        return true;
    }

    private static bool IsSameOrder(Pedido a, Pedido b)
        => a.Id == b.Id ||
           (!string.IsNullOrWhiteSpace(a.NumPedido) &&
            string.Equals(a.NumPedido.Trim(), b.NumPedido?.Trim(), StringComparison.OrdinalIgnoreCase) &&
            string.Equals(a.CodCliente.Trim(), b.CodCliente?.Trim(), StringComparison.OrdinalIgnoreCase) &&
            string.Equals(a.CodVendedor.Trim(), b.CodVendedor?.Trim(), StringComparison.OrdinalIgnoreCase));

    private async Task<IReadOnlyCollection<Pedido>> ObtenerAlcanceAsync(string? rol, string? dui, Guid? userId, string? codVendedor, string? division, CancellationToken cancellationToken)
    {
        var pedidos = await _pedidoRepository.ObtenerTodosAsync(cancellationToken);
        if (Sagrisa.Application.Common.DivisionScopeHelper.IsGlobalPrivileged(rol)) return pedidos;
        if (Sagrisa.Application.Common.DivisionScopeHelper.IsDivisionManager(rol))
        {
            if (_usuarioRepository is null) return [];
            var users = await _usuarioRepository.ObtenerTodosAsync(cancellationToken);
            var sellers = Sagrisa.Application.Common.DivisionScopeHelper.GetManagerSellerCodes(users, division, dui);
            return pedidos.Where(x => x.CodVendedor is not null && sellers.Contains(x.CodVendedor)).ToList();
        }
        if (string.Equals(rol, "Cliente", StringComparison.OrdinalIgnoreCase))
        {
            var cliente = (await _clienteRepository.ObtenerTodosAsync(cancellationToken))
                .FirstOrDefault(x => string.Equals(x.Dui, dui, StringComparison.OrdinalIgnoreCase) || (userId.HasValue && x.ProfileId == userId));
            return cliente is null ? [] : pedidos.Where(x => string.Equals(x.CodCliente, cliente.CodCliente, StringComparison.OrdinalIgnoreCase)).ToList();
        }
        if (string.Equals(rol, "Vendedor", StringComparison.OrdinalIgnoreCase))
            return string.IsNullOrWhiteSpace(codVendedor) ? [] : pedidos.Where(x => string.Equals(x.CodVendedor, codVendedor, StringComparison.OrdinalIgnoreCase)).ToList();
        if (string.Equals(rol, "Supervisor", StringComparison.OrdinalIgnoreCase) && _usuarioRepository is not null)
        {
            var users = await _usuarioRepository.ObtenerTodosAsync(cancellationToken);
            var sellers = Sagrisa.Application.Common.DivisionScopeHelper.GetSupervisorSellerCodes(users, dui);
            return pedidos.Where(x => x.CodVendedor is not null && sellers.Contains(x.CodVendedor)).ToList();
        }
        return [];
    }
    private static DateTime? NormalizeDeliveryDate(DateTime? value)
    {
        if (!value.HasValue)
        {
            return null;
        }

        return value.Value.Kind switch
        {
            DateTimeKind.Utc => value.Value,
            DateTimeKind.Local => value.Value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value.Value, DateTimeKind.Utc)
        };
    }

    private async Task<Dictionary<string, string>> ObtenerMapaNombresClientesAsync(CancellationToken cancellationToken)
    {
        var allClientes = await _clienteRepository.ObtenerTodosAsync(cancellationToken) ?? [];
        return allClientes
            .Where(c => !string.IsNullOrWhiteSpace(c.CodCliente) && !string.IsNullOrWhiteSpace(c.NomCliente))
            .GroupBy(c => c.CodCliente.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().NomCliente, StringComparer.OrdinalIgnoreCase);
    }

    private static string? ObtenerNombreCliente(IReadOnlyDictionary<string, string> clienteNames, string? codCliente)
        => !string.IsNullOrWhiteSpace(codCliente) && clienteNames.TryGetValue(codCliente.Trim(), out var nom) ? nom : null;

    private static string? FirstNonEmpty(params string?[] values) => values.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x))?.Trim();
    private static PedidoEncabezadoDto MapToEncabezadoDto(Pedido p, string? nomCliente = null) => new() { Id = p.Id, NumPedido = p.NumPedido, CodCliente = p.CodCliente, NomCliente = string.IsNullOrWhiteSpace(nomCliente) ? p.CodCliente : nomCliente.Trim(), CodVendedor = p.CodVendedor, Tpago = p.Tpago, FechaPedido = p.FechaPedido.ToString("yyyy-MM-dd HH:mm:ss"), FechaEntrega = p.FechaEntrega?.ToString("yyyy-MM-dd"), PlazoEntregaPedido = p.PlazoEntregaPedido, Observacion = p.Observacion, TotalPedido = p.TotalPedido, Pais = p.Pais, IdDireccion = p.IdDireccion, DireccionEntrega = p.DireccionEntrega, Latitud = p.Latitud, Longitud = p.Longitud, Status = p.Status, IsSynced = p.IsSynced, EstCorr = p.EstCorr, FechHoraInsert = p.FechHoraInsert, Origen = p.Origen, IdBac = p.IdBac, IdClieCaf = p.IdClieCaf, EstadoBac = p.EstadoBac, OrderCaf = p.OrderCaf, Estatus = p.Estatus, NumFactura = p.NumFactura, ErrCorreo = p.ErrCorreo, CantidadItems = p.Detalles?.Count ?? 0 };
    private static PedidoDetalladoResponseDto MapToDetalladoResponseDto(Pedido p, string? nomCliente = null) => new() { Encabezado = MapToEncabezadoDto(p, nomCliente), Detalle = p.Detalles.Select(d => new PedidoDetalladoDto { Id = d.Id, OrderId = d.OrderId ?? p.Id, NumPedido = d.NumPedido, CodCliente = d.CodCliente, CodProducto = d.CodProducto, NomProducto = d.NomProducto, Presentacion = d.Presentacion, Cantidad = d.Cantidad, PrecioUnitario = d.PrecioUnitario, PrecioTotal = d.PrecioTotal, CodVendedor = d.CodVendedor, Bodega = d.Bodega, Origen = d.Origen }).ToList() };
}
