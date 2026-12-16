using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Sagrisa.Application.Common;
using Sagrisa.Application.DTOs.Cobros;
using Sagrisa.Application.Interfaces.Repositories;
using Sagrisa.Application.Interfaces.Services;
using Sagrisa.Domain.Entities;
using Sagrisa.Domain.Enums;

namespace Sagrisa.API.Controllers;

[Authorize(Roles = "Cliente,cliente,Vendedor,vendedor,Supervisor,supervisor,Gerente,gerente,Director,director,Admin,admin")]
public sealed class CobrosController(
    ICobroRepository cobroRepository,
    IFacturaRepository facturaRepository,
    IClienteRepository clienteRepository,
    IUsuarioRepository usuarioRepository,
    IAuditEventRepository? auditEventRepository = null,
    IConfiguration? configuration = null,
    ICobroEmailNotifier? cobroEmailNotifier = null,
    ILogger<CobrosController>? logger = null) : SagrisaBaseController
{
    private const int MaxReceiptBytes = 5 * 1024 * 1024; // 5 MB
    private const int MaxSignatureChars = 700_000;       // ~512 KB Base64

    [HttpGet]
    public async Task<IActionResult> Obtener(
        [FromQuery] int pageNumber = 1,
        [FromQuery] int pageSize = 50,
        [FromQuery] string? codCliente = null,
        [FromQuery] string? codVendedor = null,
        CancellationToken cancellationToken = default)
    {
        var page = Math.Max(1, pageNumber);
        var size = Math.Clamp(pageSize, 1, 200);
        var effectiveSeller = DivisionScopeHelper.IsSeller(CurrentUserRole)
            ? CurrentUserCodVendedor
            : FirstNonEmpty(codVendedor);

        IReadOnlyCollection<Cobro> items;

        if (DivisionScopeHelper.IsSeller(CurrentUserRole) && string.IsNullOrWhiteSpace(codCliente))
        {
            items = string.IsNullOrWhiteSpace(effectiveSeller)
                ? []
                : (await cobroRepository.ObtenerPaginadoAsync(page, size, null, effectiveSeller, cancellationToken)).Items;
        }
        else
        {
            var allowed = await GetAllowedCustomerCodes(cancellationToken);

            if (!string.IsNullOrWhiteSpace(codCliente))
            {
                var trimmedClient = codCliente.Trim();
                if (allowed is not null && !allowed.Contains(trimmedClient))
                {
                    return Ok(new { success = true, message = "Cobros obtenidos.", data = Array.Empty<object>() });
                }
                items = (await cobroRepository.ObtenerPaginadoAsync(page, size, trimmedClient, effectiveSeller, cancellationToken)).Items;
            }
            else if (allowed is null)
            {
                items = (await cobroRepository.ObtenerPaginadoAsync(page, size, null, effectiveSeller, cancellationToken)).Items;
            }
            else if (allowed.Count == 0)
            {
                items = [];
            }
            else
            {
                items = (await cobroRepository.ObtenerPorClientesAsync(allowed, page, size, effectiveSeller, cancellationToken)).Items;
            }
        }

        var data = items.Select(MapCobro).ToList();
        return Ok(new { success = true, message = "Cobros obtenidos.", data });
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> ObtenerPorId(Guid id, CancellationToken cancellationToken)
    {
        var recibo = await cobroRepository.ObtenerReciboRegistradoAsync(id, cancellationToken);
        if (recibo is not null && recibo.Cobros.Count > 0)
        {
            var principal = recibo.Cobros[0];
            if (!await CanAccessCustomer(principal.CodCliente, cancellationToken))
                return NotFound(new { success = false, message = "Cobro no encontrado." });

            var totalRecibo = recibo.Cobros.Sum(c => c.Monto);
            return Ok(new
            {
                success = true,
                message = "Cobro obtenido.",
                data = MapReciboResponse(principal, recibo.Correlativo, MontoEnLetrasHelper.Convertir(totalRecibo), recibo.Cobros)
            });
        }

        var cobro = await cobroRepository.ObtenerPorIdAsync(id, cancellationToken);
        if (cobro is null || !await CanAccessCustomer(cobro.CodCliente, cancellationToken))
            return NotFound(new { success = false, message = "Cobro no encontrado." });
        return Ok(new { success = true, message = "Cobro obtenido.", data = MapCobro(cobro) });
    }

    [HttpGet("pending-invoices")]
    public async Task<IActionResult> ObtenerFacturasPendientes([FromQuery] string customerId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(customerId) || !await CanAccessCustomer(customerId, cancellationToken)) return Forbid();
        var trimmedCustomer = customerId.Trim();
        var result = await facturaRepository.ObtenerPaginadoAsync(1, 200, trimmedCustomer, cancellationToken);
        var abonosEnTransito = await cobroRepository.ObtenerAbonosEnTransitoPorClienteAsync(trimmedCustomer, cancellationToken);

        var data = result.Items
            .Where(x => x.Saldo > 0 && x.Status is not InvoiceStatus.Paid and not InvoiceStatus.Cancelled)
            .Select(x =>
            {
                var enTransito = abonosEnTransito is not null &&
                                 !string.IsNullOrWhiteSpace(x.NumFactura) &&
                                 abonosEnTransito.TryGetValue(x.NumFactura.Trim(), out var pend)
                    ? pend
                    : 0m;
                var saldoDisponible = decimal.Round(Math.Max(0m, x.Saldo - enTransito), 2, MidpointRounding.AwayFromZero);
                return (Factura: x, SaldoDisponible: saldoDisponible);
            })
            .Where(x => x.SaldoDisponible > 0m)
            .Select(x => new
            {
                id = x.Factura.Id,
                number = x.Factura.NumFactura,
                total = x.Factura.TotalFactura,
                balance = x.SaldoDisponible,
                date = x.Factura.FechaEmision.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            })
            .ToList();
        return Ok(new { success = true, message = "Facturas pendientes obtenidas.", data });
    }

    [Authorize(Roles = "Vendedor,vendedor,Gerente,gerente,Admin,admin")]
    [HttpPost]
    [HttpPost("recibo")]
    public async Task<IActionResult> Registrar([FromBody] RegistrarCobroRequest request, CancellationToken cancellationToken = default)
    {
        if (request is null)
            return BadRequest(new { success = false, message = "Solicitud de cobro inválida." });

        // 1. Validar GPS si fue enviado (evitando inyecciones o strings inválidos tipo [object Object])
        if (!TryNormalizeCoordinate(request.Latitud ?? request.Latitude, -90m, 90m, out var latNorm))
            return BadRequest(new { success = false, message = "La latitud GPS es inválida (rango permitido: -90 a 90)." });
        if (!TryNormalizeCoordinate(request.Longitud ?? request.Longitude, -180m, 180m, out var lonNorm))
            return BadRequest(new { success = false, message = "La longitud GPS es inválida (rango permitido: -180 a 180)." });

        // 2. Validar firmas (tamaño y Base64 limpio sin exponer PII en logs)
        var clientSigRaw = FirstNonEmpty(request.FirmaCliente, request.FirmaUrl, request.SignatureDataUrl);
        var sellerSigRaw = FirstNonEmpty(request.FirmaVendedor, request.SellerSignatureDataUrl);
        if (!TryExtractSignatureBytes(clientSigRaw, out var clientSigBytes, out var sigError))
            return BadRequest(new { success = false, message = sigError });
        if (!TryExtractSignatureBytes(sellerSigRaw, out var sellerSigBytes, out sigError))
            return BadRequest(new { success = false, message = sigError });

        // 3. Validar adjunto de evidencia (máx. 5 MB y magic bytes PNG/JPEG/WEBP)
        byte[]? receiptImageBytes = null;
        string? receiptExtension = null;
        if (!string.IsNullOrWhiteSpace(request.ReceiptContentBase64))
        {
            if (!TryDecodeReceiptImage(request.ReceiptContentBase64, out receiptImageBytes, out receiptExtension, out var imgError))
                return BadRequest(new { success = false, message = imgError });
        }

        // 4. Resolver facturas abonadas (soporta 1 factura clásica o N facturas en recibo) y rechazar facturas duplicadas en el mismo request
        var rawInvoiceEntries = new List<(Factura Factura, decimal MontoAbono)>();
        var requestedCustomer = FirstNonEmpty(request.CodCliente, request.CustomerId);

        if (request.Facturas is { Count: > 0 })
        {
            var seenInvoiceNumbers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenInvoiceIds = new HashSet<Guid>();

            foreach (var item in request.Facturas)
            {
                var fac = await ResolveFacturaItem(item, cancellationToken);
                if (fac is null)
                    return BadRequest(new { success = false, message = $"La factura '{item.NumFactura ?? item.FacturaId?.ToString()}' no existe." });
                if (!await CanAccessCustomer(fac.CodCliente, cancellationToken))
                    return Forbid();

                var hasDuplicateNumber = !string.IsNullOrWhiteSpace(fac.NumFactura) && !seenInvoiceNumbers.Add(fac.NumFactura.Trim());
                var hasDuplicateId = fac.Id != Guid.Empty && !seenInvoiceIds.Add(fac.Id);
                if (hasDuplicateNumber || hasDuplicateId)
                    return BadRequest(new { success = false, message = $"La factura '{fac.NumFactura}' está duplicada en la misma solicitud de cobro. Agrupe el abono en una sola línea por factura." });

                var roundedAbono = decimal.Round(item.MontoAbono, 2, MidpointRounding.AwayFromZero);
                if (roundedAbono <= 0m)
                    return BadRequest(new { success = false, message = $"El abono de la factura '{fac.NumFactura}' debe ser mayor que cero y no superar su saldo (${fac.Saldo:0.00})." });

                rawInvoiceEntries.Add((fac, roundedAbono));
            }
        }
        else
        {
            var factura = await ResolveFactura(request, cancellationToken);
            if (factura is null)
                return BadRequest(new { success = false, message = "La factura indicada no existe." });
            if (!await CanAccessCustomer(factura.CodCliente, cancellationToken))
                return Forbid();
            var singleAmount = decimal.Round(request.Monto ?? request.Amount ?? 0m, 2, MidpointRounding.AwayFromZero);
            if (singleAmount <= 0m)
                return BadRequest(new { success = false, message = "El monto debe ser mayor que cero y no superar el saldo de la factura." });
            rawInvoiceEntries.Add((factura, singleAmount));
        }

        var targetCustomerCode = rawInvoiceEntries[0].Factura.CodCliente;
        if (rawInvoiceEntries.Any(x => !string.Equals(x.Factura.CodCliente, targetCustomerCode, StringComparison.OrdinalIgnoreCase)))
            return BadRequest(new { success = false, message = "Todas las facturas de un recibo deben pertenecer al mismo cliente." });

        if (!await CanAccessCustomer(targetCustomerCode, cancellationToken))
            return Forbid();

        if (requestedCustomer is not null && !targetCustomerCode.Equals(requestedCustomer, StringComparison.OrdinalIgnoreCase))
            return BadRequest(new { success = false, message = "La factura no pertenece al cliente indicado." });

        // 5. Verificar idempotencia rápida ANTES de validar saldos descontados (para que un reintento del mismo Id siempre devuelva 200 OK)
        if (request.Id.HasValue)
        {
            var existingRecibo = await cobroRepository.ObtenerReciboRegistradoAsync(request.Id.Value, cancellationToken);
            if (existingRecibo is not null && existingRecibo.Cobros.Count > 0)
            {
                var firstLine = existingRecibo.Cobros[0];
                if (!string.Equals(firstLine.CodCliente, targetCustomerCode, StringComparison.OrdinalIgnoreCase))
                    return Conflict(new { success = false, message = "El identificador de cobro ya fue utilizado por otro registro." });

                var totalRecibo = existingRecibo.Cobros.Sum(c => c.Monto);
                return Ok(new
                {
                    success = true,
                    message = "Cobro ya registrado.",
                    data = MapReciboResponse(firstLine, existingRecibo.Correlativo, MontoEnLetrasHelper.Convertir(totalRecibo), existingRecibo.Cobros)
                });
            }
        }

        var singleRef = FirstNonEmpty(request.Referencia, request.Reference);
        if (rawInvoiceEntries.Count == 1 && (request.Id.HasValue || singleRef is not null))
        {
            var duplicate = await cobroRepository.BuscarDuplicadoAsync(request.Id, rawInvoiceEntries[0].Factura.Id, singleRef, cancellationToken);
            if (duplicate is not null)
            {
                if (!string.Equals(duplicate.CodCliente, targetCustomerCode, StringComparison.OrdinalIgnoreCase))
                    return Conflict(new { success = false, message = "El identificador o referencia de cobro ya fue utilizado por otro registro." });

                var dupCorr = ExtractCorrelativo(duplicate.Referencia) ?? duplicate.Referencia ?? string.Empty;
                return Ok(new
                {
                    success = true,
                    message = "Cobro ya registrado.",
                    data = MapCobroWithCorrelativo(duplicate, dupCorr, MontoEnLetrasHelper.Convertir(duplicate.Monto))
                });
            }
        }

        // 5b. Validar saldos disponibles descontando abonos ya registrados en CalenReportFacturas pendientes de aplicar en GP
        var abonosEnTransito = await cobroRepository.ObtenerAbonosEnTransitoPorClienteAsync(targetCustomerCode, cancellationToken);
        var invoiceEntries = new List<(Factura Factura, decimal SaldoDisponible, decimal SaldoBrutoGp, decimal MontoAbono)>(rawInvoiceEntries.Count);

        foreach (var (fac, abono) in rawInvoiceEntries)
        {
            var enTransito = abonosEnTransito is not null &&
                             !string.IsNullOrWhiteSpace(fac.NumFactura) &&
                             abonosEnTransito.TryGetValue(fac.NumFactura.Trim(), out var pend)
                ? pend
                : 0m;
            var saldoDisponible = decimal.Round(Math.Max(0m, fac.Saldo - enTransito), 2, MidpointRounding.AwayFromZero);

            if (abono > saldoDisponible)
            {
                var detailMsg = enTransito > 0m
                    ? $"El abono de la factura '{fac.NumFactura}' (${abono:0.00}) supera su saldo disponible (${saldoDisponible:0.00}; saldo en sistema ${fac.Saldo:0.00} menos ${enTransito:0.00} en cobros pendientes de aplicar)."
                    : $"El abono de la factura '{fac.NumFactura}' debe ser mayor que cero y no superar su saldo (${fac.Saldo:0.00}).";
                return BadRequest(new { success = false, message = detailMsg });
            }

            invoiceEntries.Add((fac, saldoDisponible, fac.Saldo, abono));
        }

        // 6. Construir líneas de medios de pago e identificadores SAGRISA (ej. Efectivo-1, Cheque-1, Remesa-1)
        var montoTotal = invoiceEntries.Sum(x => x.MontoAbono);
        var paymentInputs = new List<(PaymentMethod Method, string TipoNombre, string? Banco, string? Referencia, decimal Monto, string Identificador)>();
        var countersByType = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        if (request.Pagos is { Count: > 0 })
        {
            foreach (var p in request.Pagos)
            {
                var parsed = ParsePaymentMethodWithLabel(p.Tipo ?? p.Method);
                if (parsed is null)
                    return BadRequest(new { success = false, message = $"Método de pago inválido: '{p.Tipo ?? p.Method}'." });
                if (p.Monto <= 0)
                    return BadRequest(new { success = false, message = "Cada línea de pago debe tener un monto mayor que cero." });

                var tipoLabel = parsed.Value.Label;
                countersByType[tipoLabel] = countersByType.GetValueOrDefault(tipoLabel) + 1;
                var identificador = $"{tipoLabel}-{countersByType[tipoLabel]}";
                var banco = parsed.Value.Method == PaymentMethod.Efectivo ? null : FirstNonEmpty(p.Banco, p.Bank);
                paymentInputs.Add((parsed.Value.Method, tipoLabel, banco, FirstNonEmpty(p.Referencia, p.Reference), decimal.Round(p.Monto, 2, MidpointRounding.AwayFromZero), identificador));
            }

            var sumaPagos = paymentInputs.Sum(x => x.Monto);
            if (Math.Abs(sumaPagos - montoTotal) > 0.02m)
                return BadRequest(new { success = false, message = $"La suma de los medios de pago (${sumaPagos:0.00}) no coincide con el total abonado a facturas (${montoTotal:0.00})." });
        }
        else
        {
            var parsed = ParsePaymentMethodWithLabel(request.MetodoPago ?? request.PaymentMethod);
            if (parsed is null)
                return BadRequest(new { success = false, message = "Método de pago inválido." });

            var tipoLabel = parsed.Value.Label;
            var identificador = $"{tipoLabel}-1";
            var banco = parsed.Value.Method == PaymentMethod.Efectivo ? null : FirstNonEmpty(request.Banco, request.Bank);
            paymentInputs.Add((parsed.Value.Method, tipoLabel, banco, singleRef, montoTotal, identificador));
        }

        // 7. Guardar archivo físico de evidencia si aplica (fuera de varchar(500), solo ruta limpia)
        var idempotencyId = request.Id.GetValueOrDefault(Guid.NewGuid());
        string? savedEvidencePath = FirstNonEmpty(request.ComprobanteUrl);
        if (savedEvidencePath is not null && !IsSafeEvidenceReference(savedEvidencePath))
            return BadRequest(new { success = false, message = "La referencia del comprobante no tiene un formato válido." });
        if (receiptImageBytes is not null && receiptExtension is not null)
        {
            savedEvidencePath = await SaveEvidenceFileAsync(idempotencyId, paymentInputs[0].Identificador, receiptImageBytes, receiptExtension, cancellationToken);
        }
        else if (savedEvidencePath is null && !string.IsNullOrWhiteSpace(request.ReceiptFileName))
        {
            savedEvidencePath = SanitizeFileName(request.ReceiptFileName);
        }

        var evidencias = new List<CalenEvidenciaCommand>();
        if (!string.IsNullOrWhiteSpace(savedEvidencePath))
        {
            var nonCash = paymentInputs.Where(x => x.Method != PaymentMethod.Efectivo).ToList();
            if (nonCash.Count > 0)
            {
                foreach (var p in nonCash)
                    evidencias.Add(new CalenEvidenciaCommand(savedEvidencePath, p.Identificador));
            }
            else
            {
                evidencias.Add(new CalenEvidenciaCommand(savedEvidencePath, paymentInputs[0].Identificador));
            }
        }

        // 8. Construir líneas para CalenReportFacturas repartiendo cada medio de pago sobre las facturas abonadas
        var cliente = await clienteRepository.ObtenerPorCodigoAsync(targetCustomerCode, cancellationToken);
        var nombreCliente = FirstNonEmpty(cliente?.NomCliente, request.CustomerName, targetCustomerCode)!;
        var sellerCode = DivisionScopeHelper.IsSeller(CurrentUserRole)
            ? (CurrentUserCodVendedor ?? string.Empty)
            : (FirstNonEmpty(request.CodVendedor, CurrentUserCodVendedor, cliente?.Vendedor) ?? "PWA");

        var lineas = BuildAllocatedInvoiceLines(idempotencyId, invoiceEntries, paymentInputs);

        var (emailCountry, notificationRecipient) = await ResolveEmailRecipientForRegistrationAsync(
            targetCustomerCode,
            FirstNonEmpty(request.Correo, request.Email),
            cancellationToken);

        var montoLetras = MontoEnLetrasHelper.Convertir(montoTotal);
        var command = new CalenReciboCommand(
            IdempotencyId: idempotencyId,
            CodCliente: targetCustomerCode,
            NombreCliente: nombreCliente,
            CodVendedor: sellerCode,
            MontoTotal: montoTotal,
            MontoLetras: montoLetras,
            Observaciones: FirstNonEmpty(request.Observaciones, request.Notas),
            Correo: FirstNonEmpty(request.Correo, request.Email),
            Latitud: latNorm,
            Longitud: lonNorm,
            FirmaClienteBytes: clientSigBytes,
            FirmaVendedorBytes: sellerSigBytes,
            ComprobanteRutaPrincipal: savedEvidencePath,
            FirmaDataUrlPrincipal: clientSigBytes is not null ? "firmado-cliente" : (sellerSigBytes is not null ? "firmado-vendedor" : null),
            Lineas: lineas,
            Evidencias: evidencias,
            Pais: emailCountry,
            CorreoDestinoNotificacion: notificationRecipient);

        CalenReciboResult recResult;
        try
        {
            recResult = await cobroRepository.RegistrarReciboAsync(command, cancellationToken);
        }
        catch (CobroEnProcesoException ex)
        {
            return Conflict(new { success = false, message = ex.Message });
        }
        catch (CobroSaldoInsuficienteException ex)
        {
            return BadRequest(new { success = false, message = ex.Message });
        }

        var principal = recResult.Cobros[0];

        if (recResult.IsDuplicate)
        {
            return Ok(new
            {
                success = true,
                message = "Cobro ya registrado.",
                data = MapReciboResponse(principal, recResult.Correlativo, montoLetras, recResult.Cobros)
            });
        }

        if (auditEventRepository is not null)
        {
            try
            {
                await auditEventRepository.RegistrarAsync(new AuditEvent
                {
                    ActorId = CurrentUserId,
                    Action = "collection.registered",
                    EntityType = "cobro",
                    EntityId = recResult.Correlativo,
                    AfterData = JsonSerializer.Serialize(new
                    {
                        correlativo = recResult.Correlativo,
                        codCliente = targetCustomerCode,
                        codVendedor = sellerCode,
                        montoTotal,
                        facturas = invoiceEntries.Select(x => new { x.Factura.NumFactura, x.MontoAbono }),
                        mediosPago = paymentInputs.Select(x => new { x.Identificador, x.Monto })
                    }),
                    IpAddress = HttpContext?.Connection?.RemoteIpAddress,
                    UserAgent = Request?.Headers.UserAgent.ToString()
                }, cancellationToken);
            }
            catch
            {
                // Auditoría no bloqueante
            }
        }

        return StatusCode(StatusCodes.Status201Created, new
        {
            success = true,
            message = "Cobro registrado y pendiente de aprobación.",
            data = MapReciboResponse(principal, recResult.Correlativo, montoLetras, recResult.Cobros)
        });
    }

    [Authorize(Roles = "Admin,Gerente")]
    [HttpPatch("{id:guid}/status")]
    public async Task<IActionResult> ActualizarEstado(Guid id, [FromBody] ActualizarCobroEstadoRequest request, CancellationToken cancellationToken = default)
    {
        var cobro = await cobroRepository.ObtenerPorIdAsync(id, cancellationToken);
        if (cobro is null) return NotFound(new { success = false, message = "Cobro no encontrado." });
        if (!await CanAccessCustomer(cobro.CodCliente, cancellationToken)) return Forbid();
        if (!Enum.TryParse<PaymentStatus>(request.Status, true, out var status))
            return BadRequest(new { success = false, message = "Estado de cobro inválido." });

        if (status == PaymentStatus.Applied && cobro.Status != PaymentStatus.Applied)
        {
            var applied = await cobroRepository.AplicarAsync(id, cancellationToken);
            if (applied is null) return BadRequest(new { success = false, message = "No se pudo aplicar el pago a la factura." });
            cobro = applied;
            await TrySendCobroReceiptEmailAsync(cobro, cancellationToken);
        }
        else if (status != PaymentStatus.Applied && cobro.Status == PaymentStatus.Applied)
        {
            return Conflict(new { success = false, message = "Un cobro aplicado no puede revertirse desde este endpoint." });
        }
        else if (status != PaymentStatus.Applied && !await cobroRepository.ActualizarEstadoAsync(id, status, cancellationToken))
        {
            return NotFound(new { success = false, message = "Cobro no encontrado." });
        }

        cobro.Status = status;

        if (auditEventRepository is not null)
        {
            try
            {
                await auditEventRepository.RegistrarAsync(new AuditEvent
                {
                    ActorId = CurrentUserId,
                    Action = $"collection.{status.ToString().ToLowerInvariant()}",
                    EntityType = "cobro",
                    EntityId = cobro.Id.ToString(),
                    AfterData = JsonSerializer.Serialize(new { cobro.NumFactura, cobro.CodCliente, cobro.Monto, status = status.ToString() }),
                    IpAddress = HttpContext?.Connection?.RemoteIpAddress,
                    UserAgent = Request?.Headers.UserAgent.ToString()
                }, cancellationToken);
            }
            catch
            {
                // Auditoría no bloqueante
            }
        }

        return Ok(new { success = true, message = "Estado de cobro actualizado.", data = MapCobro(cobro) });
    }

    private async Task<Factura?> ResolveFactura(RegistrarCobroRequest request, CancellationToken cancellationToken)
    {
        if (request.FacturaId.HasValue) return await facturaRepository.ObtenerPorIdAsync(request.FacturaId.Value, cancellationToken);
        if (request.InvoiceId.HasValue) return await facturaRepository.ObtenerPorIdAsync(request.InvoiceId.Value, cancellationToken);
        var number = FirstNonEmpty(request.NumFactura, request.InvoiceNumber);
        return string.IsNullOrWhiteSpace(number) ? null : await facturaRepository.ObtenerPorNumeroAsync(number, cancellationToken);
    }

    private async Task<Factura?> ResolveFacturaItem(RegistrarCobroFacturaItem item, CancellationToken cancellationToken)
    {
        if (item.FacturaId.HasValue) return await facturaRepository.ObtenerPorIdAsync(item.FacturaId.Value, cancellationToken);
        if (item.InvoiceId.HasValue) return await facturaRepository.ObtenerPorIdAsync(item.InvoiceId.Value, cancellationToken);
        var number = FirstNonEmpty(item.NumFactura, item.InvoiceNumber);
        return string.IsNullOrWhiteSpace(number) ? null : await facturaRepository.ObtenerPorNumeroAsync(number, cancellationToken);
    }

    private async Task<(string Country, string? Recipient)> ResolveEmailRecipientForRegistrationAsync(
        string codCliente,
        string? requestCorreo,
        CancellationToken cancellationToken)
    {
        var country = codCliente.Trim().StartsWith("GT", StringComparison.OrdinalIgnoreCase)
            ? "GUATEMALA"
            : "EL SALVADOR";

        if (!string.IsNullOrWhiteSpace(requestCorreo))
            return (country, requestCorreo.Trim());

        var cliente = country == "GUATEMALA"
            ? await clienteRepository.ObtenerPorCodigoGuatemalaAsync(codCliente, cancellationToken)
            : await clienteRepository.ObtenerPorCodigoElSalvadorAsync(codCliente, cancellationToken);

        var correoCliente = string.IsNullOrWhiteSpace(cliente?.Correo) ? null : cliente.Correo.Trim();
        return (country, correoCliente);
    }

    private async Task TrySendCobroReceiptEmailAsync(Cobro cobro, CancellationToken cancellationToken)
    {
        if (cobroEmailNotifier is null)
            return;

        var correlativo = ExtractCorrelativo(cobro.Referencia);
        if (string.IsNullOrWhiteSpace(correlativo))
            return;

        try
        {
            var receiptCobros = await cobroRepository.ObtenerPorCorrelativoAsync(correlativo, cancellationToken);
            if (receiptCobros.Count == 0)
                receiptCobros = [cobro];

            var cliente = await clienteRepository.ObtenerPorCodigoAsync(cobro.CodCliente, cancellationToken);
            var clientName = !string.IsNullOrWhiteSpace(cliente?.NomCliente)
                ? cliente.NomCliente.Trim()
                : cobro.CodCliente;
            var total = receiptCobros.Sum(x => x.Monto);
            var invoiceLines = receiptCobros
                .Select(x => new CobroEmailReceiptLine(x.NumFactura, x.Monto))
                .ToList();

            await cobroEmailNotifier.SendPendingAsync(
                new CobroEmailReceipt(
                    correlativo,
                    string.Empty,
                    clientName,
                    total,
                    MontoEnLetrasHelper.Convertir(total),
                    invoiceLines,
                    null,
                    receiptCobros.Min(x => x.CreatedAt)),
                cancellationToken);
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "Error al notificar por correo el cobro {Correlativo}; el estado aplicado se mantiene.", correlativo);
        }
    }

    private Task<HashSet<string>?> GetAllowedCustomerCodes(CancellationToken cancellationToken) =>
        GetScopedCustomerCodesAsync(clienteRepository, usuarioRepository, cancellationToken);

    private async Task<bool> CanAccessCustomer(string code, CancellationToken cancellationToken)
    {
        var allowed = await GetAllowedCustomerCodes(cancellationToken);
        return allowed is null || allowed.Contains(code);
    }

    private async Task<string> SaveEvidenceFileAsync(Guid receiptId, string identificador, byte[] bytes, string ext, CancellationToken cancellationToken)
    {
        var baseDir = FirstNonEmpty(configuration?["Storage:CobrosEvidencePath"])
            ?? Path.Combine(AppContext.BaseDirectory, "uploads", "cobros");
        Directory.CreateDirectory(baseDir);
        var safeIdent = identificador.Replace("-", "_").Replace(" ", "_");
        var fileName = $"EVI_{safeIdent}_{DateTime.UtcNow:yyyyMMdd_HHmmss}_{receiptId.ToString("N")[..8]}.{ext}";
        var fullPath = Path.Combine(baseDir, fileName);
        await System.IO.File.WriteAllBytesAsync(fullPath, bytes, cancellationToken);
        return fullPath.Length <= 500 ? fullPath : fileName;
    }

    private static bool TryNormalizeCoordinate(string? raw, decimal min, decimal max, out string? normalized)
    {
        normalized = null;
        if (string.IsNullOrWhiteSpace(raw)) return true;
        var trimmed = raw.Trim();
        if (!decimal.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var val))
            return false;
        if (val < min || val > max)
            return false;
        normalized = val.ToString("0.000000", CultureInfo.InvariantCulture);
        return true;
    }

    private static bool TryExtractSignatureBytes(string? raw, out byte[]? bytes, out string error)
    {
        bytes = null;
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(raw)) return true;
        if (raw.Length > MaxSignatureChars)
        {
            error = "La firma digital supera el tamaño máximo permitido.";
            return false;
        }

        var payload = StripDataUrlPrefix(raw.Trim());
        try
        {
            var decoded = Convert.FromBase64String(payload);
            if (decoded.Length == 0 || decoded.Length > MaxReceiptBytes)
            {
                error = "Formato de firma digital inválido.";
                return false;
            }
            // CalenReportCobros almacena el texto Base64 como bytes ASCII dentro de varbinary(max) (ej. 0x6956424F52...)
            bytes = Encoding.ASCII.GetBytes(payload);
            return true;
        }
        catch (FormatException)
        {
            error = "La firma digital no tiene codificación Base64 válida.";
            return false;
        }
    }

    private static bool TryDecodeReceiptImage(string raw, out byte[]? bytes, out string? ext, out string error)
    {
        bytes = null;
        ext = null;
        error = string.Empty;

        var payload = StripDataUrlPrefix(raw.Trim());
        if (payload.Length > (MaxReceiptBytes * 4 / 3) + 1024)
        {
            error = "El comprobante supera el tamaño máximo permitido (5 MB).";
            return false;
        }

        byte[] decoded;
        try
        {
            decoded = Convert.FromBase64String(payload);
        }
        catch (FormatException)
        {
            error = "El comprobante no tiene formato Base64 válido.";
            return false;
        }

        if (decoded.Length == 0 || decoded.Length > MaxReceiptBytes)
        {
            error = "El comprobante supera el tamaño máximo permitido (5 MB).";
            return false;
        }

        // Validar magic bytes reales (PNG, JPEG o WEBP)
        if (decoded.Length >= 8 && decoded[0] == 0x89 && decoded[1] == 0x50 && decoded[2] == 0x4E && decoded[3] == 0x47)
        {
            ext = "png";
        }
        else if (decoded.Length >= 3 && decoded[0] == 0xFF && decoded[1] == 0xD8 && decoded[2] == 0xFF)
        {
            ext = "jpg";
        }
        else if (decoded.Length >= 12 &&
                 decoded[0] == (byte)'R' && decoded[1] == (byte)'I' && decoded[2] == (byte)'F' && decoded[3] == (byte)'F' &&
                 decoded[8] == (byte)'W' && decoded[9] == (byte)'E' && decoded[10] == (byte)'B' && decoded[11] == (byte)'P')
        {
            ext = "webp";
        }
        else
        {
            error = "El comprobante debe ser una imagen válida (PNG, JPEG o WEBP).";
            return false;
        }

        bytes = decoded;
        return true;
    }

    private static string StripDataUrlPrefix(string input)
    {
        var commaIdx = input.IndexOf(',');
        return input.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && commaIdx >= 0
            ? input[(commaIdx + 1)..].Trim()
            : input;
    }

    private static string SanitizeFileName(string name)
    {
        var baseName = Path.GetFileName(name.Trim());
        return baseName.Length <= 120 ? baseName : baseName[..120];
    }

    private static List<CalenFacturaLineaCommand> BuildAllocatedInvoiceLines(
        Guid idempotencyId,
        IReadOnlyList<(Factura Factura, decimal SaldoDisponible, decimal SaldoBrutoGp, decimal MontoAbono)> invoiceEntries,
        IReadOnlyList<(PaymentMethod Method, string TipoNombre, string? Banco, string? Referencia, decimal Monto, string Identificador)> paymentInputs)
    {
        var lineas = new List<CalenFacturaLineaCommand>(Math.Max(invoiceEntries.Count, paymentInputs.Count));
        var invIndex = 0;
        var payIndex = 0;
        var invRemaining = invoiceEntries[0].MontoAbono;
        var payRemaining = paymentInputs[0].Monto;
        var currentInvSaldo = decimal.Round(invoiceEntries[0].SaldoDisponible, 2, MidpointRounding.AwayFromZero);

        while (invIndex < invoiceEntries.Count && payIndex < paymentInputs.Count)
        {
            var entry = invoiceEntries[invIndex];
            var fac = entry.Factura;
            var pay = paymentInputs[payIndex];
            var slice = decimal.Round(Math.Min(invRemaining, payRemaining), 2, MidpointRounding.AwayFromZero);
            if (slice <= 0m)
            {
                if (invRemaining <= 0m)
                {
                    invIndex++;
                    if (invIndex < invoiceEntries.Count)
                    {
                        invRemaining = invoiceEntries[invIndex].MontoAbono;
                        currentInvSaldo = decimal.Round(invoiceEntries[invIndex].SaldoDisponible, 2, MidpointRounding.AwayFromZero);
                    }
                }
                if (payRemaining <= 0m)
                {
                    payIndex++;
                    if (payIndex < paymentInputs.Count)
                        payRemaining = paymentInputs[payIndex].Monto;
                }
                continue;
            }

            var lineIdx = lineas.Count;
            var cobroRowId = lineIdx == 0 ? idempotencyId : DeriveDeterministicGuid(idempotencyId, lineIdx);
            var saldoFinal = Math.Max(0m, decimal.Round(currentInvSaldo - slice, 2, MidpointRounding.AwayFromZero));

            lineas.Add(new CalenFacturaLineaCommand(
                new GuidCobroPair(cobroRowId, fac.Id, slice, pay.Method, pay.Referencia),
                fac.NumFactura,
                currentInvSaldo,
                slice,
                saldoFinal,
                pay.TipoNombre,
                pay.Banco,
                pay.Identificador,
                entry.SaldoBrutoGp));

            currentInvSaldo = saldoFinal;
            invRemaining = decimal.Round(invRemaining - slice, 2, MidpointRounding.AwayFromZero);
            payRemaining = decimal.Round(payRemaining - slice, 2, MidpointRounding.AwayFromZero);

            if (invRemaining <= 0m)
            {
                invIndex++;
                if (invIndex < invoiceEntries.Count)
                {
                    invRemaining = invoiceEntries[invIndex].MontoAbono;
                    currentInvSaldo = decimal.Round(invoiceEntries[invIndex].SaldoDisponible, 2, MidpointRounding.AwayFromZero);
                }
            }

            if (payRemaining <= 0m)
            {
                payIndex++;
                if (payIndex < paymentInputs.Count)
                    payRemaining = paymentInputs[payIndex].Monto;
            }
        }

        return lineas;
    }

    private static Guid DeriveDeterministicGuid(Guid seed, int index)
    {
        var input = Encoding.UTF8.GetBytes($"{seed:D}:{index}");
        var hash = SHA256.HashData(input);
        Span<byte> guidBytes = stackalloc byte[16];
        hash.AsSpan(0, 16).CopyTo(guidBytes);
        return new Guid(guidBytes);
    }

    private static string? ExtractCorrelativo(string? referencia)
    {
        if (string.IsNullOrWhiteSpace(referencia)) return null;
        var idx = referencia.IndexOf('|');
        return idx > 0 ? referencia[..idx].Trim() : null;
    }

    private static object MapCobro(Cobro x) => new
    {
        id = x.Id,
        correlativo = ExtractCorrelativo(x.Referencia) ?? string.Empty,
        invoiceId = x.FacturaId,
        invoiceNumber = x.NumFactura,
        customerId = x.CodCliente,
        customerName = x.CodCliente,
        amount = x.Monto,
        paymentMethod = x.MetodoPago.ToString().ToLowerInvariant(),
        reference = x.Referencia,
        receiptFileName = x.ComprobanteUrl,
        signatureDataUrl = x.FirmaUrl,
        date = x.CreatedAt,
        status = x.Status.ToString().ToLowerInvariant()
    };

    private static object MapCobroWithCorrelativo(Cobro x, string correlativo, string montoLetras) => new
    {
        id = x.Id,
        correlativo,
        montoLetras,
        invoiceId = x.FacturaId,
        invoiceNumber = x.NumFactura,
        customerId = x.CodCliente,
        customerName = x.CodCliente,
        amount = x.Monto,
        paymentMethod = x.MetodoPago.ToString().ToLowerInvariant(),
        reference = x.Referencia,
        receiptFileName = x.ComprobanteUrl,
        signatureDataUrl = x.FirmaUrl,
        date = x.CreatedAt,
        status = x.Status.ToString().ToLowerInvariant()
    };

    private static object MapReciboResponse(Cobro principal, string correlativo, string montoLetras, IReadOnlyList<Cobro> todos) => new
    {
        id = principal.Id,
        correlativo,
        montoLetras,
        invoiceId = principal.FacturaId,
        invoiceNumber = principal.NumFactura,
        customerId = principal.CodCliente,
        customerName = principal.CodCliente,
        amount = todos.Sum(c => c.Monto),
        paymentMethod = principal.MetodoPago.ToString().ToLowerInvariant(),
        reference = principal.Referencia,
        receiptFileName = principal.ComprobanteUrl,
        signatureDataUrl = principal.FirmaUrl,
        date = principal.CreatedAt,
        status = principal.Status.ToString().ToLowerInvariant(),
        itemsCount = todos.Count
    };

    private static string? FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x))?.Trim();

    private static bool IsSafeEvidenceReference(string value)
    {
        var trimmed = value.Trim();
        if (trimmed.Length == 0 || trimmed.Length > 500) return false;
        if (trimmed.Contains("..", StringComparison.Ordinal) || trimmed.StartsWith("\\\\", StringComparison.Ordinal))
            return false;
        if (trimmed.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            return false;
        return true;
    }

    private static (PaymentMethod Method, string Label)? ParsePaymentMethodWithLabel(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return (PaymentMethod.Transferencia, "Remesa");
        return value.Trim().ToLowerInvariant() switch
        {
            "efectivo" or "cash" or "1" => (PaymentMethod.Efectivo, "Efectivo"),
            "transferencia" or "transfer" or "remesa" or "2" => (PaymentMethod.Transferencia, "Remesa"),
            "cheque" or "check" or "3" => (PaymentMethod.Cheque, "Cheque"),
            "tarjeta" or "card" or "4" => (PaymentMethod.Transferencia, "Tarjeta"),
            _ => null
        };
    }
}

