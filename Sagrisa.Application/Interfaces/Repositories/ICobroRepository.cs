using System.Collections.Generic;
using Sagrisa.Application.DTOs.Cobros;
using Sagrisa.Domain.Common;
using Sagrisa.Domain.Entities;

namespace Sagrisa.Application.Interfaces.Repositories
{
    public interface ICobroRepository
    {
        Task<IReadOnlyCollection<Cobro>> ObtenerTodosAsync(CancellationToken cancellationToken = default);
        Task<PagedResult<Cobro>> ObtenerPaginadoAsync(int pageNumber, int pageSize, string? codCliente, string? codVendedor, CancellationToken cancellationToken = default);
        Task<PagedResult<Cobro>> ObtenerPorClientesAsync(IReadOnlyCollection<string> codClientes, int pageNumber = 1, int pageSize = 50, string? codVendedor = null, CancellationToken cancellationToken = default);
        Task<Cobro?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default);
        Task<IReadOnlyList<Cobro>> ObtenerPorCorrelativoAsync(string correlativo, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<Cobro>>([]);
        Task<CalenReciboResult?> ObtenerReciboRegistradoAsync(Guid idempotencyId, CancellationToken cancellationToken = default)
            => Task.FromResult<CalenReciboResult?>(null);
        Task<Cobro?> BuscarDuplicadoAsync(Guid? id, Guid facturaId, string? referencia, CancellationToken cancellationToken = default);
        Task<IReadOnlyDictionary<string, decimal>> ObtenerAbonosEnTransitoPorClienteAsync(string codCliente, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyDictionary<string, decimal>>(new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase));
        Task<Cobro> CrearAsync(Cobro cobro, CancellationToken cancellationToken = default);
        Task<CalenReciboResult> RegistrarReciboAsync(CalenReciboCommand command, CancellationToken cancellationToken = default);
        Task<Cobro?> AplicarAsync(Guid id, CancellationToken cancellationToken = default);
        Task<bool> ActualizarEstadoAsync(Guid id, Sagrisa.Domain.Enums.PaymentStatus status, CancellationToken cancellationToken = default);
    }
}
