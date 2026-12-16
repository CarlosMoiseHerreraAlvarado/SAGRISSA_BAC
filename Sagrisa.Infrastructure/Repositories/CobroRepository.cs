using Sagrisa.Application.DTOs.Cobros;
using Sagrisa.Application.Interfaces.Repositories;
using Sagrisa.Domain.Common;
using Sagrisa.Domain.Entities;
using Sagrisa.Domain.Enums;

namespace Sagrisa.Infrastructure.Repositories
{
    public class CobroRepository : ICobroRepository
    {
        private static readonly List<Cobro> _cobros = [];
        private static int _correlativoSeq = 3858;
        private static readonly object _sync = new();

        public Task<IReadOnlyCollection<Cobro>> ObtenerTodosAsync(CancellationToken cancellationToken = default)
        {
            return Task.FromResult<IReadOnlyCollection<Cobro>>(_cobros);
        }

        public Task<PagedResult<Cobro>> ObtenerPaginadoAsync(int pageNumber, int pageSize, string? codCliente, string? codVendedor, CancellationToken cancellationToken = default)
        {
            var queryable = _cobros.AsQueryable();

            if (!string.IsNullOrWhiteSpace(codCliente))
            {
                queryable = queryable.Where(c => string.Equals(c.CodCliente, codCliente.Trim(), StringComparison.OrdinalIgnoreCase));
            }

            if (!string.IsNullOrWhiteSpace(codVendedor))
            {
                queryable = queryable.Where(c => string.Equals(c.CodVendedor, codVendedor.Trim(), StringComparison.OrdinalIgnoreCase));
            }

            var page = Math.Max(1, pageNumber);
            var size = Math.Clamp(pageSize, 1, 200);
            var totalCount = queryable.Count();
            var items = queryable
                .OrderByDescending(c => c.CreatedAt)
                .Skip((page - 1) * size)
                .Take(size)
                .ToList();

            return Task.FromResult(new PagedResult<Cobro>
            {
                Items = items,
                PageNumber = page,
                PageSize = size,
                TotalCount = totalCount
            });
        }

        public Task<PagedResult<Cobro>> ObtenerPorClientesAsync(IReadOnlyCollection<string> codClientes, int pageNumber = 1, int pageSize = 50, string? codVendedor = null, CancellationToken cancellationToken = default)
        {
            var page = Math.Max(1, pageNumber);
            var size = Math.Clamp(pageSize, 1, 200);
            if (codClientes is null || codClientes.Count == 0)
            {
                return Task.FromResult(new PagedResult<Cobro> { Items = [], PageNumber = page, PageSize = size, TotalCount = 0 });
            }

            var set = codClientes.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var queryable = _cobros.Where(c => set.Contains(c.CodCliente));
            if (!string.IsNullOrWhiteSpace(codVendedor))
            {
                queryable = queryable.Where(c => string.Equals(c.CodVendedor, codVendedor.Trim(), StringComparison.OrdinalIgnoreCase));
            }

            var list = queryable.OrderByDescending(c => c.CreatedAt).ToList();
            return Task.FromResult(new PagedResult<Cobro>
            {
                Items = list.Skip((page - 1) * size).Take(size).ToList(),
                PageNumber = page,
                PageSize = size,
                TotalCount = list.Count
            });
        }

        public Task<Cobro?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default)
        {
            lock (_sync)
            {
                var cobro = _cobros.FirstOrDefault(c => c.Id == id);
                return Task.FromResult(cobro);
            }
        }

