using System.Reflection;
using Microsoft.AspNetCore.Authorization;
using Sagrisa.API.Controllers;

namespace Sagrisa.UnitTests.Controllers;

/// <summary>
/// Verifica por reflexión la matriz de autorización por rol.
/// Los atributos [Authorize] no se ejecutan al invocar el método directamente,
/// así que esta es la forma determinista de cubrir el contrato de acceso.
/// </summary>
public sealed class RoleAuthorizationTests
{
    private const string Promotor = "Promotor";

    [Fact]
    public void Promotor_PuedeConsultarCatalogo()
    {
        Assert.True(CanAccess<ProductosController>("ObtenerPaginado", Promotor));
        Assert.True(CanAccess<ProductosController>("ObtenerPorCodigo", Promotor));
    }

    [Fact]
    public void Promotor_NoPuedeEscribirCatalogo()
    {
        Assert.False(CanAccess<ProductosController>("Crear", Promotor));
        Assert.False(CanAccess<ProductosController>("Actualizar", Promotor));
    }

    [Fact]
    public void Promotor_NoPuedeVerClientesCobrosFacturasNiCartera()
    {
        Assert.False(CanAccess<ClientesController>("ObtenerPaginado", Promotor));
        Assert.False(CanAccess<CobrosController>("Obtener", Promotor));
        Assert.False(CanAccess<CobrosController>("Registrar", Promotor));
        Assert.False(CanAccess<FacturasController>("Obtener", Promotor));
        Assert.False(CanAccess<AccountsController>("ObtenerResumen", Promotor));
    }

    [Fact]
    public void Promotor_NoPuedeVerNiCrearPedidos()
    {
        Assert.False(CanAccess<PedidosController>("ObtenerPaginado", Promotor));
        Assert.False(CanAccess<PedidosController>("CrearPedido", Promotor));
        Assert.False(CanAccess<PedidosController>("ObtenerPorNumero", Promotor));
    }

    [Fact]
    public void Promotor_NoPuedeVerAprobacionesMetasNiUsuarios()
    {
        Assert.False(CanAccess<ManagementController>("Approvals", Promotor));
        Assert.False(CanAccess<ManagementController>("ApprovalDecision", Promotor));
        Assert.False(CanAccess<ManagementController>("Goals", Promotor));
        Assert.False(CanAccessType<UsuariosController>(Promotor));
    }

    [Fact]
    public void DirectorYSupervisor_NoDecidenAprobaciones()
    {
        // Acuerdo de negocio: solo Gerente/Admin autorizan.
        Assert.False(CanAccess<ManagementController>("ApprovalDecision", "Director"));
        Assert.False(CanAccess<ManagementController>("ApprovalDecision", "Supervisor"));
        Assert.True(CanAccess<ManagementController>("ApprovalDecision", "Gerente"));
        Assert.True(CanAccess<ManagementController>("ApprovalDecision", "Admin"));
    }

    [Fact]
    public void Aprobaciones_SoloLecturaParaSupervisorYSinAccesoParaDirector()
    {
        // Criterio acordado con Carlos: Director no ve la cola; Supervisor solo lectura.
        Assert.False(CanAccess<ManagementController>("Approvals", "Director"));
        Assert.True(CanAccess<ManagementController>("Approvals", "Supervisor"));
        Assert.True(CanAccess<ManagementController>("Approvals", "Gerente"));
    }

    [Fact]
    public void VendedorYCliente_NoAccedenAprobaciones()
    {
        Assert.False(CanAccess<ManagementController>("Approvals", "Vendedor"));
        Assert.False(CanAccess<ManagementController>("Approvals", "Cliente"));
        Assert.False(CanAccess<ManagementController>("ApprovalDecision", "Vendedor"));
    }

    private static bool CanAccess<TController>(string methodName, string role)
    {
        var type = typeof(TController);
        if (type.IsDefined(typeof(AllowAnonymousAttribute), inherit: true)) return true;

        var method = type.GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Single(m => m.Name == methodName);
        if (method.IsDefined(typeof(AllowAnonymousAttribute), inherit: true)) return true;

        return Allows(
            type.GetCustomAttributes<AuthorizeAttribute>(inherit: true)
                .Concat(method.GetCustomAttributes<AuthorizeAttribute>(inherit: true)),
            role);
    }

    private static bool CanAccessType<TController>(string role)
    {
        var type = typeof(TController);
        if (type.IsDefined(typeof(AllowAnonymousAttribute), inherit: true)) return true;

        return Allows(type.GetCustomAttributes<AuthorizeAttribute>(inherit: true), role);
    }

    private static bool Allows(IEnumerable<AuthorizeAttribute> attributes, string role)
    {
        foreach (var attribute in attributes)
        {
            // Sin Roles = cualquier usuario autenticado; no restringe.
            if (string.IsNullOrWhiteSpace(attribute.Roles)) continue;

            var roles = attribute.Roles.Split(
                ',',
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            // Varios [Authorize] se combinan con AND: el rol debe estar en todos.
            if (!roles.Contains(role, StringComparer.OrdinalIgnoreCase)) return false;
        }

        return true;
    }
}
