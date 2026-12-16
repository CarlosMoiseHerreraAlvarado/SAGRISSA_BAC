using Sagrisa.Application.DTOs.Facturas;
using Sagrisa.Domain.Common;
using Sagrisa.Domain.Entities;

namespace Sagrisa.Application.Interfaces.Repositories
{
    public interface IFacturaRepository
    {
        Task<IReadOnlyCollection<Factura>> ObtenerTodosAsync(CancellationToken cancellationToken = default);
        Task<PagedResult<Factura>> ObtenerPaginadoAsync(int pageNumber, int pageSize, string? codCliente, CancellationToken cancellationToken = default);
        Task<PagedResult<Factura>> ObtenerPorClientesAsync(IReadOnlyCollection<string> codClientes, int pageNumber = 1, int pageSize = 500, CancellationToken cancellationToken = default);
        Task<Factura?> ObtenerPorNumeroAsync(string numFactura, CancellationToken cancellationToken = default);
        Task<Factura?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default);
        Task<bool> AplicarPagoAsync(Guid facturaId, decimal monto, CancellationToken cancellationToken = default);
        Task<IReadOnlyCollection<FacturaItemDto>> ObtenerItemsPorFacturaAsync(string numFactura, CancellationToken cancellationToken = default);
        Task<FacturaEnriquecidaDto?> ObtenerDetalleEnriquecidoAsync(Factura factura, CancellationToken cancellationToken = default)
            => Task.FromResult<FacturaEnriquecidaDto?>(null);
    }
}
