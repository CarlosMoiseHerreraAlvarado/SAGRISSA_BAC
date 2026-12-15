using Sagrisa.Domain.Common;
using Sagrisa.Domain.Entities;

namespace Sagrisa.Application.Interfaces.Repositories
{
    public interface IPedidoRepository
    {
        Task<IReadOnlyCollection<Pedido>> ObtenerTodosAsync(CancellationToken cancellationToken = default);
        Task<PagedResult<Pedido>> ObtenerPaginadoAsync(int pageNumber, int pageSize, string? codVendedor, string? codCliente, CancellationToken cancellationToken = default);
        Task<PagedResult<Pedido>?> ObtenerPaginadoAlcanceAsync(
            int pageNumber,
            int pageSize,
            IReadOnlyCollection<string>? codVendedores,
            string? codCliente,
            string? query,
            IReadOnlyCollection<string>? matchedClientCodes,
            CancellationToken cancellationToken = default)
            => Task.FromResult<PagedResult<Pedido>?>(null);
        Task<Pedido?> ObtenerPorNumeroAsync(string numero, CancellationToken cancellationToken = default);
        Task<Pedido?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default);
        Task<decimal?> ObtenerPrecioEspecialClienteAsync(string codCliente, string codProducto, decimal cantidad, string? pais = null, CancellationToken cancellationToken = default)
            => Task.FromResult<decimal?>(null);
        Task<Pedido> CrearAsync(Pedido pedido, CancellationToken cancellationToken = default);
        Task<string> ObtenerSiguienteCorrelativoAsync(string? pais = null, CancellationToken cancellationToken = default);
        Task<bool> ActualizarEstadoAsync(string numero, string estatus, string? numFactura, CancellationToken cancellationToken = default);
    Task<bool> ActualizarEstadoAsync(string numero, string estatus, string? numFactura, string? pais, CancellationToken cancellationToken = default)
        => ActualizarEstadoAsync(numero, estatus, numFactura, cancellationToken);
    }
}