        public Task<IReadOnlyList<Cobro>> ObtenerPorCorrelativoAsync(string correlativo, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(correlativo))
                return Task.FromResult<IReadOnlyList<Cobro>>([]);
            var norm = correlativo.Trim();
            lock (_sync)
            {
                var matches = _cobros
                    .Where(x => x.Referencia != null && x.Referencia.StartsWith(norm, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(x => x.NumFactura)
                    .ToList();
                return Task.FromResult<IReadOnlyList<Cobro>>(matches);
            }
        }

        public Task<CalenReciboResult?> ObtenerReciboRegistradoAsync(Guid idempotencyId, CancellationToken cancellationToken = default)
        {
            lock (_sync)
            {
                var existing = _cobros.FirstOrDefault(c => c.Id == idempotencyId);
                if (existing is null)
                    return Task.FromResult<CalenReciboResult?>(null);

                var corr = ExtractCorrelativo(existing.Referencia) ?? existing.Referencia ?? "CI000000";
                var related = _cobros
                    .Where(c => c.Referencia != null && c.Referencia.StartsWith($"{corr}|", StringComparison.OrdinalIgnoreCase))
                    .ToList();
                return Task.FromResult<CalenReciboResult?>(new CalenReciboResult(corr, true, related.Count > 0 ? related : [existing]));
            }
        }

        public Task<Cobro?> BuscarDuplicadoAsync(Guid? id, Guid facturaId, string? referencia, CancellationToken cancellationToken = default)
        {
            lock (_sync)
            {
                var found = _cobros.FirstOrDefault(x =>
                    (id.HasValue && x.Id == id.Value) ||
                    (!string.IsNullOrWhiteSpace(referencia) && x.FacturaId == facturaId && string.Equals(x.Referencia, referencia.Trim(), StringComparison.OrdinalIgnoreCase)));
                return Task.FromResult(found);
            }
        }

        public Task<IReadOnlyDictionary<string, decimal>> ObtenerAbonosEnTransitoPorClienteAsync(string codCliente, CancellationToken cancellationToken = default)
        {
            var result = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(codCliente))
                return Task.FromResult<IReadOnlyDictionary<string, decimal>>(result);

            var trimmed = codCliente.Trim();
            lock (_sync)
            {
                foreach (var c in _cobros)
                {
                    if (c.Status == PaymentStatus.Rejected) continue;
                    if (!string.Equals(c.CodCliente?.Trim(), trimmed, StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.IsNullOrWhiteSpace(c.NumFactura) || c.Monto <= 0m) continue;

                    var key = c.NumFactura.Trim();
                    result[key] = decimal.Round(result.GetValueOrDefault(key) + c.Monto, 2, MidpointRounding.AwayFromZero);
                }
            }

            return Task.FromResult<IReadOnlyDictionary<string, decimal>>(result);
        }

        public Task<Cobro> CrearAsync(Cobro cobro, CancellationToken cancellationToken = default)
        {
            _cobros.Insert(0, cobro);
            return Task.FromResult(cobro);
        }

        public Task<CalenReciboResult> RegistrarReciboAsync(CalenReciboCommand command, CancellationToken cancellationToken = default)
        {
            lock (_sync)
            {
                var existing = _cobros.FirstOrDefault(c => c.Id == command.IdempotencyId);
                if (existing is not null)
                {
                    var existingCorr = ExtractCorrelativo(existing.Referencia) ?? "CI000000";
                    var related = _cobros.Where(c => c.Referencia != null && c.Referencia.StartsWith(existingCorr, StringComparison.OrdinalIgnoreCase)).ToList();
                    return Task.FromResult(new CalenReciboResult(existingCorr, true, related.Count > 0 ? related : [existing]));
                }

                var correlativo = $"CI{_correlativoSeq++:000000}";
                var created = new List<Cobro>();
                var now = DateTime.UtcNow;
                foreach (var linea in command.Lineas)
                {
                    var refCompuesta = string.IsNullOrWhiteSpace(linea.CobroItem.Referencia)
                        ? $"{correlativo}|{linea.Identificador}"
                        : $"{correlativo}|{linea.Identificador}|{linea.CobroItem.Referencia}";
                    if (refCompuesta.Length > 100) refCompuesta = refCompuesta[..100];

                    var cobro = new Cobro
                    {
                        Id = linea.CobroItem.CobroId,
                        FacturaId = linea.CobroItem.FacturaId,
                        NumFactura = linea.NumFactura,
                        CodCliente = command.CodCliente,
                        CodVendedor = command.CodVendedor,
                        Monto = linea.MontoAbono,
                        MetodoPago = linea.CobroItem.MetodoPago,
                        Referencia = refCompuesta,
                        ComprobanteUrl = command.ComprobanteRutaPrincipal,
                        FirmaUrl = command.FirmaDataUrlPrincipal,
                        Status = PaymentStatus.Pending,
                        Notas = command.Observaciones,
                        CreatedAt = now
                    };
                    _cobros.Insert(0, cobro);
                    created.Add(cobro);
                }

                return Task.FromResult(new CalenReciboResult(correlativo, false, created));
            }
        }

        public Task<Cobro?> AplicarAsync(Guid id, CancellationToken cancellationToken = default)
        {
            var cobro = _cobros.FirstOrDefault(c => c.Id == id);
            if (cobro is not null) cobro.Status = PaymentStatus.Applied;
            return Task.FromResult(cobro);
        }

        public Task<bool> ActualizarEstadoAsync(Guid id, PaymentStatus status, CancellationToken cancellationToken = default)
        {
            var cobro = _cobros.FirstOrDefault(c => c.Id == id);
            if (cobro is null) return Task.FromResult(false);

            cobro.Status = status;
            return Task.FromResult(true);
        }

        private static string? ExtractCorrelativo(string? referencia)
        {
            if (string.IsNullOrWhiteSpace(referencia)) return null;
            var idx = referencia.IndexOf('|');
            return idx > 0 ? referencia[..idx].Trim() : referencia.Trim();
        }
    }
}
