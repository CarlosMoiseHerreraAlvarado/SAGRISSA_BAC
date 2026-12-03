namespace Sagrisa.Application.DTOs.Facturas
{
    public sealed record FacturaItemDto(string NomProducto, decimal Cantidad, decimal PrecioUnitario, decimal PrecioTotal);
}
