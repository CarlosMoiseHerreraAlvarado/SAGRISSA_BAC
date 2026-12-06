using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Sagrisa.Application.Interfaces.Repositories;
using Sagrisa.Infrastructure;
using Sagrisa.Infrastructure.Persistence;

namespace Sagrisa.UnitTests.Infrastructure;

public sealed class DependencyInjectionTests
{
    [Fact]
    public void AddInfrastructure_SinProviderExplicito_UsaSqlServerPorDefecto()
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:SqlServer"] = "Server=localhost\\SQLEXPRESS;Database=Movil;Trusted_Connection=True;TrustServerCertificate=True;"
            })
            .Build();

        services.AddInfrastructure(config);
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var db = scope.ServiceProvider.GetRequiredService<SagrisaDbContext>();
        var pedidoRepo = scope.ServiceProvider.GetRequiredService<IPedidoRepository>();

        Assert.True(db.Database.IsSqlServer());
        Assert.NotNull(pedidoRepo);
    }

    [Fact]
    public void AddInfrastructure_SqlServerSinConnectionString_LanzaErrorClaro()
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Database:Provider"] = "SqlServer"
            })
            .Build();

        var ex = Assert.Throws<InvalidOperationException>(() => services.AddInfrastructure(config));
        Assert.Contains("ConnectionStrings:SqlServer", ex.Message);
    }

    [Fact]
    public void AddInfrastructure_ProviderPostgres_RechazadoPorCompleto()
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Database:Provider"] = "Postgres"
            })
            .Build();

        var ex = Assert.Throws<InvalidOperationException>(() => services.AddInfrastructure(config));
        Assert.Contains("SqlServer", ex.Message);
    }
}
