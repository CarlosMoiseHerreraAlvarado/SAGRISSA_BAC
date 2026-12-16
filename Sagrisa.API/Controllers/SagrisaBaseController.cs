using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Sagrisa.Application.Common;
using Sagrisa.Application.Interfaces.Repositories;
using Sagrisa.Domain.Common;

namespace Sagrisa.API.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public abstract class SagrisaBaseController : ControllerBase
    {
        protected string? CurrentUserDui => User.FindFirst("dui")?.Value ?? User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        protected string? CurrentUserRole => User.FindFirst(ClaimTypes.Role)?.Value ?? User.FindFirst("role")?.Value;
        protected string? CurrentUserCodVendedor => User.FindFirst("codVendedor")?.Value;
        protected string? CurrentUserDivision => User.FindFirst("division")?.Value ?? User.FindFirst("area")?.Value;
        protected string? CurrentUserPais => User.FindFirst("pais")?.Value;
        protected Guid? CurrentUserId => Guid.TryParse(User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value, out var id) ? id : null;

        protected bool IsGlobalPrivileged() => DivisionScopeHelper.IsGlobalPrivileged(CurrentUserRole);

        protected async Task<HashSet<string>> GetScopedSellerCodesAsync(
            IUsuarioRepository usuarioRepository,
            CancellationToken cancellationToken = default)
        {
            if (DivisionScopeHelper.IsSeller(CurrentUserRole))
            {
                return string.IsNullOrWhiteSpace(CurrentUserCodVendedor)
                    ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                    : new HashSet<string>([CurrentUserCodVendedor], StringComparer.OrdinalIgnoreCase);
            }

            var users = (await usuarioRepository.ObtenerTodosAsync(cancellationToken)) ?? [];
            if (DivisionScopeHelper.IsDivisionManager(CurrentUserRole))
            {
                return DivisionScopeHelper.GetManagerSellerCodes(users, CurrentUserDivision, CurrentUserDui, CurrentUserCodVendedor);
            }

            if (DivisionScopeHelper.IsSupervisor(CurrentUserRole))
            {
                return DivisionScopeHelper.GetSupervisorSellerCodes(users, CurrentUserDui, CurrentUserCodVendedor, CurrentUserDivision);
            }

            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        protected async Task<HashSet<string>?> GetScopedCustomerCodesAsync(
            IClienteRepository clienteRepository,
            IUsuarioRepository usuarioRepository,
            CancellationToken cancellationToken = default)
        {
            if (IsGlobalPrivileged())
            {
                return null;
            }

            if (DivisionScopeHelper.IsCustomer(CurrentUserRole))
            {
                var customers = (await clienteRepository.ObtenerTodosAsync(cancellationToken)) ?? [];
                var own = customers.FirstOrDefault(x =>
                    string.Equals(x.Dui, CurrentUserDui, StringComparison.OrdinalIgnoreCase) ||
                    (CurrentUserId.HasValue && x.ProfileId == CurrentUserId));
                if (own is not null)
                    return new HashSet<string>([own.CodCliente], StringComparer.OrdinalIgnoreCase);

                // Respaldo para clientes en HOLD = 1 en GP: ClientesSV/GT los filtra, pero el JWT autenticado conserva su CodCliente en CurrentUserDui.
                if (!string.IsNullOrWhiteSpace(CurrentUserDui))
                    return new HashSet<string>([CurrentUserDui.Trim()], StringComparer.OrdinalIgnoreCase);

                return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            }

            var allCustomers = (await clienteRepository.ObtenerTodosAsync(cancellationToken)) ?? [];
            var sellers = await GetScopedSellerCodesAsync(usuarioRepository, cancellationToken);
            return allCustomers
                .Where(x => x.Vendedor is not null && sellers.Contains(x.Vendedor))
                .Select(x => x.CodCliente)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        protected IActionResult HandleResponse<T>(ApiResponse<T> response)
        {
            if (response.Success)
            {
                return Ok(response);
            }

            if (response.Message.Contains("no encontrado", StringComparison.OrdinalIgnoreCase))
            {
                return NotFound(response);
            }

            if (response.Message.Contains("incorrectos", StringComparison.OrdinalIgnoreCase) ||
                response.Message.Contains("no autorizado", StringComparison.OrdinalIgnoreCase))
            {
                return Unauthorized(response);
            }

            return BadRequest(response);
        }

        protected IActionResult HandleResponse(ApiResponse response)
        {
            if (response.Success)
            {
                return Ok(response);
            }

            if (response.Message.Contains("no encontrado", StringComparison.OrdinalIgnoreCase))
            {
                return NotFound(response);
            }

            return BadRequest(response);
        }
    }
}
