using Sagrisa.Application.DTOs.Facturas;
using Sagrisa.Domain.Common;
using Sagrisa.Domain.Entities;

namespace Sagrisa.Application.Interfaces.Repositories
{
    public interface IClienteRepository
    {
        Task<IReadOnlyCollection<Cliente>> ObtenerTodosAsync(CancellationToken cancellationToken = default);
        Task<PagedResult<Cliente>> ObtenerPaginadoAsync(int pageNumber, int pageSize, string? vendedor, string? query, CancellationToken cancellationToken = default);
        Task<Cliente?> ObtenerPorCodigoAsync(string codigo, CancellationToken cancellationToken = default);
        Task<Cliente?> ObtenerPorCodigoGuatemalaAsync(string codigo, CancellationToken cancellationToken = default)
            => ObtenerPorCodigoAsync(codigo, cancellationToken);
        Task<Cliente?> ObtenerPorCodigoElSalvadorAsync(string codigo, CancellationToken cancellationToken = default)
            => ObtenerPorCodigoAsync(codigo, cancellationToken);
        Task<IReadOnlyCollection<Cliente>> ObtenerPorVendedorAsync(string codVendedor, CancellationToken cancellationToken = default);
        Task<bool> ActualizarDeudaAsync(string codCliente, decimal montoPagado, CancellationToken cancellationToken = default);
        Task<ClienteResumenFinancieroDto?> ObtenerResumenFinancieroAsync(string codCliente, CancellationToken cancellationToken = default)
            => Task.FromResult<ClienteResumenFinancieroDto?>(null);
        Task<IReadOnlyDictionary<string, ClienteResumenFinancieroDto>> ObtenerResumenFinancieroPorClientesAsync(IReadOnlyCollection<string>? codClientes = null, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyDictionary<string, ClienteResumenFinancieroDto>>(new Dictionary<string, ClienteResumenFinancieroDto>(StringComparer.OrdinalIgnoreCase));
    }
}
