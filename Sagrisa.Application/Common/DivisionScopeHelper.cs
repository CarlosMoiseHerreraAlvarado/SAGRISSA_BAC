using System.Globalization;
using System.Text;
using Sagrisa.Domain.Entities;

namespace Sagrisa.Application.Common;

/// <summary>
/// Centralizes role and divisional scope rules so Admin/Director keep global read visibility
/// while Gerente is strictly scoped to their assigned division (fail-closed if unassigned).
/// </summary>
public static class DivisionScopeHelper
{
    public static bool IsGlobalPrivileged(string? role) =>
        string.Equals(role, "Admin", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(role, "Director", StringComparison.OrdinalIgnoreCase);

    public static bool IsDivisionManager(string? role) =>
        string.Equals(role, "Gerente", StringComparison.OrdinalIgnoreCase);

    public static bool IsSupervisor(string? role) =>
        string.Equals(role, "Supervisor", StringComparison.OrdinalIgnoreCase);

    public static bool IsSeller(string? role) =>
        string.Equals(role, "Vendedor", StringComparison.OrdinalIgnoreCase);

    public static bool IsCustomer(string? role) =>
        string.Equals(role, "Cliente", StringComparison.OrdinalIgnoreCase);

    public static bool MatchAreaOrDivision(string? userDivision, string? requestedArea)
    {
        if (string.IsNullOrWhiteSpace(requestedArea) ||
            string.Equals(requestedArea, "all", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(requestedArea, "todas", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(userDivision))
        {
            return false;
        }

        var d = NormalizeDivision(userDivision);
        var a = NormalizeDivision(requestedArea);

        if (a is "a" or "agr" or "agricola")
            return d.Contains("agri") || d == "a" || d == "agr";
        if (a is "v" or "vet" or "veterinaria")
            return d.Contains("vet") || d == "v" || d == "vet";
        if (a is "i" or "ind" or "industrial")
            return d.Contains("ind") || d == "i" || d == "ind";
        if (a is "t" or "tal" or "taller" or "talleres")
            return d.Contains("tal") || d == "t" || d == "tal";
        if (a is "p" or "pro" or "proyectos")
            return d.Contains("pro") || d == "p" || d == "pro";

        return d.Contains(a) || a.Contains(d);
    }

    private static string NormalizeDivision(string value)
    {
        var decomposed = value.Trim().ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (var ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
            {
                sb.Append(ch);
            }
        }
        return sb.ToString().Normalize(NormalizationForm.FormC);
    }

    public static HashSet<string> GetManagerSellerCodes(
        IEnumerable<Usuario> users,
        string? division,
        string? managerDui)
    {
        var hasDivision = !string.IsNullOrWhiteSpace(division);
        var hasManagerDui = !string.IsNullOrWhiteSpace(managerDui);
        if (!hasDivision && !hasManagerDui)
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        return users
            .Where(u =>
                (hasDivision && MatchAreaOrDivision(u.Division, division)) ||
                (hasManagerDui && string.Equals(u.GerenciadoPor, managerDui, StringComparison.OrdinalIgnoreCase)))
            .Select(u => u.CodVendedor)
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Cast<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    public static HashSet<string> GetSupervisorSellerCodes(IEnumerable<Usuario> users, string? supervisorDui)
    {
        if (string.IsNullOrWhiteSpace(supervisorDui))
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        return users
            .Where(u =>
                string.Equals(u.SupervisadoPor, supervisorDui, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(u.GerenciadoPor, supervisorDui, StringComparison.OrdinalIgnoreCase))
            .Select(u => u.CodVendedor)
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Cast<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }
}
