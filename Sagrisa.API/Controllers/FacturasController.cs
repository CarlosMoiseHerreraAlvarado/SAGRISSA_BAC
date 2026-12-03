using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Sagrisa.Application.Interfaces.Repositories;
using Sagrisa.Domain.Entities;
using Sagrisa.Domain.Enums;
using System.Globalization;
using System.Text;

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
        object[] items;
        if (pedido is not null && pedido.Detalles.Any())
        {
            items = pedido.Detalles.Select(x => (object)new { name = x.NomProducto, quantity = x.Cantidad, price = x.PrecioUnitario }).ToArray();
        }
        else
        {
            var erpItems = await facturaRepository.ObtenerItemsPorFacturaAsync(factura.NumFactura, cancellationToken);
            items = erpItems.Select(x => (object)new { name = x.NomProducto, quantity = x.Cantidad, price = x.PrecioUnitario }).ToArray();
        }
        var data = new { id = factura.Id, number = factura.NumFactura, date = factura.FechaEmision.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), total = factura.TotalFactura, balance = factura.Saldo, status = MapStatus(factura), orderNumber = pedido?.NumPedido ?? string.Empty, dueDate = factura.FechaVencimiento.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), customer = new { name = cliente?.NomCliente ?? factura.CodCliente, id = factura.CodCliente }, items, delivery = new { address = pedido?.DireccionEntrega ?? string.Empty, notes = pedido?.Observacion ?? string.Empty } };
        return Ok(new { success = true, message = "Factura obtenida.", data });
    }

    [HttpGet("{id}/pdf")]
    public async Task<IActionResult> DescargarPdf(string id, CancellationToken cancellationToken)
    {
        Factura? factura = Guid.TryParse(id, out var guid) ? await facturaRepository.ObtenerPorIdAsync(guid, cancellationToken) : await facturaRepository.ObtenerPorNumeroAsync(id, cancellationToken);
        if (factura is null || !await CanAccessCustomer(factura.CodCliente, cancellationToken)) return NotFound(new { success = false, message = "Factura no encontrada." });
        var cliente = await clienteRepository.ObtenerPorCodigoAsync(factura.CodCliente, cancellationToken);
        var erpItems = await facturaRepository.ObtenerItemsPorFacturaAsync(factura.NumFactura, cancellationToken);
        var sb = new StringBuilder();
        sb.AppendLine($"SAGRISA - FACTURA {factura.NumFactura}");
        sb.AppendLine($"Cliente: {cliente?.NomCliente ?? factura.CodCliente} ({factura.CodCliente})");
        sb.AppendLine($"Emision: {factura.FechaEmision:yyyy-MM-dd} | Vencimiento: {factura.FechaVencimiento:yyyy-MM-dd}");
        sb.AppendLine($"Total: ${factura.TotalFactura:0.00} | Saldo: ${factura.Saldo:0.00}");
        sb.AppendLine("----------------------------------------");
        if (erpItems.Any())
        {
            sb.AppendLine("DETALLE DE PRODUCTOS:");
            foreach (var itm in erpItems)
            {
                sb.AppendLine($"- {itm.Cantidad:0.##}x {itm.NomProducto} @ ${itm.PrecioUnitario:0.00} = ${itm.PrecioTotal:0.00}");
            }
        }
        return File(BuildPdf(sb.ToString()), "application/pdf", $"SAGRISA_factura_{factura.NumFactura}.pdf");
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

    private static byte[] BuildPdf(string text)
    {
        var escaped = text.Replace("\\", "\\\\").Replace("(", "\\(").Replace(")", "\\)").Replace("\n", ") Tj T* (");
        var objects = new[] { "<< /Type /Catalog /Pages 2 0 R >>", "<< /Type /Pages /Kids [3 0 R] /Count 1 >>", "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 4 0 R >> >> /Contents 5 0 R >>", "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>", $"<< /Length {escaped.Length + 45} >>\nstream\nBT /F1 11 Tf 50 740 Td 14 TL ({escaped}) Tj ET\nendstream" };
        using var stream = new MemoryStream(); using var writer = new StreamWriter(stream, Encoding.ASCII, 1024, true); writer.Write("%PDF-1.4\n"); writer.Flush(); var offsets = new List<long> { 0 };
        foreach (var (value, index) in objects.Select((value, index) => (value, index))) { offsets.Add(stream.Position); writer.Write($"{index + 1} 0 obj\n{value}\nendobj\n"); writer.Flush(); }
        var xref = stream.Position; writer.Write($"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n"); foreach (var offset in offsets.Skip(1)) writer.Write($"{offset:0000000000} 00000 n \n"); writer.Write($"trailer\n<< /Size {objects.Length + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF"); writer.Flush(); return stream.ToArray();
    }
}
