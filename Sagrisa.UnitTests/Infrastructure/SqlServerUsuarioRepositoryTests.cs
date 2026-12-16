using Sagrisa.Infrastructure.Repositories.SqlServer;
using Xunit;

namespace Sagrisa.UnitTests.Infrastructure;

public sealed class SqlServerUsuarioRepositoryTests
{
    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(false, false, true)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    public void BuildNativeClientSelectSql_NuncaReferenciaDboClientesYEnrutaPorPaisSegunDisponibilidad(
        bool hasSv,
        bool hasGt,
        bool filterByIdentifier)
    {
        var sql = SqlServerUsuarioRepository.BuildNativeClientSelectSql(hasSv, hasGt, filterByIdentifier);

        Assert.DoesNotContain("dbo.clientes ", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("dbo.TClientes", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("FROM dbo.WS_Cliente w", sql);
        Assert.Contains("w.Billing_Name", sql);

        if (hasSv)
        {
            Assert.Contains("LEFT JOIN dbo.ClientesSV sv", sql);
            Assert.Contains("NOT LIKE 'GT%'", sql);
            Assert.Contains("sv.NomCliente", sql);
        }
        else
        {
            Assert.DoesNotContain("dbo.ClientesSV", sql);
        }

        if (hasGt)
        {
            Assert.Contains("LEFT JOIN dbo.ClientesGT gt", sql);
            Assert.Contains("LIKE 'GT%'", sql);
            Assert.Contains("gt.NomCliente", sql);
        }
        else
        {
            Assert.DoesNotContain("dbo.ClientesGT", sql);
        }

        if (filterByIdentifier)
        {
            Assert.Contains("TOP 1", sql);
            Assert.Contains("@id", sql);
        }
        else
        {
            Assert.DoesNotContain("TOP 1", sql);
            Assert.DoesNotContain("@id", sql);
        }
    }

    [Fact]
    public void BuildNativeClientSelectSql_SoportaVistasNativasClientesSvYGt()
    {
        var sql = SqlServerUsuarioRepository.BuildNativeClientSelectSql("dbo.ClientesSV", "dbo.ClientesGT", filterByIdentifier: true);

        Assert.Contains("LEFT JOIN dbo.ClientesSV sv", sql);
        Assert.Contains("LEFT JOIN dbo.ClientesGT gt", sql);
        Assert.DoesNotContain("dbo.TClientes", sql);
        Assert.Contains("FROM dbo.WS_Cliente w", sql);
    }
}
