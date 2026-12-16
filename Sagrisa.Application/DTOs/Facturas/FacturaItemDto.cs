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
        IReadOnlyCollection<FacturaPagoTransaccionDto> Pagos);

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
