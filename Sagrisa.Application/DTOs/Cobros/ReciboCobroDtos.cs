using Sagrisa.Domain.Entities;
using Sagrisa.Domain.Enums;

namespace Sagrisa.Application.DTOs.Cobros;

public sealed record CalenFacturaLineaCommand(
    GuidCobroPair CobroItem,
    string NumFactura,
    decimal SaldoInicial,
    decimal MontoAbono,
    decimal SaldoFinal,
    string TipoPagoNombre,
    string? Banco,
    string Identificador,
    decimal? TechoSaldoBruto = null);

public sealed record GuidCobroPair(
    Guid CobroId,
    Guid FacturaId,
    decimal Monto,
    PaymentMethod MetodoPago,
    string? Referencia);

public sealed record CalenEvidenciaCommand(
    string RutaEvidencia,
    string IdentificadorPago);

public sealed record CalenReciboCommand(
    Guid IdempotencyId,
    string CodCliente,
    string NombreCliente,
    string CodVendedor,
    decimal MontoTotal,
    string MontoLetras,
    string? Observaciones,
    string? Correo,
    string? Latitud,
    string? Longitud,
    byte[]? FirmaClienteBytes,
    byte[]? FirmaVendedorBytes,
    string? ComprobanteRutaPrincipal,
    string? FirmaDataUrlPrincipal,
    IReadOnlyList<CalenFacturaLineaCommand> Lineas,
    IReadOnlyList<CalenEvidenciaCommand> Evidencias,
    string? Pais = null,
    string? CorreoDestinoNotificacion = null);

public sealed record CalenReciboResult(
    string Correlativo,
    bool IsDuplicate,
    IReadOnlyList<Cobro> Cobros);

public sealed class CobroEnProcesoException(string message) : InvalidOperationException(message);

public sealed class CobroSaldoInsuficienteException(string message) : InvalidOperationException(message);
