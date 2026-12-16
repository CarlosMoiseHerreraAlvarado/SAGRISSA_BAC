namespace Sagrisa.Application.DTOs.Facturas
{
    public sealed record FacturaItemDto(string NomProducto, decimal Cantidad, decimal PrecioUnitario, decimal PrecioTotal);

    public sealed record FacturaPagoTransaccionDto(
        string Correlativo,
        string Fecha,
        decimal MontoAbono,
        decimal SaldoAnterior,
        decimal SaldoPosterior,
        string TipoPago,
        string Banco,
        string Estado);

    public sealed record FacturaDteItemDto(
        string? Code,
        string Name,
        decimal Quantity,
        decimal Price,
        decimal NonSubject,
        decimal Exempt);

    public sealed record FacturaDteTaxSummaryDto(
        decimal AffectedSum,
        decimal Iva13,
        decimal IvaRetained,
        decimal IvaPerceived,
        decimal ExemptSales,
        decimal NonSubjectSales,
        decimal Discount,
        string? TotalInWords);

    public sealed record FacturaDteEnriquecidoDto(
        string? DocumentTypeLabel,
        string? GenerationCode,
        string? ControlNumber,
        string? ReceptionSeal,
        string? TransmissionDate,
        string? BillingModel,
        string? TransmissionType,
        string? IssuerName,
        string? IssuerActivity,
        string? IssuerAddress,
        string? IssuerPhones,
        string? IssuerNit,
        string? IssuerNrc,
        string? CustomerNit,
        string? CustomerNrc,
        string? CustomerGiro,
        string? CustomerEmail,
        string? CustomerPhone,
        string? CustomerAddress,
        FacturaDteTaxSummaryDto? TaxSummary,
        IReadOnlyCollection<FacturaDteItemDto> Items);

    public sealed record FacturaEnriquecidaDto(
        string NumPedido,
        string FechaContable,
        string Bodega,
        string ObservacionPedido,
        string DireccionEntrega,
        int DiasVencido,
        string TerminoCredito,
        decimal UltimoPago,
        string FechaUltimoPago,
        int PromedioDiasPago,
        decimal TotalOriginal,
        IReadOnlyCollection<FacturaItemDto> Items,
        IReadOnlyCollection<FacturaPagoTransaccionDto> Pagos,
        FacturaDteEnriquecidoDto? Dte = null);

    public sealed record ClienteResumenFinancieroDto(
        string CodCliente,
        string NomCliente,
        decimal UltimoPago,
        string FechaUltimoPago,
        int PromedioDiasPago,
        decimal UltimaFactura,
        string FechaUltimaFactura,
        string TerminoCredito,
        int DiasCredito,
        decimal De0a30Dias,
        decimal De31a60Dias,
        decimal De61a90Dias,
        decimal De91a120Dias,
        decimal MasDe120Dias,
        decimal TotalDeuda,
        int FacturasAbiertas);
}
