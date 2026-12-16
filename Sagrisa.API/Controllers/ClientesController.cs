using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Sagrisa.Application.DTOs.Clientes;
using Sagrisa.Application.DTOs.Common;
using Sagrisa.Application.Interfaces.Repositories;
using Sagrisa.Application.Interfaces.Services;
using Sagrisa.Domain.Common;

namespace Sagrisa.API.Controllers
{
    [Authorize(Roles = "Vendedor,vendedor,Supervisor,supervisor,Gerente,gerente,Director,director,Admin,admin")]
    [Route("api/[controller]")]
    public class ClientesController : SagrisaBaseController
    {
        private readonly IClienteService _clienteService;
        private readonly IClienteRepository? _clienteRepository;
        private readonly ICobroRepository? _cobroRepository;
        private readonly IUsuarioRepository? _usuarioRepository;

        public ClientesController(
            IClienteService clienteService,
            IClienteRepository? clienteRepository = null,
            ICobroRepository? cobroRepository = null,
            IUsuarioRepository? usuarioRepository = null)
        {
            _clienteService = clienteService;
            _clienteRepository = clienteRepository;
            _cobroRepository = cobroRepository;
            _usuarioRepository = usuarioRepository;
        }

        /// <summary>
        /// Obtiene el catálogo de clientes con paginación y búsqueda.
        /// </summary>
        [HttpGet]
        [ProducesResponseType(typeof(ApiResponse<PagedResult<ClienteDto>>), StatusCodes.Status200OK)]
        public async Task<IActionResult> ObtenerPaginado(
            [FromQuery] int pageNumber = 1,
            [FromQuery] int pageSize = 20,
            [FromQuery] string? vendedor = null,
            [FromQuery] string? query = null,
            CancellationToken cancellationToken = default)
        {
            var filter = new PaginationFilter(pageNumber, pageSize, query);
            var effectiveVendedor = (string.Equals(CurrentUserRole, "Admin", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(CurrentUserRole, "Director", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(CurrentUserRole, "Gerente", StringComparison.OrdinalIgnoreCase))
                ? vendedor
                : CurrentUserCodVendedor;

            var result = await _clienteService.ObtenerPaginadoParaUsuarioAsync(
                filter, CurrentUserRole, CurrentUserDui, CurrentUserId, effectiveVendedor, cancellationToken, CurrentUserDivision);

            return HandleResponse(result);
        }

        /// <summary>
        /// Obtiene un cliente por su código único de Dynamics GP.
        /// </summary>
        [HttpGet("{codigo}")]
        [ProducesResponseType(typeof(ApiResponse<ClienteDto>), StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public async Task<IActionResult> ObtenerPorCodigo(string codigo, CancellationToken cancellationToken)
        {
            var result = await _clienteService.ObtenerPorCodigoParaUsuarioAsync(codigo, CurrentUserRole, CurrentUserDui, CurrentUserId, CurrentUserCodVendedor, cancellationToken, CurrentUserDivision);
            return HandleResponse(result);
        }

        /// <summary>
        /// Obtiene resumen financiero (último pago, promedio días de pago, antigüedad GP y últimas transacciones) del cliente.
        /// </summary>
        [HttpGet("{codigo}/resumen-financiero")]
        public async Task<IActionResult> ObtenerResumenFinanciero(string codigo, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(codigo))
                return BadRequest(new { success = false, message = "Código de cliente inválido." });

            var trimmed = codigo.Trim();
            if (_clienteRepository is not null && _usuarioRepository is not null)
            {
                var allowed = await GetScopedCustomerCodesAsync(_clienteRepository, _usuarioRepository, cancellationToken);
                if (allowed is not null && !allowed.Contains(trimmed))
                    return Forbid();
            }

            var resumen = _clienteRepository is not null
                ? await _clienteRepository.ObtenerResumenFinancieroAsync(trimmed, cancellationToken)
                : null;

            var transacciones = _cobroRepository is not null
                ? (await _cobroRepository.ObtenerPaginadoAsync(1, 25, trimmed, null, cancellationToken)).Items
                    .Select(c => new
                    {
                        id = c.Id,
                        correlativo = c.Referencia?.Split('|')[0] ?? string.Empty,
                        invoiceNumber = c.NumFactura,
                        amount = c.Monto,
                        paymentMethod = c.MetodoPago.ToString().ToLowerInvariant(),
                        reference = c.Referencia,
                        date = c.CreatedAt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                        status = c.Status.ToString().ToLowerInvariant()
                    })
                    .ToList()
                : [];

            var data = new
            {
                codCliente = trimmed,
                lastPayment = resumen?.UltimoPago ?? 0m,
                lastPaymentDate = resumen?.FechaUltimoPago ?? string.Empty,
                daysToPay = resumen?.PromedioDiasPago ?? 0,
                lastInvoice = resumen?.UltimaFactura ?? 0m,
                lastInvoiceDate = resumen?.FechaUltimaFactura ?? string.Empty,
                creditTerm = resumen?.TerminoCredito ?? string.Empty,
                creditDays = resumen?.DiasCredito ?? 0,
                totalDebt = resumen?.TotalDeuda ?? 0m,
                openInvoices = resumen?.FacturasAbiertas ?? 0,
                aging = resumen is null
                    ? Array.Empty<object>()
                    : new object[]
                    {
                        new { range = "0-30 días", amount = resumen.De0a30Dias },
                        new { range = "31-60 días", amount = resumen.De31a60Dias },
                        new { range = "61-90 días", amount = resumen.De61a90Dias },
                        new { range = "91-120 días", amount = resumen.De91a120Dias },
                        new { range = "+120 días", amount = resumen.MasDe120Dias }
                    },
                transactions = transacciones
            };

            return Ok(new { success = true, message = "Resumen financiero obtenido.", data });
        }
    }
}
