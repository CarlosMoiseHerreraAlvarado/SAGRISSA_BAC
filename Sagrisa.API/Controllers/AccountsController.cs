using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Sagrisa.API.Helpers;
using Sagrisa.Application.Interfaces.Repositories;
using Sagrisa.Domain.Enums;
using System.Globalization;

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
        var sym = (scope.SingleCustomerCode ?? string.Empty).StartsWith("GT", StringComparison.OrdinalIgnoreCase) ? "Q" : "$";
        var lines = new List<string>
        {
            $"Cuenta:            {label}",
            $"Total adeudado:    {sym}{data.TotalDebt:0.00}",
            $"Linea de credito:  {sym}{data.CreditLine:0.00}   Disponible: {sym}{data.AvailableCredit:0.00}",
            $"Plazo credito:     {(data.CreditTerm > 0 ? $"{data.CreditTerm} dias" : "-")}   Prom. dias pago: {data.DaysToPay} dias",
            $"Ultimo pago:       {sym}{data.LastPayment:0.00}" + (string.IsNullOrWhiteSpace(data.LastPaymentDate) ? string.Empty : $" ({data.LastPaymentDate})"),
            $"Facturas abiertas: {data.PendingInvoices}   Pedidos abiertos: {data.OpenOrders}",
            string.Empty,
            "ANTIGUEDAD DE SALDOS:",
            new string('-', 80)
        };
        foreach (var ag in data.Aging)
            lines.Add($"  {ag.Range,-18}: {sym}{ag.Amount:0.00}");

        if (!string.IsNullOrWhiteSpace(scope.SingleCustomerCode))
        {
            var facturas = (await facturaRepository.ObtenerPaginadoAsync(1, 50, scope.SingleCustomerCode, cancellationToken)).Items
                .Where(x => x.Saldo > 0)
                .OrderBy(x => x.FechaVencimiento)
                .ToList();
            if (facturas.Count > 0)
            {
                lines.Add(string.Empty);
                lines.Add("FACTURAS CON SALDO PENDIENTE:");
                lines.Add(new string('-', 80));
                foreach (var f in facturas)
                    lines.Add($"  {f.NumFactura,-16} Vence: {f.FechaVencimiento:yyyy-MM-dd}   Saldo: {sym}{f.Saldo,10:0.00}");
            }
        }

        var pdfBytes = InstantPdfBuilder.BuildReportPdf(
            "SAGRISA - ESTADO DE CUENTA",
            "Reporte informativo generado al instante sin modificar base de datos",
            lines);
        return File(pdfBytes, "application/pdf", "SAGRISA_estado_de_cuenta.pdf");
    }

    private async Task<(bool Allowed, HashSet<string>? CustomerCodes, string? SingleCustomerCode)> ResolveAccountScope(string? requested, CancellationToken cancellationToken)
    {
        var customers = (await clienteRepository.ObtenerTodosAsync(cancellationToken)) ?? [];
        if (string.Equals(CurrentUserRole, "Cliente", StringComparison.OrdinalIgnoreCase))
        {
            var own = customers.FirstOrDefault(x => string.Equals(x.Dui, CurrentUserDui, StringComparison.OrdinalIgnoreCase) || (CurrentUserId.HasValue && x.ProfileId == CurrentUserId));
            if (own is not null)
                return (true, [own.CodCliente], own.CodCliente);

            if (!string.IsNullOrWhiteSpace(CurrentUserDui))
                return (true, [CurrentUserDui.Trim()], CurrentUserDui.Trim());

            return (false, null, null);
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
            var fin = await clienteRepository.ObtenerResumenFinancieroAsync(singleCustomerCode, cancellationToken);
            creditLine = cliente?.MontoCredito ?? 0;
            pagos = (await cobroRepository.ObtenerPaginadoAsync(1, 500, singleCustomerCode, null, cancellationToken)).Items.Where(x => x.Status == PaymentStatus.Applied).OrderByDescending(x => x.CreatedAt).ToList();

            var todaySingle = DateTime.UtcNow.Date;
            var overdueSingle = facturas.Where(x => x.Saldo > 0 && x.FechaVencimiento.Date < todaySingle).ToList();
            var agingSingle = fin is not null && (fin.TotalDeuda > 0 || fin.De0a30Dias + fin.De31a60Dias + fin.De61a90Dias + fin.De91a120Dias + fin.MasDe120Dias > 0)
                ? new[]
                {
                    new AgingItem("Actual (0-30 d)", fin.De0a30Dias),
                    new AgingItem("31-60 días", fin.De31a60Dias),
                    new AgingItem("61-90 días", fin.De61a90Dias),
                    new AgingItem("91-120 días", fin.De91a120Dias),
                    new AgingItem("+120 días", fin.MasDe120Dias)
                }
                : new[]
                {
                    new AgingItem("Actual", facturas.Where(x => x.Saldo > 0 && x.FechaVencimiento.Date >= todaySingle).Sum(x => x.Saldo)),
                    new AgingItem("1-30 días", overdueSingle.Where(x => (todaySingle - x.FechaVencimiento.Date).Days <= 30).Sum(x => x.Saldo)),
                    new AgingItem("31-60 días", overdueSingle.Where(x => { var d = (todaySingle - x.FechaVencimiento.Date).Days; return d > 30 && d <= 60; }).Sum(x => x.Saldo)),
                    new AgingItem("+60 días", overdueSingle.Where(x => (todaySingle - x.FechaVencimiento.Date).Days > 60).Sum(x => x.Saldo))
                };

            var totalDebtSingle = fin is not null && fin.TotalDeuda > 0 ? fin.TotalDeuda : facturas.Sum(x => Math.Max(0, x.Saldo));
            var lastPaySingle = fin is not null && fin.UltimoPago > 0 ? fin.UltimoPago : pagos.FirstOrDefault()?.Monto ?? 0;
            var lastPayDateSingle = fin is not null && !string.IsNullOrWhiteSpace(fin.FechaUltimoPago)
                ? fin.FechaUltimoPago
                : pagos.FirstOrDefault()?.CreatedAt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? string.Empty;
            var daysToPaySingle = fin?.PromedioDiasPago ?? 0;
            var creditTermSingle = fin?.DiasCredito ?? 0;

            return new AccountSummary(
                totalDebtSingle,
                Math.Max(0, creditLine - totalDebtSingle),
                facturas.Count(x => x.Saldo > 0),
                pedidos.Count(x => !string.Equals(x.Estatus, "Entregado", StringComparison.OrdinalIgnoreCase)),
                daysToPaySingle,
                creditTermSingle,
                lastPaySingle,
                lastPayDateSingle,
                creditLine,
                agingSingle);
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

    private sealed record AgingItem(string Range, decimal Amount);
    private sealed record AccountSummary(decimal TotalDebt, decimal AvailableCredit, int PendingInvoices, int OpenOrders, int DaysToPay, int CreditTerm, decimal LastPayment, string LastPaymentDate, decimal CreditLine, AgingItem[] Aging);
}

public sealed class SendStatementRequest { public string? Email { get; set; } }
