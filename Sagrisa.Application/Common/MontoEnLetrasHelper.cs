using System.Globalization;

namespace Sagrisa.Application.Common;

/// <summary>
/// Converts a decimal amount into Spanish words matching SAGRISA's CalenReportCobros.MontoLetras format
/// (e.g. 310.98m -> "TRESCIENTOS DIEZ CON 98/100").
/// </summary>
public static class MontoEnLetrasHelper
{
    private static readonly string[] Unidades =
    [
        "", "UN", "DOS", "TRES", "CUATRO", "CINCO", "SEIS", "SIETE", "OCHO", "NUEVE",
        "DIEZ", "ONCE", "DOCE", "TRECE", "CATORCE", "QUINCE", "DIECISEIS", "DIECISIETE", "DIECIOCHO", "DIECINUEVE",
        "VEINTE", "VEINTIUN", "VEINTIDOS", "VEINTITRES", "VEINTICUATRO", "VEINTICINCO", "VEINTISEIS", "VEINTISIETE", "VEINTIOCHO", "VEINTINUEVE"
    ];

    private static readonly string[] Decenas =
    [
        "", "DIEZ", "VEINTE", "TREINTA", "CUARENTA", "CINCUENTA", "SESENTA", "SETENTA", "OCHENTA", "NOVENTA"
    ];

    private static readonly string[] Centenas =
    [
        "", "CIENTO", "DOSCIENTOS", "TRESCIENTOS", "CUATROCIENTOS", "QUINIENTOS",
        "SEISCIENTOS", "SETECIENTOS", "OCHOCIENTOS", "NOVECIENTOS"
    ];

    public static string Convertir(decimal monto)
    {
        var positivo = Math.Max(0m, decimal.Round(monto, 2, MidpointRounding.AwayFromZero));
        var entero = (long)Math.Truncate(positivo);
        var centavos = (int)Math.Round((positivo - entero) * 100m, 0, MidpointRounding.AwayFromZero);

        var letrasEntero = entero == 0 ? "CERO" : ConvertirEntero(entero);
        if (letrasEntero.EndsWith("UN", StringComparison.Ordinal) && !letrasEntero.EndsWith("VEINTIUN", StringComparison.Ordinal))
        {
            letrasEntero += "O";
        }
        else if (letrasEntero.EndsWith("VEINTIUN", StringComparison.Ordinal))
        {
            letrasEntero = letrasEntero[..^2] + "UNO";
        }

        return $"{letrasEntero} CON {centavos.ToString("00", CultureInfo.InvariantCulture)}/100";
    }

    private static string ConvertirEntero(long n)
    {
        if (n == 0) return "";
        if (n == 100) return "CIEN";
        if (n < 30) return Unidades[n];
        if (n < 100)
        {
            var d = n / 10;
            var u = n % 10;
            return u == 0 ? Decenas[d] : $"{Decenas[d]} Y {Unidades[u]}";
        }
        if (n < 1000)
        {
            var c = n / 100;
            var resto = n % 100;
            return resto == 0 ? Centenas[c] : $"{Centenas[c]} {ConvertirEntero(resto)}";
        }
        if (n < 1_000_000)
        {
            var miles = n / 1000;
            var resto = n % 1000;
            var prefijoMiles = miles == 1 ? "MIL" : $"{ConvertirEntero(miles)} MIL";
            return resto == 0 ? prefijoMiles : $"{prefijoMiles} {ConvertirEntero(resto)}";
        }
        var millones = n / 1_000_000;
        var restoMillones = n % 1_000_000;
        var prefijoMillones = millones == 1 ? "UN MILLON" : $"{ConvertirEntero(millones)} MILLONES";
        return restoMillones == 0 ? prefijoMillones : $"{prefijoMillones} {ConvertirEntero(restoMillones)}";
    }
}
