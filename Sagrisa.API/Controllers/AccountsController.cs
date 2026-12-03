using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Sagrisa.Application.Interfaces.Repositories;
using Sagrisa.Domain.Enums;
using System.Globalization;
using System.Text;

namespace Sagrisa.API.Controllers;

[Authorize(Roles = "Cliente,cliente,Vendedor,vendedor,Supervisor,supervisor,Gerente,gerente,Director,director,Admin,admin")]
[Route("api/accounts/me")]
public sealed class AccountsController(
    IFacturaRepository facturaRepository,
    IPedidoRepository pedidoRepository,
    IClienteRepository clienteRepository,
    ICobroRepository cobroRepository,
    IUsuarioRepository usuarioRepository) : SagrisaBaseController
{
    [HttpGet]
    public async Task<IActionResult> ObtenerResumen([FromQuery] string? codCliente = null, CancellationToken cancellationToken = default)
    {
        var scope = await ResolveAccountScope(codCliente, cancellationToken);
        if (!scope.Allowed) return Forbid();
        var data = await BuildSummary(scope.CustomerCodes, scope.SingleCustomerCode, cancellationToken);
        return Ok(new { success = true, message = "Estado de cuenta obtenido.", data });
    }

    [HttpGet("summary")]
    public Task<IActionResult> Resumen([FromQuery] string? codCliente = null, CancellationToken cancellationToken = default) => ObtenerResumen(codCliente, cancellationToken);

    [HttpGet("overdue-invoices")]
    public async Task<IActionResult> ObtenerVencidas([FromQuery] string? codCliente = null, CancellationToken cancellationToken = default)
    {
        var scope = await ResolveAccountScope(codCliente, cancellationToken);
        if (!scope.Allowed) return Forbid();
        IReadOnlyCollection<Sagrisa.Domain.Entities.Factura> facturas;
        if (!string.IsNullOrWhiteSpace(scope.SingleCustomerCode))
        {
            facturas = (await facturaRepository.ObtenerPaginadoAsync(1, 500, scope.SingleCustomerCode, cancellationToken)).Items;
        }
        else if (scope.CustomerCodes is not null)
        {
            facturas = scope.CustomerCodes.Count == 0
                ? []
                : (await facturaRepository.ObtenerPorClientesAsync(scope.CustomerCodes, 1, 500, cancellationToken))?.Items ?? [];
        }
        else
        {
            facturas = (await facturaRepository.ObtenerPaginadoAsync(1, 500, null, cancellationToken))?.Items ?? [];
        }
        var today = DateTime.UtcNow.Date;
        var data = facturas.Where(x => x.Saldo > 0 && x.FechaVencimiento.Date < today).Select(x => { var days = (today - x.FechaVencimiento.Date).Days; return new { id = x.Id, number = x.NumFactura, customerName = x.CodCliente, amount = x.Saldo, daysOverdue = days, status = days > 60 ? "critical" : "warning" }; }).ToList();
        return Ok(new { success = true, message = "Facturas vencidas obtenidas.", data });
    }

    [HttpPost("statement/email")]
    public IActionResult EnviarPorEmail([FromBody] SendStatementRequest request)
        => StatusCode(StatusCodes.Status501NotImplemented, new
        {
            success = false,
            message = "El envío de estados de cuenta por correo todavía no está configurado."
        });

    [HttpGet("statement/pdf")]
    public async Task<IActionResult> DescargarEstadoCuenta([FromQuery] string? codCliente = null, CancellationToken cancellationToken = default)
    {
        var scope = await ResolveAccountScope(codCliente, cancellationToken);
        if (!scope.Allowed) return Forbid();
        var data = await BuildSummary(scope.CustomerCodes, scope.SingleCustomerCode, cancellationToken);
        var label = scope.SingleCustomerCode ?? (string.Equals(CurrentUserRole, "Vendedor", StringComparison.OrdinalIgnoreCase) ? $"Cartera Vendedor {CurrentUserCodVendedor}" : "Cartera Consolidada");
        var content = $"SAGRISA - ESTADO DE CUENTA\nCliente: {label}\nTotal adeudado: {data.TotalDebt:0.00}\nFacturas pendientes: {data.PendingInvoices}";
        return File(BuildPdf(content), "application/pdf", "SAGRISA_estado_de_cuenta.pdf");
    }

    private async Task<(bool Allowed, HashSet<string>? CustomerCodes, string? SingleCustomerCode)> ResolveAccountScope(string? requested, CancellationToken cancellationToken)
    {
        var customers = (await clienteRepository.ObtenerTodosAsync(cancellationToken)) ?? [];
        if (string.Equals(CurrentUserRole, "Cliente", StringComparison.OrdinalIgnoreCase))
        {
            var own = customers.FirstOrDefault(x => string.Equals(x.Dui, CurrentUserDui, StringComparison.OrdinalIgnoreCase) || (CurrentUserId.HasValue && x.ProfileId == CurrentUserId));
            return own is null ? (false, null, null) : (true, [own.CodCliente], own.CodCliente);
        }
        if (!string.IsNullOrWhiteSpace(requested))
        {
            var trimmed = requested.Trim();
            if (IsGlobalPrivileged()) return (true, [trimmed], trimmed);
            var allowed = await AllowedCustomerCodes(customers, cancellationToken);
            return allowed.Contains(trimmed) ? (true, [trimmed], trimmed) : (false, null, null);
        }
        if (IsGlobalPrivileged()) return (true, null, null);
        var scoped = await AllowedCustomerCodes(customers, cancellationToken);
        return (true, scoped, null);
    }

    private async Task<HashSet<string>> AllowedCustomerCodes(IReadOnlyCollection<Sagrisa.Domain.Entities.Cliente> customers, CancellationToken cancellationToken)
    {
        var sellers = await GetScopedSellerCodesAsync(usuarioRepository, cancellationToken);
        return customers.Where(x => x.Vendedor is not null && sellers.Contains(x.Vendedor)).Select(x => x.CodCliente).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private async Task<AccountSummary> BuildSummary(HashSet<string>? customerCodes, string? singleCustomerCode, CancellationToken cancellationToken)
    {
        IReadOnlyCollection<Sagrisa.Domain.Entities.Factura> facturas;
        IReadOnlyCollection<Sagrisa.Domain.Entities.Pedido> pedidos;
        IReadOnlyCollection<Sagrisa.Domain.Entities.Cobro> pagos;
        decimal creditLine;

        if (!string.IsNullOrWhiteSpace(singleCustomerCode))
        {
            facturas = (await facturaRepository.ObtenerPaginadoAsync(1, 500, singleCustomerCode, cancellationToken)).Items;
            pedidos = (await pedidoRepository.ObtenerPaginadoAsync(1, 500, null, singleCustomerCode, cancellationToken)).Items;
            var cliente = await clienteRepository.ObtenerPorCodigoAsync(singleCustomerCode, cancellationToken);
            creditLine = cliente?.MontoCredito ?? 0;
            pagos = (await cobroRepository.ObtenerPaginadoAsync(1, 500, singleCustomerCode, null, cancellationToken)).Items.Where(x => x.Status == PaymentStatus.Applied).OrderByDescending(x => x.CreatedAt).ToList();
        }
        else if (customerCodes is not null)
        {
            if (customerCodes.Count == 0)
            {
                facturas = [];
                pedidos = [];
                creditLine = 0;
                pagos = [];
            }
            else
            {
                facturas = (await facturaRepository.ObtenerPorClientesAsync(customerCodes, 1, 500, cancellationToken))?.Items ?? [];
                pedidos = ((await pedidoRepository.ObtenerTodosAsync(cancellationToken)) ?? []).Where(x => customerCodes.Contains(x.CodCliente)).ToList();
                creditLine = ((await clienteRepository.ObtenerTodosAsync(cancellationToken)) ?? []).Where(x => customerCodes.Contains(x.CodCliente)).Sum(x => x.MontoCredito);
                pagos = ((await cobroRepository.ObtenerTodosAsync(cancellationToken)) ?? []).Where(x => customerCodes.Contains(x.CodCliente) && x.Status == PaymentStatus.Applied).OrderByDescending(x => x.CreatedAt).ToList();
            }
        }
        else
        {
            facturas = (await facturaRepository.ObtenerPaginadoAsync(1, 500, null, cancellationToken)).Items;
            pedidos = (await pedidoRepository.ObtenerPaginadoAsync(1, 500, null, null, cancellationToken)).Items;
            creditLine = 0;
            pagos = (await cobroRepository.ObtenerPaginadoAsync(1, 500, null, null, cancellationToken)).Items.Where(x => x.Status == PaymentStatus.Applied).OrderByDescending(x => x.CreatedAt).ToList();
        }

        var today = DateTime.UtcNow.Date;
        var overdue = facturas.Where(x => x.Saldo > 0 && x.FechaVencimiento.Date < today).ToList();
        var aging = new[] { new AgingItem("Actual", facturas.Where(x => x.Saldo > 0 && x.FechaVencimiento.Date >= today).Sum(x => x.Saldo)), new AgingItem("1-30 días", overdue.Where(x => (today - x.FechaVencimiento.Date).Days <= 30).Sum(x => x.Saldo)), new AgingItem("31-60 días", overdue.Where(x => { var d = (today - x.FechaVencimiento.Date).Days; return d > 30 && d <= 60; }).Sum(x => x.Saldo)), new AgingItem("+60 días", overdue.Where(x => (today - x.FechaVencimiento.Date).Days > 60).Sum(x => x.Saldo)) };
        var totalDebt = facturas.Sum(x => Math.Max(0, x.Saldo));
        return new AccountSummary(totalDebt, Math.Max(0, creditLine - totalDebt), facturas.Count(x => x.Saldo > 0), pedidos.Count(x => !string.Equals(x.Estatus, "Entregado", StringComparison.OrdinalIgnoreCase)), 0, 0, pagos.FirstOrDefault()?.Monto ?? 0, pagos.FirstOrDefault()?.CreatedAt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? string.Empty, creditLine, aging);
    }

    private static byte[] BuildPdf(string text)
    {
        var escaped = text.Replace("\\", "\\\\").Replace("(", "\\(").Replace(")", "\\)").Replace("\n", ") Tj T* (");
        var objects = new[] { "<< /Type /Catalog /Pages 2 0 R >>", "<< /Type /Pages /Kids [3 0 R] /Count 1 >>", "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 4 0 R >> >> /Contents 5 0 R >>", "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>", $"<< /Length {escaped.Length + 45} >>\nstream\nBT /F1 11 Tf 50 740 Td 14 TL ({escaped}) Tj ET\nendstream" };
        using var stream = new MemoryStream(); using var writer = new StreamWriter(stream, Encoding.ASCII, 1024, true); writer.Write("%PDF-1.4\n"); writer.Flush(); var offsets = new List<long> { 0 };
        foreach (var (value, index) in objects.Select((value, index) => (value, index))) { offsets.Add(stream.Position); writer.Write($"{index + 1} 0 obj\n{value}\nendobj\n"); writer.Flush(); }
        var xref = stream.Position; writer.Write($"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n"); foreach (var offset in offsets.Skip(1)) writer.Write($"{offset:0000000000} 00000 n \n"); writer.Write($"trailer\n<< /Size {objects.Length + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF"); writer.Flush(); return stream.ToArray();
    }
    private sealed record AgingItem(string Range, decimal Amount);
    private sealed record AccountSummary(decimal TotalDebt, decimal AvailableCredit, int PendingInvoices, int OpenOrders, int DaysToPay, int CreditTerm, decimal LastPayment, string LastPaymentDate, decimal CreditLine, AgingItem[] Aging);
}

public sealed class SendStatementRequest { public string? Email { get; set; } }
