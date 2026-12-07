using Sagrisa.Domain.Entities;

namespace Sagrisa.Application.Interfaces.Repositories;

public sealed record VentaMetaMensual(
    string Pais,
    string Moneda,
    string CodVendedor,
    string DivisionCodigo,
    int Ano,
    int Mes,
    decimal Ventas,
    decimal Presupuesto);

public sealed record CobroMetaMensual(
    string Pais,
    string Moneda,
    string CodVendedor,
    int Ano,
    int Mes,
    decimal Cobros,
    decimal PresupuestoCobros);

public sealed record RendimientoRealResultado(
    IReadOnlyCollection<VentaMetaMensual> VentasPorDivisionMes,
    IReadOnlyCollection<CobroMetaMensual> CobrosPorMes)
{
    public static readonly RendimientoRealResultado Empty = new([], []);
}

public interface IMetaRepository
{
    Task<IReadOnlyCollection<MetaComercial>> ObtenerAsync(DateTime periodoInicio, DateTime periodoFin, CancellationToken cancellationToken = default);

    Task<RendimientoRealResultado> ObtenerRendimientoRealAsync(
        int ano,
        int mesInicio,
        int mesFin,
        IReadOnlyCollection<string>? codVendedores = null,
        CancellationToken cancellationToken = default);
}