public sealed class RegistrarCobroFacturaItem
{
    public Guid? FacturaId { get; set; }
    public Guid? InvoiceId { get; set; }
    public string? NumFactura { get; set; }
    public string? InvoiceNumber { get; set; }
    public decimal MontoAbono { get; set; }
}

public sealed class RegistrarCobroPagoItem
{
    public string? Tipo { get; set; }
    public string? Method { get; set; }
    public string? Banco { get; set; }
    public string? Bank { get; set; }
    public string? MarcaTarjeta { get; set; }
    public string? CardBrand { get; set; }
    public string? Referencia { get; set; }
    public string? Reference { get; set; }
    public decimal Monto { get; set; }
}

public sealed class RegistrarCobroRequest
{
    public Guid? Id { get; set; }
    public Guid? FacturaId { get; set; }
    public Guid? InvoiceId { get; set; }
    public string? NumFactura { get; set; }
    public string? InvoiceNumber { get; set; }
    public string? CodCliente { get; set; }
    public string? CustomerId { get; set; }
    public string? CustomerName { get; set; }
    public string? CodVendedor { get; set; }
    public decimal? Monto { get; set; }
    public decimal? Amount { get; set; }
    public string? MetodoPago { get; set; }
    public string? PaymentMethod { get; set; }
    public string? Banco { get; set; }
    public string? Bank { get; set; }
    public string? Referencia { get; set; }
    public string? Reference { get; set; }
    public string? ComprobanteUrl { get; set; }
    public string? ReceiptFileName { get; set; }
    public string? ReceiptContentBase64 { get; set; }
    public string? FirmaUrl { get; set; }
    public string? FirmaCliente { get; set; }
    public string? SignatureDataUrl { get; set; }
    public string? FirmaVendedor { get; set; }
    public string? SellerSignatureDataUrl { get; set; }
    public string? Latitud { get; set; }
    public string? Latitude { get; set; }
    public string? Longitud { get; set; }
    public string? Longitude { get; set; }
    public string? Observaciones { get; set; }
    public string? Notas { get; set; }
    public string? Correo { get; set; }
    public string? Email { get; set; }
    public List<RegistrarCobroFacturaItem>? Facturas { get; set; }
    public List<RegistrarCobroPagoItem>? Pagos { get; set; }
}

public sealed class ActualizarCobroEstadoRequest
{
    public string Status { get; set; } = string.Empty;
}
