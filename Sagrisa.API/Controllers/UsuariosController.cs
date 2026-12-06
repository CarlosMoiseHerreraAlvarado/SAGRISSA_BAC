using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Sagrisa.Application.Common;
using Sagrisa.Application.DTOs.Auth;
using Sagrisa.Application.DTOs.Common;
using Sagrisa.Application.Interfaces.Repositories;
using Sagrisa.Domain.Common;

namespace Sagrisa.API.Controllers
{
    [Authorize(Roles = "Admin,Director,Gerente")]
    [Route("api/[controller]")]
    public class UsuariosController : SagrisaBaseController
    {
        private readonly IUsuarioRepository _usuarioRepository;

        public UsuariosController(IUsuarioRepository usuarioRepository)
        {
            _usuarioRepository = usuarioRepository;
        }

        [HttpGet]
        [ProducesResponseType(typeof(ApiResponse<PagedResult<UserProfileDto>>), StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        public async Task<IActionResult> ObtenerPaginado(
            [FromQuery] int pageNumber = 1,
            [FromQuery] int pageSize = 20,
            [FromQuery] string? query = null,
            CancellationToken cancellationToken = default)
        {
            var page = Math.Max(1, pageNumber);
            var size = Math.Clamp(pageSize, 1, 200);

            if (DivisionScopeHelper.IsDivisionManager(CurrentUserRole))
            {
                var allUsers = (await _usuarioRepository.ObtenerTodosAsync(cancellationToken)) ?? [];
                var hasDiv = !string.IsNullOrWhiteSpace(CurrentUserDivision);
                var hasDui = !string.IsNullOrWhiteSpace(CurrentUserDui);
                var filtered = (!hasDiv && !hasDui)
                    ? []
                    : allUsers.Where(u =>
                        (hasDiv && DivisionScopeHelper.MatchAreaOrDivision(u.Division, CurrentUserDivision)) ||
                        (hasDui && string.Equals(u.GerenciadoPor, CurrentUserDui, StringComparison.OrdinalIgnoreCase)));

                if (!string.IsNullOrWhiteSpace(query))
                {
                    var q = query.Trim();
                    filtered = filtered.Where(u =>
                        (u.Nombre?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false) ||
                        (u.Dui?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false) ||
                        (u.CodVendedor?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false));
                }

                var scopedList = filtered.OrderBy(u => u.Nombre).ToList();
                var scopedDtos = scopedList.Skip((page - 1) * size).Take(size).Select(MapProfile).ToList();
                return Ok(ApiResponse<PagedResult<UserProfileDto>>.Ok(new PagedResult<UserProfileDto>
                {
                    Items = scopedDtos,
                    PageNumber = page,
                    PageSize = size,
                    TotalCount = scopedList.Count
                }));
            }

            var paged = await _usuarioRepository.ObtenerPaginadoAsync(page, size, query, cancellationToken);
            var dtos = paged.Items.Select(MapProfile).ToList();

            var result = new PagedResult<UserProfileDto>
            {
                Items = dtos,
                PageNumber = paged.PageNumber,
                PageSize = paged.PageSize,
                TotalCount = paged.TotalCount
            };

            return Ok(ApiResponse<PagedResult<UserProfileDto>>.Ok(result));
        }

        [HttpGet("{dui}")]
        [ProducesResponseType(typeof(ApiResponse<UserProfileDto>), StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public async Task<IActionResult> ObtenerPorDui(string dui, CancellationToken cancellationToken)
        {
            var usuario = await _usuarioRepository.ObtenerPorDuiAsync(dui, cancellationToken);
            if (usuario is null)
            {
                return NotFound(ApiResponse<UserProfileDto>.Fail($"Usuario con DUI '{dui}' no encontrado."));
            }

            if (DivisionScopeHelper.IsDivisionManager(CurrentUserRole))
            {
                var allowed = (!string.IsNullOrWhiteSpace(CurrentUserDivision) && DivisionScopeHelper.MatchAreaOrDivision(usuario.Division, CurrentUserDivision)) ||
                              (!string.IsNullOrWhiteSpace(CurrentUserDui) && string.Equals(usuario.GerenciadoPor, CurrentUserDui, StringComparison.OrdinalIgnoreCase));
                if (!allowed) return Forbid();
            }

            return Ok(ApiResponse<UserProfileDto>.Ok(MapProfile(usuario)));
        }

        private static UserProfileDto MapProfile(Sagrisa.Domain.Entities.Usuario u) => new()
        {
            Id = u.Id,
            Dui = u.Dui,
            Nombre = u.Nombre,
            Division = u.Division,
            Pais = u.Pais,
            CodVendedor = u.CodVendedor,
            Cargo = u.Cargo,
            Email = u.Email,
            DocPersonal = u.DocPersonal,
            Rol = u.Rol,
            IsActive = u.IsActive,
            IsOfflineCapable = u.IsOfflineCapable
        };
    }
}
