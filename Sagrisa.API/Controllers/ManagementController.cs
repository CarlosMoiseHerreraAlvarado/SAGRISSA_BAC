using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Sagrisa.Application.Common;
using Sagrisa.Application.Interfaces.Repositories;
using Sagrisa.Domain.Enums;
using System.Globalization;
using System.Text;

namespace Sagrisa.API.Controllers;

[Authorize(Roles = "Admin,Director,Gerente,Supervisor,Vendedor")]
[Route("api")]
public sealed class ManagementController(
    IPedidoRepository pedidoRepository,
    IUsuarioRepository usuarioRepository,
    IClienteRepository clienteRepository,
    IFacturaRepository facturaRepository,
    ICobroRepository cobroRepository,
    IAprobacionRepository aprobacionRepository,
    IAuditEventRepository auditEventRepository,
    IMetaRepository metaRepository) : SagrisaBaseController
{
    [Authorize(Roles = "Admin,Director,Gerente,Supervisor")]
    [HttpGet("analytics")]
    public async Task<IActionResult> Analytics([FromQuery] string? area = null, CancellationToken cancellationToken = default)
    {
        string? effectiveArea = DivisionScopeHelper.IsDivisionManager(CurrentUserRole)
            ? CurrentUserDivision
            : area;

        var allowedCustomers = await GetScopedCustomerCodes(cancellationToken);
        var orders = (await GetScopedOrders(cancellationToken, effectiveArea))
            .Where(x => x.FechaPedido >= new DateTime(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1).AddMonths(-5))
            .Where(IsSaleOrder)
            .ToList();

        var sixMonthsAgo = new DateTime(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1).AddMonths(-5);
        var areaCustomerCodes = !string.IsNullOrWhiteSpace(effectiveArea)
            ? orders.Select(x => x.CodCliente).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;

        var allInvoices = (await facturaRepository.ObtenerTodosAsync(cancellationToken)) ?? [];
        var invoices = allInvoices
            .Where(x => (allowedCustomers is null || allowedCustomers.Contains(x.CodCliente)) &&
                        (areaCustomerCodes is null || areaCustomerCodes.Contains(x.CodCliente)) &&
                        x.FechaEmision >= sixMonthsAgo)
            .ToList();

        var allPayments = (await cobroRepository.ObtenerTodosAsync(cancellationToken)) ?? [];
        var payments = allPayments
            .Where(x => (allowedCustomers is null || allowedCustomers.Contains(x.CodCliente)) &&
                        (areaCustomerCodes is null || areaCustomerCodes.Contains(x.CodCliente)) &&
                        x.Status == PaymentStatus.Applied && x.CreatedAt >= sixMonthsAgo)
            .ToList();

        var regionalSales = orders
            .GroupBy(x => string.IsNullOrWhiteSpace(x.Pais) ? "Sin región" : x.Pais)
            .Select(x => new { region = x.Key, amount = x.Sum(y => y.TotalPedido), orders = x.Count() })
            .OrderByDescending(x => x.amount)
            .ToList();

        var sixMonthTrend = Enumerable.Range(0, 6).Select(offset =>
        {
            var period = sixMonthsAgo.AddMonths(offset);
            var monthOrders = orders.Where(x => x.FechaPedido.Year == period.Year && x.FechaPedido.Month == period.Month).ToList();
            var monthInvoices = invoices.Where(x => x.FechaEmision.Year == period.Year && x.FechaEmision.Month == period.Month);
            var monthPayments = payments.Where(x => x.CreatedAt.Year == period.Year && x.CreatedAt.Month == period.Month);
            return new
            {
                period = period.ToString("yyyy-MM", CultureInfo.InvariantCulture),
                value = monthOrders.Sum(x => x.TotalPedido),
                orders = monthOrders.Count,
                invoiced = monthInvoices.Sum(x => x.TotalFactura),
                collected = monthPayments.Sum(x => x.Monto)
            };
        }).ToList();

        var productMixSource = orders.SelectMany(x => x.Detalles ?? [])
            .GroupBy(x => x.CodProducto)
            .Select(x => new { category = x.Key, quantity = x.Sum(y => y.Cantidad) })
            .OrderByDescending(x => x.quantity)
            .Take(10)
            .ToList();
        var lineTotal = productMixSource.Sum(x => x.quantity);
        var productMix = productMixSource
            .Select(x => new { x.category, x.quantity, percentage = lineTotal == 0 ? 0 : Math.Round(x.quantity / lineTotal * 100, 2) })
            .ToList();

        var allScopedUsers = await GetScopedUsers(cancellationToken, effectiveArea);
        var distinctAreas = allScopedUsers
            .Where(u => !string.IsNullOrWhiteSpace(u.Division))
            .Select(u => u.Division!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var scopedSellerCodes = allScopedUsers
            .Where(u => !string.IsNullOrWhiteSpace(u.CodVendedor))
            .Select(u => u.CodVendedor!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var nowUtc = DateTime.UtcNow;
        var rendimientoAnual = (await metaRepository.ObtenerRendimientoRealAsync(
            nowUtc.Year,
            1,
            12,
            IsGlobalPrivileged() && string.IsNullOrWhiteSpace(effectiveArea) ? null : (scopedSellerCodes.Count > 0 ? scopedSellerCodes : ["__NONE__"]),
            cancellationToken)) ?? RendimientoRealResultado.Empty;

        var scopedRealVentas = rendimientoAnual.VentasPorDivisionMes
            .Where(v => string.IsNullOrWhiteSpace(effectiveArea) ||
                        MatchAreaOrDivision(v.DivisionCodigo, effectiveArea) ||
                        MatchAreaOrDivision(GetDivisionDisplayName(v.DivisionCodigo), effectiveArea))
            .ToList();

        static bool IsGtPayment(Sagrisa.Domain.Entities.Cobro p) =>
            string.Equals(p.Pais, "GT", StringComparison.OrdinalIgnoreCase) ||
            (string.IsNullOrWhiteSpace(p.Pais) && p.CodCliente.StartsWith("GT", StringComparison.OrdinalIgnoreCase));

        var svPaymentsList = payments.Where(p => !IsGtPayment(p)).ToList();
        var gtPaymentsList = payments.Where(IsGtPayment).ToList();
        var svPaymentsAmount = Math.Round(svPaymentsList.Sum(p => p.Monto), 2);
        var gtPaymentsAmount = Math.Round(gtPaymentsList.Sum(p => p.Monto), 2);
        var svPaymentsCount = svPaymentsList.Count;
        var gtPaymentsCount = gtPaymentsList.Count;

        if (svPaymentsAmount == 0 && gtPaymentsAmount == 0 && rendimientoAnual.CobrosPorMes.Count > 0)
        {
            svPaymentsAmount = Math.Round(rendimientoAnual.CobrosPorMes.Where(c => !string.Equals(c.Pais, "GT", StringComparison.OrdinalIgnoreCase)).Sum(c => c.Cobros), 2);
            gtPaymentsAmount = Math.Round(rendimientoAnual.CobrosPorMes.Where(c => string.Equals(c.Pais, "GT", StringComparison.OrdinalIgnoreCase)).Sum(c => c.Cobros), 2);
        }

        var totalCollectedAmount = Math.Round(svPaymentsAmount + gtPaymentsAmount, 2);
        var regionalCollections = new List<object>
        {
            new
            {
                country = "El Salvador (SV)",
                currency = "USD",
                totalAmount = svPaymentsAmount,
                percentage = totalCollectedAmount > 0 ? (int)Math.Round((svPaymentsAmount / totalCollectedAmount) * 100) : 0,
                count = svPaymentsCount
            },
            new
            {
                country = "Guatemala (GT)",
                currency = "GTQ",
                totalAmount = gtPaymentsAmount,
                percentage = totalCollectedAmount > 0 ? (int)Math.Round((gtPaymentsAmount / totalCollectedAmount) * 100) : 0,
                count = gtPaymentsCount
            }
        };

        // Top Clientes reales dentro del alcance actual
        var allCustomers = (await clienteRepository.ObtenerTodosAsync(cancellationToken)) ?? [];
        var customerByCode = allCustomers
            .Where(c => !string.IsNullOrWhiteSpace(c.CodCliente))
            .GroupBy(c => c.CodCliente.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var volumeByClient = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        foreach (var inv in invoices)
        {
            if (string.IsNullOrWhiteSpace(inv.CodCliente)) continue;
            var key = inv.CodCliente.Trim();
            volumeByClient[key] = volumeByClient.GetValueOrDefault(key) + inv.TotalFactura;
        }
        if (volumeByClient.Count == 0)
        {
            foreach (var ord in orders)
            {
                if (string.IsNullOrWhiteSpace(ord.CodCliente)) continue;
                var key = ord.CodCliente.Trim();
                volumeByClient[key] = volumeByClient.GetValueOrDefault(key) + ord.TotalPedido;
            }
        }

        var topClients = volumeByClient
            .OrderByDescending(kv => kv.Value)
            .Take(10)
            .Select(kv =>
            {
                customerByCode.TryGetValue(kv.Key, out var cli);
                var country = kv.Key.StartsWith("GT", StringComparison.OrdinalIgnoreCase) ? "GT" : "SV";
                return (object)new
                {
                    code = kv.Key,
                    name = cli?.NomCliente ?? kv.Key,
                    country,
                    clientClass = string.IsNullOrWhiteSpace(cli?.Clase) ? "General" : cli.Clase.Trim(),
                    totalAmount = Math.Round(kv.Value, 2)
                };
            })
            .ToList();

        // Participación de productos reales desde líneas de pedido del alcance
        var orderLines = orders.SelectMany(x => x.Detalles ?? []).ToList();
        var totalLineAmount = orderLines.Sum(l => l.PrecioTotal);
        var articleClasses = orderLines
            .GroupBy(l => string.IsNullOrWhiteSpace(l.NomProducto) ? l.CodProducto : l.NomProducto.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(g => new
            {
                className = g.Key,
                quantity = Math.Round(g.Sum(x => x.Cantidad), 2),
                amount = Math.Round(g.Sum(x => x.PrecioTotal), 2)
            })
            .OrderByDescending(x => x.amount)
            .Take(6)
            .Select(x => (object)new
            {
                x.className,
                percentage = totalLineAmount > 0 ? (int)Math.Round(x.amount / totalLineAmount * 100m) : 0,
                x.quantity,
                x.amount
            })
            .ToList();

        // Presupuesto real por País
        var budgetByCountry = scopedRealVentas
            .GroupBy(v => string.Equals(v.Pais, "GT", StringComparison.OrdinalIgnoreCase) ? "GT" : "SV")
            .OrderBy(g => g.Key == "SV" ? 0 : 1)
            .Select(g =>
            {
                var budget = Math.Round(g.Sum(x => x.Presupuesto), 2);
                var actual = Math.Round(g.Sum(x => x.Ventas), 2);
                var currency = g.Key == "GT" ? "GTQ" : "USD";
                return (object)new
                {
                    name = g.Key == "SV" ? "El Salvador (USD)" : "Guatemala (GTQ)",
                    currency,
                    budget,
                    actual,
                    percentage = budget > 0 ? (int)Math.Round(actual / budget * 100m) : 0
                };
            })
            .ToList();

        // Presupuesto real por Área / División
        var budgetByArea = scopedRealVentas
            .GroupBy(v => v.DivisionCodigo.ToUpperInvariant())
            .Select(g =>
            {
                var budget = Math.Round(g.Sum(x => x.Presupuesto), 2);
                var actual = Math.Round(g.Sum(x => x.Ventas), 2);
                return new
                {
                    name = $"{GetDivisionDisplayName(g.Key)} ({g.Key})",
                    budget,
                    actual,
                    percentage = budget > 0 ? (int)Math.Round(actual / budget * 100m) : 0
                };
            })
            .OrderByDescending(x => x.budget)
            .Cast<object>()
            .ToList();

        var data = new
        {
            totalRevenue = Math.Round(orders.Sum(x => x.TotalPedido), 2),
            totalOrders = orders.Count,
            totalInvoiced = Math.Round(invoices.Sum(x => x.TotalFactura), 2),
            totalCollected = totalCollectedAmount,
            outstandingBalance = Math.Round(invoices.Sum(x => x.Saldo), 2),
            areasReportadas = distinctAreas.Count,
            areaFiltro = effectiveArea,
            regionalSales,
            sixMonthTrend,
            productMix,
            regionalCollections,
            topClients,
            articleClasses,
            budgetByCountry,
            budgetByArea,
            globalInsight = orders.Count == 0 && scopedRealVentas.Count == 0
                ? "No hay ventas registradas en el alcance actual."
                : $"Se consolidaron {orders.Count} pedidos recientes y {scopedRealVentas.Count} registros de presupuesto comercial para el alcance actual."
        };
        return Ok(new { success = true, message = "Analítica obtenida.", data });
    }

    private static bool IsSaleOrder(Sagrisa.Domain.Entities.Pedido order)
    {
        if (order.Status is OrderStatus.Draft or OrderStatus.Rejected) return false;
        var status = order.Estatus ?? string.Empty;
        return !status.Contains("cancel", StringComparison.OrdinalIgnoreCase)
            && !status.Contains("rechaz", StringComparison.OrdinalIgnoreCase)
            && !status.Contains("borrador", StringComparison.OrdinalIgnoreCase);
    }

    [Authorize(Roles = "Admin,Director,Gerente,Supervisor")]
    [HttpGet("team")]
    public async Task<IActionResult> Team(
        [FromQuery] string? vendedor = null,
        [FromQuery] string? area = null,
        [FromQuery] string? periodo = null,
        [FromQuery] string? valor = null,
        [FromQuery] string? pais = null,
        CancellationToken cancellationToken = default)
    {
        var isSupervisor = string.Equals(CurrentUserRole, "Supervisor", StringComparison.OrdinalIgnoreCase);
        string? effectiveArea = DivisionScopeHelper.IsDivisionManager(CurrentUserRole) || (isSupervisor && !string.IsNullOrWhiteSpace(CurrentUserDivision))
            ? CurrentUserDivision
            : area;

        var normalizedPais = string.IsNullOrWhiteSpace(pais) ? null : pais.Trim().ToUpperInvariant();
        var users = (await GetScopedUsers(cancellationToken, effectiveArea)).ToList();
        if (!string.IsNullOrWhiteSpace(effectiveArea))
        {
            users = users.Where(u => MatchAreaOrDivision(u.Division, effectiveArea)).ToList();
        }
        if (normalizedPais is "SV" or "GT")
        {
            users = users.Where(u =>
            {
                var p = (u.Pais ?? string.Empty).Trim().ToUpperInvariant();
                var c = (u.CodVendedor ?? string.Empty).Trim().ToUpperInvariant();
                var isGt = p == "GT" || p.Contains("GUATEMALA") || c.StartsWith("GT");
                return normalizedPais == "GT" ? isGt : !isGt;
            }).ToList();
        }
        if (!string.IsNullOrWhiteSpace(vendedor))
        {
            var q = vendedor.Trim();
            users = users.Where(u =>
                (u.CodVendedor != null && u.CodVendedor.Contains(q, StringComparison.OrdinalIgnoreCase)) ||
                (u.Nombre != null && u.Nombre.Contains(q, StringComparison.OrdinalIgnoreCase))
            ).ToList();
        }

        var now = DateTime.UtcNow;
        var (periodStart, periodEnd) = ResolvePeriodBounds(periodo, valor, now);
        var sellerCodes = users
            .Where(u => !string.IsNullOrWhiteSpace(u.CodVendedor))
            .Select(u => u.CodVendedor!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var rendimiento = sellerCodes.Count > 0
            ? (await metaRepository.ObtenerRendimientoRealAsync(periodStart.Year, periodStart.Month, periodEnd.Month, sellerCodes, cancellationToken)) ?? RendimientoRealResultado.Empty
            : RendimientoRealResultado.Empty;

        var ventasBySeller = rendimiento.VentasPorDivisionMes
            .Where(v => string.IsNullOrWhiteSpace(effectiveArea) ||
                        MatchAreaOrDivision(v.DivisionCodigo, effectiveArea) ||
                        MatchAreaOrDivision(GetDivisionDisplayName(v.DivisionCodigo), effectiveArea))
            .Where(v => normalizedPais is not ("SV" or "GT") ||
                        string.Equals(v.Pais, normalizedPais, StringComparison.OrdinalIgnoreCase))
            .GroupBy(v => v.CodVendedor.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => (Ventas: Math.Round(g.Sum(x => x.Ventas), 2), Presupuesto: Math.Round(g.Sum(x => x.Presupuesto), 2)),
                StringComparer.OrdinalIgnoreCase);

        var cobrosBySeller = rendimiento.CobrosPorMes
            .Where(c => normalizedPais is not ("SV" or "GT") ||
                        string.Equals(c.Pais, normalizedPais, StringComparison.OrdinalIgnoreCase))
            .GroupBy(c => c.CodVendedor.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => Math.Round(g.Sum(x => x.Cobros), 2), StringComparer.OrdinalIgnoreCase);

        var orders = await GetScopedOrders(cancellationToken, effectiveArea);
        var data = users.Where(x => !string.IsNullOrWhiteSpace(x.CodVendedor)).Select(user =>
        {
            var code = user.CodVendedor!.Trim();
            ventasBySeller.TryGetValue(code, out var realPerf);
            cobrosBySeller.TryGetValue(code, out var realColl);

            var sellerOrderSales = Math.Round(orders
                .Where(x => string.Equals(x.CodVendedor, code, StringComparison.OrdinalIgnoreCase) &&
                            x.FechaPedido >= periodStart && x.FechaPedido <= periodEnd &&
                            IsSaleOrder(x))
                .Sum(x => x.TotalPedido), 2);

            var sales = realPerf.Ventas > 0 ? realPerf.Ventas : sellerOrderSales;
            var projection = realPerf.Presupuesto;
            var perf = projection > 0 ? Math.Round(sales / projection * 100m, 1) : 0m;

            return new
            {
                id = user.Id,
                name = user.Nombre,
                code,
                role = user.Cargo ?? user.Rol,
                status = user.IsActive ? "online" : "offline",
                lastActive = user.UpdatedAt,
                monthlySales = sales,
                projection,
                collections = realColl,
                performance = perf,
                region = user.Pais ?? string.Empty,
                division = user.Division ?? string.Empty
            };
        }).ToList();

        return Ok(new { success = true, message = "Equipo obtenido.", data });
    }

    private static (DateTime Start, DateTime End) ResolvePeriodBounds(string? periodo, string? valor, DateTime now)
    {
        var periodType = (periodo ?? "mensual").Trim().ToLowerInvariant();
        if (periodType.Contains("tri") || (valor != null && (valor.StartsWith("T", StringComparison.OrdinalIgnoreCase) || valor.Contains("Trimestre", StringComparison.OrdinalIgnoreCase))))
        {
            int quarter = (now.Month - 1) / 3 + 1;
            if (!string.IsNullOrWhiteSpace(valor))
            {
                if (valor.Contains('1')) quarter = 1;
                else if (valor.Contains('2')) quarter = 2;
                else if (valor.Contains('3')) quarter = 3;
                else if (valor.Contains('4')) quarter = 4;
            }
            var startMonth = (quarter - 1) * 3 + 1;
            var start = new DateTime(now.Year, startMonth, 1, 0, 0, 0, DateTimeKind.Utc);
            return (start, start.AddMonths(3).AddTicks(-1));
        }
        if (periodType.Contains("anu"))
        {
            return (new DateTime(now.Year, 1, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(now.Year, 12, 31, 23, 59, 59, 999, DateTimeKind.Utc));
        }

        int month = now.Month;
        if (!string.IsNullOrWhiteSpace(valor))
        {
            var v = valor.Trim().ToLowerInvariant();
            if (v.Contains("ene")) month = 1;
            else if (v.Contains("feb")) month = 2;
            else if (v.Contains("mar")) month = 3;
            else if (v.Contains("abr")) month = 4;
            else if (v.Contains("may")) month = 5;
            else if (v.Contains("jun")) month = 6;
            else if (v.Contains("jul")) month = 7;
            else if (v.Contains("ago")) month = 8;
            else if (v.Contains("sep")) month = 9;
            else if (v.Contains("oct")) month = 10;
            else if (v.Contains("nov")) month = 11;
            else if (v.Contains("dic")) month = 12;
            else if (int.TryParse(v, out var m) && m is >= 1 and <= 12) month = m;
        }
        var mStart = new DateTime(now.Year, month, 1, 0, 0, 0, DateTimeKind.Utc);
        return (mStart, mStart.AddMonths(1).AddTicks(-1));
    }

    [HttpGet("goals")]
    public async Task<IActionResult> Goals(
        [FromQuery] string? scope = null,
        [FromQuery] string? vendedor = null,
        [FromQuery] string? periodo = null,
        [FromQuery] string? valor = null,
        [FromQuery] string? area = null,
        [FromQuery] string? pais = null,
        CancellationToken cancellationToken = default)
    {
        var isVendedor = string.Equals(CurrentUserRole, "Vendedor", StringComparison.OrdinalIgnoreCase);
        var isSupervisor = string.Equals(CurrentUserRole, "Supervisor", StringComparison.OrdinalIgnoreCase);
        string? effectiveArea = DivisionScopeHelper.IsDivisionManager(CurrentUserRole) || (isSupervisor && !string.IsNullOrWhiteSpace(CurrentUserDivision))
            ? CurrentUserDivision
            : area;

        var periodType = (periodo ?? scope ?? "mensual").Trim().ToLowerInvariant();
        var now = DateTime.UtcNow;
        var (periodStart, periodEnd) = ResolvePeriodBounds(periodType, valor, now);

        var allMetas = (await metaRepository.ObtenerAsync(periodStart, periodEnd, cancellationToken)) ?? [];

        var scopedUsers = (await GetScopedUsers(cancellationToken, effectiveArea)).ToList();
        if (!isVendedor && !string.IsNullOrWhiteSpace(vendedor))
        {
            var q = vendedor.Trim();
            scopedUsers = scopedUsers.Where(u =>
                (u.CodVendedor != null && u.CodVendedor.Contains(q, StringComparison.OrdinalIgnoreCase)) ||
                (u.Nombre != null && u.Nombre.Contains(q, StringComparison.OrdinalIgnoreCase))
            ).ToList();
        }

        var usersBySeller = scopedUsers
            .Where(x => !string.IsNullOrWhiteSpace(x.CodVendedor))
            .ToDictionary(x => x.CodVendedor!, StringComparer.OrdinalIgnoreCase);

        IReadOnlyCollection<string>? realSellerFilter = isVendedor
            ? (!string.IsNullOrWhiteSpace(CurrentUserCodVendedor) ? [CurrentUserCodVendedor.Trim()] : ["__NONE__"])
            : (usersBySeller.Count > 0 ? usersBySeller.Keys.ToList() : null);

        var rendimientoReal = (await metaRepository.ObtenerRendimientoRealAsync(
            periodStart.Year,
            periodStart.Month,
            periodEnd.Month,
            realSellerFilter,
            cancellationToken)) ?? RendimientoRealResultado.Empty;

        var normalizedPais = string.IsNullOrWhiteSpace(pais) ? null : pais.Trim().ToUpperInvariant();
        var realVentas = rendimientoReal.VentasPorDivisionMes
            .Where(v => string.IsNullOrWhiteSpace(effectiveArea) ||
                        MatchAreaOrDivision(v.DivisionCodigo, effectiveArea) ||
                        MatchAreaOrDivision(GetDivisionDisplayName(v.DivisionCodigo), effectiveArea))
            .Where(v => normalizedPais is null || normalizedPais == "ALL" ||
                        string.Equals(v.Pais, normalizedPais, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (realVentas.Count > 0)
        {
            var scopedCobros = rendimientoReal.CobrosPorMes
                .Where(c => normalizedPais is null || normalizedPais == "ALL" ||
                            string.Equals(c.Pais, normalizedPais, StringComparison.OrdinalIgnoreCase))
                .ToList();
            var totalCobrosPeriodo = Math.Round(scopedCobros.Sum(c => c.Cobros), 2);
            var totalSalesPeriodo = Math.Round(realVentas.Sum(v => v.Ventas), 2);

            var realData = realVentas
                .GroupBy(v => v.DivisionCodigo, StringComparer.OrdinalIgnoreCase)
                .OrderBy(g => g.Key)
                .Select(g =>
                {
                    var code = g.Key.ToUpperInvariant();
                    var name = GetDivisionDisplayName(code);
                    var sales = Math.Round(g.Sum(x => x.Ventas), 2);
                    var target = Math.Round(g.Sum(x => x.Presupuesto), 2);
                    var unit = normalizedPais == "GT" ? "GTQ" : (g.Select(x => x.Moneda).FirstOrDefault() ?? "USD");
                    var divCollections = totalSalesPeriodo > 0
                        ? Math.Round(totalCobrosPeriodo * (sales / totalSalesPeriodo), 2)
                        : 0m;

                    return (object)new
                    {
                        id = $"div-{code.ToLowerInvariant()}",
                        title = $"{name} ({periodType})",
                        code,
                        name,
                        projection = target,
                        sales,
                        pendingToSell = Math.Round(Math.Max(0m, target - sales), 2),
                        collections = divCollections,
                        pendingToCollect = Math.Round(Math.Max(0m, target - divCollections), 2),
                        percentage = target == 0 ? 0 : Math.Round(sales / target * 100, 1),
                        current = sales,
                        target,
                        unit,
                        owner = isVendedor ? (CurrentUserCodVendedor ?? name) : $"División {name}",
                        status = target == 0 || sales < target * 0.7m ? "needs_attention" : "on_track"
                    };
                }).ToList();

            return Ok(new { success = true, message = "Metas obtenidas desde SQL Server.", data = realData });
        }

        var metas = allMetas
            .Where(x => string.IsNullOrWhiteSpace(scope) || string.Equals(x.PeriodoTipo, scope, StringComparison.OrdinalIgnoreCase))
            .Where(x =>
            {
                if (isVendedor)
                {
                    return !string.IsNullOrWhiteSpace(CurrentUserCodVendedor) &&
                           !string.IsNullOrWhiteSpace(x.VendedorCodigo) &&
                           string.Equals(x.VendedorCodigo.Trim(), CurrentUserCodVendedor.Trim(), StringComparison.OrdinalIgnoreCase);
                }
                if (isSupervisor)
                {
                    if (!string.IsNullOrWhiteSpace(x.VendedorCodigo))
                        return usersBySeller.ContainsKey(x.VendedorCodigo.Trim());
                    return !string.IsNullOrWhiteSpace(CurrentUserDivision) && MatchAreaOrDivision(x.DivisionCodigo, CurrentUserDivision);
                }
                return true;
            })
            .ToList();

        var scopedOrders = (await GetScopedOrders(cancellationToken, effectiveArea))
            .Where(IsSaleOrder)
            .Where(x => x.FechaPedido >= periodStart && x.FechaPedido <= periodEnd)
            .ToList();

        var allPayments = (await cobroRepository.ObtenerTodosAsync(cancellationToken)) ?? [];
        var appliedPayments = allPayments
            .Where(x => x.Status == PaymentStatus.Applied && x.CreatedAt >= periodStart && x.CreatedAt <= periodEnd)
            .ToList();

        List<object> data;
        if (metas.Count > 0)
        {
            data = metas.Select(meta =>
            {
                var sellerCodes = string.IsNullOrWhiteSpace(meta.VendedorCodigo)
                    ? usersBySeller.Where(x => string.IsNullOrWhiteSpace(meta.DivisionCodigo) || string.Equals(x.Value.Division, meta.DivisionCodigo, StringComparison.OrdinalIgnoreCase)).Select(x => x.Key).ToHashSet(StringComparer.OrdinalIgnoreCase)
                    : new HashSet<string>([meta.VendedorCodigo], StringComparer.OrdinalIgnoreCase);

                var isGeneral = string.IsNullOrWhiteSpace(meta.DivisionCodigo) && string.IsNullOrWhiteSpace(meta.VendedorCodigo);
                var divisionOrders = isGeneral
                    ? scopedOrders.ToList()
                    : scopedOrders.Where(x => sellerCodes.Contains(x.CodVendedor)).ToList();

                var sales = divisionOrders.Sum(x => x.TotalPedido);
                var customerCodes = divisionOrders.Select(x => x.CodCliente).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var collections = appliedPayments.Where(x => customerCodes.Contains(x.CodCliente)).Sum(x => x.Monto);
                var target = meta.Proyeccion;
                var code = meta.DivisionCodigo ?? meta.VendedorCodigo ?? "GENERAL";

                return (object)new
                {
                    id = meta.Id,
                    title = $"{code} ({meta.PeriodoTipo})",
                    code,
                    name = code,
                    projection = target,
                    sales,
                    pendingToSell = Math.Max(0, target - sales),
                    collections,
                    pendingToCollect = Math.Max(0, target - collections),
                    percentage = target == 0 ? 0 : Math.Round(sales / target * 100, 2),
                    current = sales,
                    target,
                    unit = "USD",
                    owner = meta.VendedorCodigo ?? $"División {code}",
                    status = target == 0 || sales < target * 0.7m ? "needs_attention" : "on_track"
                };
            }).ToList();
        }
        else if (isVendedor)
        {
            // Vendedor sin metas individuales en BD no debe recibir el fallback global de 5 divisiones ($780k)
            data = [];
        }
        else
        {
            var supervisorAreaFilter = !string.IsNullOrWhiteSpace(effectiveArea)
                ? effectiveArea
                : (isSupervisor ? CurrentUserDivision : null);

            var divisionDefinitions = new (string Code, string Name, decimal Proj)[]
            {
                ("AGR", "Agrícola", 200000m),
                ("VET", "Veterinaria", 250000m),
                ("IND", "Industrial", 150000m),
                ("PRO", "Proyectos", 100000m),
                ("TAL", "Talleres", 80000m)
            };

            data = divisionDefinitions
                .Where(d => string.IsNullOrWhiteSpace(supervisorAreaFilter) || MatchAreaOrDivision(d.Name, supervisorAreaFilter) || MatchAreaOrDivision(d.Code, supervisorAreaFilter))
                .Select(d =>
                {
                    var divSellerCodes = usersBySeller
                        .Where(u => MatchAreaOrDivision(u.Value.Division, d.Code) || MatchAreaOrDivision(u.Value.Division, d.Name))
                        .Select(u => u.Key)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);

                    var divOrders = scopedOrders.Where(x => divSellerCodes.Contains(x.CodVendedor)).ToList();
                    var sales = divOrders.Sum(x => x.TotalPedido);
                    var customerCodes = divOrders.Select(x => x.CodCliente).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var collections = appliedPayments.Where(x => customerCodes.Contains(x.CodCliente)).Sum(x => x.Monto);
                    var target = d.Proj;

                    return (object)new
                    {
                        id = $"div-{d.Code.ToLowerInvariant()}",
                        title = $"{d.Name} ({periodType})",
                        code = d.Code,
                        name = d.Name,
                        projection = target,
                        sales,
                        pendingToSell = Math.Max(0, target - sales),
                        collections,
                        pendingToCollect = Math.Max(0, target - collections),
                        percentage = target == 0 ? 0 : Math.Round(sales / target * 100, 2),
                        current = sales,
                        target,
                        unit = "USD",
                        owner = $"División {d.Name}",
                        status = target == 0 || sales < target * 0.7m ? "needs_attention" : "on_track"
                    };
                }).ToList();
        }

        return Ok(new { success = true, message = "Metas obtenidas.", data });
    }

    [HttpGet("goals/resumen")]
    public async Task<IActionResult> GoalsResumen(
        [FromQuery] string? periodo = "mensual",
        [FromQuery] string? valor = null,
        [FromQuery] int? year = null,
        [FromQuery] string? vendedor = null,
        CancellationToken cancellationToken = default)
    {
        var now = DateTime.UtcNow;
        var targetYear = year is >= 2020 and <= 2100 ? year.Value : now.Year;
        var periodType = (periodo ?? "mensual").Trim().ToLowerInvariant();
        int monthStart, monthEnd;
        string periodLabel;

        if (periodType.Contains("tri") || (!string.IsNullOrWhiteSpace(valor) && valor.StartsWith("T", StringComparison.OrdinalIgnoreCase)))
        {
            periodType = "trimestral";
            int quarter = (now.Month - 1) / 3 + 1;
            if (!string.IsNullOrWhiteSpace(valor))
            {
                if (valor.Contains('1')) quarter = 1;
                else if (valor.Contains('2')) quarter = 2;
                else if (valor.Contains('3')) quarter = 3;
                else if (valor.Contains('4')) quarter = 4;
            }
            monthStart = (quarter - 1) * 3 + 1;
            monthEnd = monthStart + 2;
            periodLabel = $"T{quarter}";
        }
        else if (periodType.Contains("anu"))
        {
            periodType = "anual";
            monthStart = 1;
            monthEnd = 12;
            periodLabel = $"{targetYear}";
        }
        else
        {
            periodType = "mensual";
            int month = now.Month;
            if (!string.IsNullOrWhiteSpace(valor))
            {
                var v = valor.Trim().ToLowerInvariant();
                if (v.Contains("ene")) month = 1;
                else if (v.Contains("feb")) month = 2;
                else if (v.Contains("mar")) month = 3;
                else if (v.Contains("abr")) month = 4;
                else if (v.Contains("may")) month = 5;
                else if (v.Contains("jun")) month = 6;
                else if (v.Contains("jul")) month = 7;
                else if (v.Contains("ago")) month = 8;
                else if (v.Contains("sep")) month = 9;
                else if (v.Contains("oct")) month = 10;
                else if (v.Contains("nov")) month = 11;
                else if (v.Contains("dic")) month = 12;
                else if (int.TryParse(v, out var m) && m is >= 1 and <= 12) month = m;
            }
            monthStart = month;
            monthEnd = month;
            periodLabel = GetMonthLabel(month);
        }

        var isVendedor = string.Equals(CurrentUserRole, "Vendedor", StringComparison.OrdinalIgnoreCase);
        string? effectiveSellerCode;
        if (isVendedor)
        {
            effectiveSellerCode = CurrentUserCodVendedor?.Trim();
            if (string.IsNullOrWhiteSpace(effectiveSellerCode))
                return Forbid();
        }
        else
        {
            effectiveSellerCode = !string.IsNullOrWhiteSpace(vendedor) ? vendedor.Trim() : CurrentUserCodVendedor?.Trim();
            if (!string.IsNullOrWhiteSpace(effectiveSellerCode) && !DivisionScopeHelper.IsGlobalPrivileged(CurrentUserRole))
            {
                var allowed = (await GetScopedUsers(cancellationToken, DivisionScopeHelper.IsDivisionManager(CurrentUserRole) ? CurrentUserDivision : null))
                    .Where(u => !string.IsNullOrWhiteSpace(u.CodVendedor))
                    .Select(u => u.CodVendedor!.Trim())
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (!allowed.Contains(effectiveSellerCode))
                    return Forbid();
            }
        }

        IReadOnlyCollection<string>? sellerFilter = !string.IsNullOrWhiteSpace(effectiveSellerCode)
            ? [effectiveSellerCode]
            : null;

        var rendimiento = (await metaRepository.ObtenerRendimientoRealAsync(targetYear, monthStart, monthEnd, sellerFilter, cancellationToken))
            ?? RendimientoRealResultado.Empty;
        var currency = rendimiento.VentasPorDivisionMes.Select(x => x.Moneda).FirstOrDefault()
            ?? rendimiento.CobrosPorMes.Select(x => x.Moneda).FirstOrDefault()
            ?? ((effectiveSellerCode ?? string.Empty).StartsWith("GT", StringComparison.OrdinalIgnoreCase) ? "GTQ" : "USD");

        var totalSales = rendimiento.VentasPorDivisionMes.Sum(x => x.Ventas);
        var totalBudget = rendimiento.VentasPorDivisionMes.Sum(x => x.Presupuesto);
        var salesPending = Math.Max(0m, totalBudget - totalSales);
        var salesPct = totalBudget > 0 ? Math.Round(totalSales / totalBudget * 100m, 1) : 0m;

        var totalCollections = rendimiento.CobrosPorMes.Sum(x => x.Cobros);
        var totalCollectionsBudget = rendimiento.CobrosPorMes.Sum(x => x.PresupuestoCobros);
        var hasCollectionsBudget = totalCollectionsBudget > 0m;

        // Si SAGCobrosRegional1 no tiene cobros para este vendedor (ej. El Salvador), sumar cobros reales aplicados del periodo
        if (rendimiento.CobrosPorMes.Count == 0 && !string.IsNullOrWhiteSpace(effectiveSellerCode))
        {
            var periodStartUtc = new DateTime(targetYear, monthStart, 1, 0, 0, 0, DateTimeKind.Utc);
            var periodEndUtc = new DateTime(targetYear, monthEnd, 1, 0, 0, 0, DateTimeKind.Utc).AddMonths(1).AddTicks(-1);
            var customers = (await clienteRepository.ObtenerTodosAsync(cancellationToken))
                .Where(c => string.Equals(c.Vendedor?.Trim(), effectiveSellerCode, StringComparison.OrdinalIgnoreCase))
                .Select(c => c.CodCliente)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            if (customers.Count > 0)
            {
                var payments = (await cobroRepository.ObtenerTodosAsync(cancellationToken)) ?? [];
                totalCollections = payments
                    .Where(p => p.Status == PaymentStatus.Applied &&
                                customers.Contains(p.CodCliente) &&
                                p.CreatedAt >= periodStartUtc &&
                                p.CreatedAt <= periodEndUtc)
                    .Sum(p => p.Monto);
            }
        }

        var divisions = rendimiento.VentasPorDivisionMes
            .GroupBy(x => x.DivisionCodigo, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var code = g.Key.ToUpperInvariant();
                var v = g.Sum(x => x.Ventas);
                var p = g.Sum(x => x.Presupuesto);
                return new
                {
                    code,
                    name = GetDivisionDisplayName(code),
                    sales = Math.Round(v, 2),
                    budget = Math.Round(p, 2),
                    pending = Math.Round(Math.Max(0m, p - v), 2),
                    percentage = p > 0 ? Math.Round(v / p * 100m, 1) : 0m
                };
            })
            .Where(d => d.sales > 0 || d.budget > 0)
            .OrderByDescending(d => d.budget)
            .ThenByDescending(d => d.sales)
            .ToList();

        var months = Enumerable.Range(monthStart, monthEnd - monthStart + 1)
            .Select(m =>
            {
                var v = rendimiento.VentasPorDivisionMes.Where(x => x.Mes == m).Sum(x => x.Ventas);
                var p = rendimiento.VentasPorDivisionMes.Where(x => x.Mes == m).Sum(x => x.Presupuesto);
                var c = rendimiento.CobrosPorMes.Where(x => x.Mes == m).Sum(x => x.Cobros);
                var cp = rendimiento.CobrosPorMes.Where(x => x.Mes == m).Sum(x => x.PresupuestoCobros);
                return new
                {
                    month = m,
                    label = GetMonthLabel(m),
                    sales = Math.Round(v, 2),
                    budget = Math.Round(p, 2),
                    percentage = p > 0 ? Math.Round(v / p * 100m, 1) : 0m,
                    collections = Math.Round(c, 2),
                    collectionsBudget = Math.Round(cp, 2)
                };
            })
            .ToList();

        return Ok(new
        {
            success = true,
            message = "Resumen de metas obtenido.",
            data = new
            {
                periodType,
                periodLabel,
                year = targetYear,
                monthStart,
                monthEnd,
                currency,
                sellerCode = effectiveSellerCode ?? string.Empty,
                sales = new
                {
                    achieved = Math.Round(totalSales, 2),
                    budget = Math.Round(totalBudget, 2),
                    pending = Math.Round(salesPending, 2),
                    percentage = salesPct
                },
                collections = new
                {
                    achieved = Math.Round(totalCollections, 2),
                    budget = Math.Round(totalCollectionsBudget, 2),
                    hasBudget = hasCollectionsBudget,
                    pending = hasCollectionsBudget ? Math.Round(Math.Max(0m, totalCollectionsBudget - totalCollections), 2) : 0m,
                    percentage = hasCollectionsBudget ? Math.Round(totalCollections / totalCollectionsBudget * 100m, 1) : 0m
                },
                divisions,
                months
            }
        });
    }

    private static string GetDivisionDisplayName(string code) => code.Trim().ToUpperInvariant() switch
    {
        "AGR" or "A" => "Agrícola",
        "VET" or "V" => "Veterinaria",
        "IND" or "I" => "Industrial",
        "PRO" or "P" => "Proyectos",
        "TAL" or "T" => "Talleres",
        "COM" or "C" => "Comercial",
        _ => code
    };

    private static string GetMonthLabel(int month) => month switch
    {
        1 => "Enero",
        2 => "Febrero",
        3 => "Marzo",
        4 => "Abril",
        5 => "Mayo",
        6 => "Junio",
        7 => "Julio",
        8 => "Agosto",
        9 => "Septiembre",
        10 => "Octubre",
        11 => "Noviembre",
        12 => "Diciembre",
        _ => $"Mes {month}"
    };

    [Authorize(Roles = "Admin,Gerente,Supervisor")]
    [HttpGet("approvals")]
    public async Task<IActionResult> Approvals(CancellationToken cancellationToken)
    {
        var orders = await GetScopedOrders(cancellationToken);
        var pendingOrders = orders.Where(x => x.Status == OrderStatus.PendingApproval || (x.Status != OrderStatus.Draft && string.Equals(x.Estatus, "Pendiente", StringComparison.OrdinalIgnoreCase))).ToList();
        
        var pendingCustomerCodes = pendingOrders
            .Select(x => x.CodCliente)
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var allInvoices = pendingCustomerCodes.Count > 0
            ? (await facturaRepository.ObtenerPorClientesAsync(pendingCustomerCodes, 1, 500, cancellationToken))?.Items ?? []
            : [];
        var allCustomers = pendingOrders.Count > 0 ? (await clienteRepository.ObtenerTodosAsync(cancellationToken)) ?? [] : [];
        var allUsers = pendingOrders.Count > 0 ? (await usuarioRepository.ObtenerTodosAsync(cancellationToken)) ?? [] : [];
        var data = new List<object>();
        foreach (var order in pendingOrders)
        {
            var customer = allCustomers.FirstOrDefault(x => string.Equals(x.CodCliente, order.CodCliente, StringComparison.OrdinalIgnoreCase));
            var seller = allUsers.FirstOrDefault(x => string.Equals(x.CodVendedor, order.CodVendedor, StringComparison.OrdinalIgnoreCase));
            var invoices = allInvoices.Where(x => string.Equals(x.CodCliente, order.CodCliente, StringComparison.OrdinalIgnoreCase)).ToList();
            var invoice = !string.IsNullOrWhiteSpace(order.NumFactura)
                ? invoices.FirstOrDefault(x => string.Equals(x.NumFactura, order.NumFactura, StringComparison.OrdinalIgnoreCase))
                : invoices.FirstOrDefault(x => x.OrderId == order.Id);
            var today = DateTime.UtcNow.Date;
            var overdue = invoices.Where(x => x.Saldo > 0 && x.FechaVencimiento.Date < today).ToList();
            var availableCredit = Math.Max(0, (customer?.MontoCredito ?? 0) - invoices.Sum(x => Math.Max(0, x.Saldo)));
            var totalDebt = invoices.Sum(x => Math.Max(0, x.Saldo));
            var amount = order.TotalPedido;
            data.Add(new
            {
                id = order.NumPedido,
                orderNumber = order.NumPedido,
                invoiceNumber = invoice?.NumFactura,
                customer = customer?.NomCliente ?? order.CodCliente,
                customerCode = order.CodCliente,
                customerDui = customer?.Dui,
                sellerName = seller?.Nombre ?? order.CodVendedor,
                sellerCode = order.CodVendedor,
                amount,
                reason = string.IsNullOrWhiteSpace(order.Observacion) ? "Pedido pendiente de aprobación" : order.Observacion,
                riskLevel = customer is null || customer.MontoCredito <= 0 ? "low" : amount > availableCredit ? "critical" : amount > availableCredit * 0.8m ? "high" : "medium",
                date = order.FechaPedido.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture),
                deliveryDate = order.FechaEntrega?.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture) ?? string.Empty,
                deliveryAddress = order.DireccionEntrega ?? string.Empty,
                observations = order.Observacion,
                details = $"{order.Detalles?.Count ?? 0} línea(s) de pedido",
                type = "order_approval",
                status = "pending",
                financials = new
                {
                    creditLimit = customer?.MontoCredito ?? 0,
                    totalDebt,
                    availableCredit,
                    aging0to30 = overdue.Where(x => (today - x.FechaVencimiento.Date).Days <= 30).Sum(x => x.Saldo),
                    aging31to60 = overdue.Where(x => { var days = (today - x.FechaVencimiento.Date).Days; return days > 30 && days <= 60; }).Sum(x => x.Saldo),
                    aging61to90 = overdue.Where(x => { var days = (today - x.FechaVencimiento.Date).Days; return days > 60 && days <= 90; }).Sum(x => x.Saldo),
                    aging90Plus = overdue.Where(x => (today - x.FechaVencimiento.Date).Days > 90).Sum(x => x.Saldo),
                },
                items = (order.Detalles ?? []).Select(detail => (object)new
                {
                    id = detail.Id.ToString(),
                    productName = detail.NomProducto,
                    presentation = detail.Presentacion,
                    quantity = detail.Cantidad,
                    unitPrice = detail.PrecioUnitario,
                    totalPrice = detail.PrecioTotal
                }).ToList()
            });
        }

        return Ok(new { success = true, message = "Aprobaciones obtenidas.", data });
    }

    [Authorize(Roles = "Admin,Gerente")]
    [HttpPost("approvals/{id}/decision")]
    public async Task<IActionResult> ApprovalDecision(string id, [FromBody] ApprovalDecisionRequest request, CancellationToken cancellationToken)
    {
        var decision = request.Decision?.Trim().ToLowerInvariant();
        if (decision is not ("approve" or "reject")) 
            return BadRequest(new { success = false, message = "La decisión debe ser approve o reject." });

        var status = decision == "approve" ? "Aprobado" : "Rechazado";
        
        var pedido = await pedidoRepository.ObtenerPorNumeroAsync(id, cancellationToken);
        if (pedido is null && Guid.TryParse(id, out var orderGuid))
        {
            pedido = await pedidoRepository.ObtenerPorIdAsync(orderGuid, cancellationToken);
        }

        if (pedido is null) 
            return NotFound(new { success = false, message = "Solicitud de aprobación no encontrada." });

        var numFact = !string.IsNullOrWhiteSpace(pedido.NumFactura) ? pedido.NumFactura : pedido.NumPedido;
        var userName = User.Identity?.Name ?? CurrentUserDui ?? "Sistema";

        if (!IsGlobalPrivileged())
        {
            var scopedOrders = await GetScopedOrders(cancellationToken);
            if (!scopedOrders.Any(x => x.Id == pedido.Id))
                return Forbid();
        }

        try
        {
            var approval = await aprobacionRepository.ObtenerPorPedidoAsync(pedido.NumPedido, cancellationToken);
            if (approval is not null && approval.Estado is not ("pending" or "pendiente"))
                return Conflict(new { success = false, message = "La solicitud ya fue decidida." });

            await pedidoRepository.ActualizarEstadoAsync(pedido.NumPedido, status, null, pedido.Pais, cancellationToken);

            if (approval is not null) 
            {
                await aprobacionRepository.DecidirAsync(pedido.NumPedido, decision == "approve" ? "approved" : "rejected", CurrentUserId, request.Comment, cancellationToken);
            }
        }
        catch (Exception)
        {
            await pedidoRepository.ActualizarEstadoAsync(pedido.NumPedido, status, null, pedido.Pais, cancellationToken);
        }

        try
        {
            await auditEventRepository.RegistrarAsync(new Sagrisa.Domain.Entities.AuditEvent
            {
                ActorId = CurrentUserId,
                Action = $"approval.{decision}",
                EntityType = "pedido",
                EntityId = pedido.NumPedido,
                AfterData = System.Text.Json.JsonSerializer.Serialize(new
                {
                    status = decision,
                    comment = request.Comment,
                    numFact,
                    userName
                }),
                IpAddress = HttpContext.Connection.RemoteIpAddress,
                UserAgent = Request.Headers.UserAgent.ToString()
            }, cancellationToken);
        }
        catch
        {
            // Auditoría no bloqueante
        }

        return Ok(new 
        { 
            success = true, 
            message = "Decisión registrada exitosamente.", 
            data = new 
            { 
                id, 
                orderNumber = pedido.NumPedido,
                invoiceNumber = numFact,
                user = userName,
                status = decision == "approve" ? "approved" : "rejected", 
                comment = request.Comment 
            } 
        });
    }

    [HttpGet("reports")]
    public IActionResult Reports()
    {
        var today = DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var data = new[] { new { id = "orders", title = "Listado de pedidos", type = "XLSX", size = "Generado al descargar", date = today }, new { id = "invoices", title = "Listado de facturas", type = "XLSX", size = "Generado al descargar", date = today }, new { id = "payments", title = "Historial de cobros", type = "XLSX", size = "Generado al descargar", date = today } };
        return Ok(new { success = true, message = "Reportes disponibles.", data });
    }

    [HttpGet("reports/{id}/download")]
    public async Task<IActionResult> DownloadReport(string id, CancellationToken cancellationToken)
    {
        var csv = new StringBuilder();
        var allowedCustomers = await GetScopedCustomerCodes(cancellationToken);
        switch (id.ToLowerInvariant())
        {
            case "orders":
                csv.AppendLine("numero,cliente,vendedor,fecha,total,estado");
                foreach (var x in await GetScopedOrders(cancellationToken)) csv.AppendLine($"{x.NumPedido},{x.CodCliente},{x.CodVendedor},{x.FechaPedido:yyyy-MM-dd},{x.TotalPedido.ToString(CultureInfo.InvariantCulture)},{x.Estatus}");
                break;
            case "invoices":
                csv.AppendLine("numero,cliente,emision,total,saldo,estado");
                foreach (var x in (await facturaRepository.ObtenerTodosAsync(cancellationToken) ?? []).Where(x => allowedCustomers is null || allowedCustomers.Contains(x.CodCliente))) csv.AppendLine($"{x.NumFactura},{x.CodCliente},{x.FechaEmision:yyyy-MM-dd},{x.TotalFactura.ToString(CultureInfo.InvariantCulture)},{x.Saldo.ToString(CultureInfo.InvariantCulture)},{x.Status}");
                break;
            case "payments":
                csv.AppendLine("factura,cliente,monto,metodo,estado,fecha");
                foreach (var x in (await cobroRepository.ObtenerTodosAsync(cancellationToken) ?? []).Where(x => allowedCustomers is null || allowedCustomers.Contains(x.CodCliente))) csv.AppendLine($"{x.NumFactura},{x.CodCliente},{x.Monto.ToString(CultureInfo.InvariantCulture)},{x.MetodoPago},{x.Status},{x.CreatedAt:yyyy-MM-dd}");
                break;
            default: return NotFound(new { success = false, message = "Reporte no encontrado." });
        }
        return File(Encoding.UTF8.GetBytes(csv.ToString()), "text/csv", $"SAGRISA_{id}.csv");
    }

    private static bool MatchAreaOrDivision(string? userDivision, string? requestedArea) =>
        DivisionScopeHelper.MatchAreaOrDivision(userDivision, requestedArea);

    private async Task<IReadOnlyCollection<Sagrisa.Domain.Entities.Pedido>> GetScopedOrders(CancellationToken cancellationToken, string? areaOverride = null)
    {
        var orders = (await pedidoRepository.ObtenerTodosAsync(cancellationToken)) ?? [];
        if (IsGlobalPrivileged())
        {
            if (!string.IsNullOrWhiteSpace(areaOverride))
            {
                var users = (await usuarioRepository.ObtenerTodosAsync(cancellationToken)) ?? [];
                var areaSellerCodes = users
                    .Where(u => MatchAreaOrDivision(u.Division, areaOverride))
                    .Where(u => !string.IsNullOrWhiteSpace(u.CodVendedor))
                    .Select(u => u.CodVendedor!)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                return orders.Where(x => x.CodVendedor != null && areaSellerCodes.Contains(x.CodVendedor)).ToList();
            }
            return orders;
        }

        var sellers = await GetAllowedSellerCodes(cancellationToken);
        return orders.Where(x => x.CodVendedor is not null && sellers.Contains(x.CodVendedor)).ToList();
    }

    private async Task<IReadOnlyCollection<Sagrisa.Domain.Entities.Usuario>> GetScopedUsers(CancellationToken cancellationToken, string? areaOverride = null)
    {
        var users = (await usuarioRepository.ObtenerTodosAsync(cancellationToken)) ?? [];
        if (IsGlobalPrivileged())
        {
            if (!string.IsNullOrWhiteSpace(areaOverride))
            {
                return users.Where(u => MatchAreaOrDivision(u.Division, areaOverride)).ToList();
            }
            return users;
        }

        if (DivisionScopeHelper.IsDivisionManager(CurrentUserRole))
        {
            var sellerSet = DivisionScopeHelper.GetManagerSellerCodes(users, CurrentUserDivision, CurrentUserDui, CurrentUserCodVendedor);
            return users.Where(u => !string.IsNullOrWhiteSpace(u.CodVendedor) && sellerSet.Contains(u.CodVendedor)).ToList();
        }

        var supSet = DivisionScopeHelper.GetSupervisorSellerCodes(users, CurrentUserDui, CurrentUserCodVendedor, CurrentUserDivision);
        return users.Where(x => !string.IsNullOrWhiteSpace(x.CodVendedor) && supSet.Contains(x.CodVendedor)).ToList();
    }

    private async Task<HashSet<string>> GetAllowedSellerCodes(CancellationToken cancellationToken)
    {
        if (string.Equals(CurrentUserRole, "Vendedor", StringComparison.OrdinalIgnoreCase)) return [CurrentUserCodVendedor ?? string.Empty];
        return (await GetScopedUsers(cancellationToken)).Select(x => x.CodVendedor).Where(x => !string.IsNullOrWhiteSpace(x)).Cast<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private async Task<HashSet<string>?> GetScopedCustomerCodes(CancellationToken cancellationToken)
    {
        if (IsGlobalPrivileged()) return null;
        var customers = (await clienteRepository.ObtenerTodosAsync(cancellationToken)) ?? [];
        if (string.Equals(CurrentUserRole, "Vendedor", StringComparison.OrdinalIgnoreCase)) return customers.Where(x => x.Vendedor == CurrentUserCodVendedor).Select(x => x.CodCliente).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var sellers = await GetAllowedSellerCodes(cancellationToken);
        return customers.Where(x => x.Vendedor is not null && sellers.Contains(x.Vendedor)).Select(x => x.CodCliente).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }
}

public sealed class ApprovalDecisionRequest { public string? Decision { get; set; } public string? Comment { get; set; } }
