using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Sagrisa.API.Helpers;
using Sagrisa.Application.DTOs.Facturas;
using Sagrisa.Application.Interfaces.Repositories;
using Sagrisa.Domain.Entities;
using Sagrisa.Domain.Enums;
using System.Globalization;

namespace Sagrisa.API.Controllers;

[Authorize(Roles = "Cliente,cliente,Vendedor,vendedor,Supervisor,supervisor,Gerente,gerente,Director,director,Admin,admin")]
[Route("api/invoices")]
public sealed class FacturasController(
    IFacturaRepository facturaRepository,
    IClienteRepository clienteRepository,
    IPedidoRepository pedidoRepository,
    IUsuarioRepository usuarioRepository) : SagrisaBaseController
{
    [HttpGet]
    public async Task<IActionResult> Obtener([FromQuery] int pageNumber = 1, [FromQuery] int pageSize = 200, [FromQuery] string? codCliente = null, CancellationToken cancellationToken = default)
    {
        var allowed = await GetAllowedCustomerCodes(cancellationToken);
        var page = Math.Max(1, pageNumber);
        var size = Math.Clamp(pageSize, 1, 500);

        IReadOnlyCollection<Factura> items;
        if (!string.IsNullOrWhiteSpace(codCliente))
        {
            var trimmed = codCliente.Trim();
            if (allowed is not null && !allowed.Contains(trimmed))
            {
                return Ok(new { success = true, message = "Facturas obtenidas.", data = Array.Empty<object>() });
            }
            items = (await facturaRepository.ObtenerPaginadoAsync(page, size, trimmed, cancellationToken)).Items;
        }
        else if (allowed is null)
        {
            items = (await facturaRepository.ObtenerPaginadoAsync(page, size, null, cancellationToken)).Items;
        }
        else if (allowed.Count == 0)
        {
            items = [];
        }
        else
        {
            items = (await facturaRepository.ObtenerPorClientesAsync(allowed, page, size, cancellationToken)).Items;
        }

        var data = items.Select(MapSummary).ToList();
        return Ok(new { success = true, message = "Facturas obtenidas.", data });
    }

    [HttpGet("{id}")]
    public async Task<IActionResult> ObtenerDetalle(string id, CancellationToken cancellationToken)
    {
        Factura? factura = Guid.TryParse(id, out var guid) ? await facturaRepository.ObtenerPorIdAsync(guid, cancellationToken) : await facturaRepository.ObtenerPorNumeroAsync(id, cancellationToken);
        if (factura is null || !await CanAccessCustomer(factura.CodCliente, cancellationToken)) return NotFound(new { success = false, message = "Factura no encontrada." });
        var cliente = await clienteRepository.ObtenerPorCodigoAsync(factura.CodCliente, cancellationToken);
        var pedido = factura.OrderId.HasValue ? await pedidoRepository.ObtenerPorIdAsync(factura.OrderId.Value, cancellationToken) : null;
        var enriched = await facturaRepository.ObtenerDetalleEnriquecidoAsync(factura, cancellationToken);

        object[] items;
        if (enriched?.Dte is { Items.Count: > 0 } dteWithItems && (pedido is null || !pedido.Detalles.Any()))
        {
            items = dteWithItems.Items.Select(x => (object)new
            {
                code = x.Code,
                name = x.Name,
                quantity = x.Quantity,
                price = x.Price,
                nonSubject = x.NonSubject,
                exempt = x.Exempt
            }).ToArray();
        }
        else if (pedido is not null && pedido.Detalles.Any())
        {
            items = pedido.Detalles.Select(x => (object)new { code = x.CodProducto, name = x.NomProducto, quantity = x.Cantidad, price = x.PrecioUnitario }).ToArray();
        }
        else if (enriched is not null && enriched.Items.Count > 0)
        {
            items = enriched.Items.Select(x => (object)new { name = x.NomProducto, quantity = x.Cantidad, price = x.PrecioUnitario }).ToArray();
        }
        else
        {
            var erpItems = await facturaRepository.ObtenerItemsPorFacturaAsync(factura.NumFactura, cancellationToken);
            items = erpItems.Select(x => (object)new { name = x.NomProducto, quantity = x.Cantidad, price = x.PrecioUnitario }).ToArray();
        }

        var customerName = !string.IsNullOrWhiteSpace(cliente?.NomCliente)
            ? cliente.NomCliente
            : (await clienteRepository.ObtenerResumenFinancieroAsync(factura.CodCliente, cancellationToken))?.NomCliente ?? factura.CodCliente;

        var orderNumber = !string.IsNullOrWhiteSpace(pedido?.NumPedido)
            ? pedido.NumPedido
            : enriched?.NumPedido ?? string.Empty;
        var deliveryAddress = !string.IsNullOrWhiteSpace(pedido?.DireccionEntrega)
            ? pedido.DireccionEntrega
            : enriched?.DireccionEntrega ?? cliente?.Ciudad ?? string.Empty;
        var deliveryNotes = !string.IsNullOrWhiteSpace(pedido?.Observacion)
            ? pedido.Observacion
            : enriched?.ObservacionPedido ?? string.Empty;
        var dateValue = !string.IsNullOrWhiteSpace(enriched?.FechaContable)
            ? enriched.FechaContable
            : factura.FechaEmision.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var totalValue = enriched is not null && enriched.TotalOriginal > factura.TotalFactura
            ? enriched.TotalOriginal
            : factura.TotalFactura;
        var payments = (enriched?.Pagos ?? [])
            .Select(p => new
            {
                correlativo = p.Correlativo,
                date = p.Fecha,
                amount = p.MontoAbono,
                previousBalance = p.SaldoAnterior,
                newBalance = p.SaldoPosterior,
                paymentMethod = p.TipoPago,
                bank = p.Banco,
                status = p.Estado
            })
            .ToArray();

        var dteInfo = enriched?.Dte;
        var data = new
        {
            id = factura.Id,
            number = factura.NumFactura,
            date = dateValue,
            total = totalValue,
            balance = factura.Saldo,
            status = MapStatus(factura),
            orderNumber,
            dueDate = factura.FechaVencimiento.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            daysOverdue = enriched?.DiasVencido ?? 0,
            creditTerm = enriched?.TerminoCredito ?? cliente?.TPago ?? string.Empty,
            warehouse = enriched?.Bodega ?? string.Empty,
            sellerCode = pedido?.CodVendedor ?? cliente?.Vendedor ?? string.Empty,
            lastPayment = enriched?.UltimoPago ?? 0m,
            lastPaymentDate = enriched?.FechaUltimoPago ?? string.Empty,
            daysToPay = enriched?.PromedioDiasPago ?? 0,
            customer = new
            {
                name = customerName,
                id = factura.CodCliente,
                nit = dteInfo?.CustomerNit,
                nrc = dteInfo?.CustomerNrc,
                giro = dteInfo?.CustomerGiro,
                email = dteInfo?.CustomerEmail ?? cliente?.Correo,
                phone = dteInfo?.CustomerPhone,
                address = dteInfo?.CustomerAddress ?? deliveryAddress
            },
            items,
            payments,
            delivery = new { address = deliveryAddress, notes = deliveryNotes },
            dte = dteInfo is null ? null : new
            {
                documentTypeLabel = dteInfo.DocumentTypeLabel,
                generationCode = dteInfo.GenerationCode,
                controlNumber = dteInfo.ControlNumber,
                receptionSeal = dteInfo.ReceptionSeal,
                transmissionDate = dteInfo.TransmissionDate,
                billingModel = dteInfo.BillingModel,
                transmissionType = dteInfo.TransmissionType,
                issuerName = dteInfo.IssuerName,
                issuerActivity = dteInfo.IssuerActivity,
                issuerAddress = dteInfo.IssuerAddress,
                issuerPhones = dteInfo.IssuerPhones,
                issuerNit = dteInfo.IssuerNit,
                issuerNrc = dteInfo.IssuerNrc
            },
            taxSummary = dteInfo?.TaxSummary is null ? null : new
            {
                affectedSum = dteInfo.TaxSummary.AffectedSum,
                iva13 = dteInfo.TaxSummary.Iva13,
                ivaRetained = dteInfo.TaxSummary.IvaRetained,
                ivaPerceived = dteInfo.TaxSummary.IvaPerceived,
                exemptSales = dteInfo.TaxSummary.ExemptSales,
                nonSubjectSales = dteInfo.TaxSummary.NonSubjectSales,
                discount = dteInfo.TaxSummary.Discount,
                totalInWords = dteInfo.TaxSummary.TotalInWords
            }
        };
        return Ok(new { success = true, message = "Factura obtenida.", data });
    }

    [HttpGet("{id}/pdf")]
    public async Task<IActionResult> DescargarPdf(string id, CancellationToken cancellationToken)
    {
        Factura? factura = Guid.TryParse(id, out var guid) ? await facturaRepository.ObtenerPorIdAsync(guid, cancellationToken) : await facturaRepository.ObtenerPorNumeroAsync(id, cancellationToken);
        if (factura is null || !await CanAccessCustomer(factura.CodCliente, cancellationToken)) return NotFound(new { success = false, message = "Factura no encontrada." });
        var cliente = await clienteRepository.ObtenerPorCodigoAsync(factura.CodCliente, cancellationToken);
        var enriched = await facturaRepository.ObtenerDetalleEnriquecidoAsync(factura, cancellationToken);
        var items = enriched is not null && enriched.Items.Count > 0
            ? enriched.Items
            : await facturaRepository.ObtenerItemsPorFacturaAsync(factura.NumFactura, cancellationToken);

        var customerName = !string.IsNullOrWhiteSpace(cliente?.NomCliente)
            ? cliente.NomCliente
            : (await clienteRepository.ObtenerResumenFinancieroAsync(factura.CodCliente, cancellationToken))?.NomCliente ?? factura.CodCliente;
        var sym = factura.CodCliente.StartsWith("GT", StringComparison.OrdinalIgnoreCase) ? "Q" : "$";
        var dateValue = !string.IsNullOrWhiteSpace(enriched?.FechaContable)
            ? enriched.FechaContable
            : factura.FechaEmision.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var totalValue = enriched is not null && enriched.TotalOriginal > factura.TotalFactura
            ? enriched.TotalOriginal
            : factura.TotalFactura;

        var lines = new List<string>
        {
            $"Documento: {factura.NumFactura}   Estado: {MapStatus(factura).ToUpperInvariant()}" + (enriched?.DiasVencido > 0 ? $" ({enriched.DiasVencido} dias vencido)" : string.Empty),
            $"Cliente:   {customerName} ({factura.CodCliente})",
            $"Fecha:     {dateValue}   Vencimiento: {factura.FechaVencimiento:yyyy-MM-dd}",
            $"Pedido:    {(string.IsNullOrWhiteSpace(enriched?.NumPedido) ? "-" : enriched.NumPedido)}" + (string.IsNullOrWhiteSpace(enriched?.Bodega) ? string.Empty : $"   Bodega: {enriched.Bodega}"),
            $"Credito:   {(string.IsNullOrWhiteSpace(enriched?.TerminoCredito) ? (cliente?.TPago ?? "-") : enriched.TerminoCredito)}" + (enriched?.PromedioDiasPago > 0 ? $"   Prom. pago: {enriched.PromedioDiasPago} dias" : string.Empty),
            $"Direccion: {(string.IsNullOrWhiteSpace(enriched?.DireccionEntrega) ? (cliente?.Ciudad ?? "No registrada") : enriched.DireccionEntrega)}",
            $"Total:     {sym}{totalValue:0.00}   Saldo Pendiente GP: {sym}{factura.Saldo:0.00}",
            string.Empty,
            "DETALLE DE PRODUCTOS:",
            new string('-', 80)
        };

        if (items.Count > 0)
        {
            foreach (var itm in items)
            {
                var nom = itm.NomProducto.Length > 44 ? itm.NomProducto[..41] + "..." : itm.NomProducto;
                lines.Add($"{itm.Cantidad,6:0.##} x {nom,-44} {sym}{itm.PrecioUnitario,8:0.00} = {sym}{itm.PrecioTotal,9:0.00}");
            }
        }
        else
        {
            lines.Add("Sin detalle de lineas disponible para este documento.");
        }

        if (enriched is not null && enriched.Pagos.Count > 0)
        {
            lines.Add(string.Empty);
            lines.Add("ABONOS Y TRANSACCIONES REGISTRADAS EN MOVIL:");
            lines.Add(new string('-', 80));
            foreach (var p in enriched.Pagos)
            {
                var bancoTxt = string.IsNullOrWhiteSpace(p.Banco) ? string.Empty : $" ({p.Banco})";
                lines.Add($"{p.Fecha} | {p.Correlativo,-10} | {p.TipoPago}{bancoTxt} | Abono: {sym}{p.MontoAbono:0.00} | Saldo: {sym}{p.SaldoPosterior:0.00} [{p.Estado}]");
            }
        }
        else if (enriched is not null && enriched.UltimoPago > 0m)
        {
            lines.Add(string.Empty);
            lines.Add($"ULTIMO PAGO DEL CLIENTE EN GP: {sym}{enriched.UltimoPago:0.00} ({enriched.FechaUltimoPago})");
        }

        var pdfBytes = InstantPdfBuilder.BuildReportPdf(
            $"SAGRISA - REPORTE DE FACTURA {factura.NumFactura}",
            "Documento informativo generado al instante sin modificar base de datos",
            lines);
        return File(pdfBytes, "application/pdf", $"SAGRISA_Factura_{factura.NumFactura}.pdf");
    }

    private Task<HashSet<string>?> GetAllowedCustomerCodes(CancellationToken cancellationToken) =>
        GetScopedCustomerCodesAsync(clienteRepository, usuarioRepository, cancellationToken);

    private async Task<bool> CanAccessCustomer(string code, CancellationToken cancellationToken)
    {
        var allowed = await GetAllowedCustomerCodes(cancellationToken);
        return allowed is null || allowed.Contains(code);
    }
    private static object MapSummary(Factura factura) => new { 
        id = factura.Id, 
        number = factura.NumFactura, 
        date = factura.FechaEmision.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), 
        dueDate = factura.FechaVencimiento.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        total = factura.TotalFactura, 
        balance = factura.Saldo, 
        status = MapStatus(factura),
        codCliente = factura.CodCliente
    };
    private static string MapStatus(Factura factura) => factura.Saldo <= 0 || factura.Status == InvoiceStatus.Paid ? "paid" : factura.FechaVencimiento.Date < DateTime.UtcNow.Date ? "overdue" : "pending";
}
