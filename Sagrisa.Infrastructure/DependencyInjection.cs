using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Sagrisa.Application.Interfaces.Repositories;
using Sagrisa.Application.Interfaces.Security;
using Sagrisa.Application.Interfaces.Services;
using Sagrisa.Application.Services;
using Sagrisa.Infrastructure.Configuration;
using Sagrisa.Infrastructure.Persistence;
using Sagrisa.Infrastructure.Repositories;
using Sagrisa.Infrastructure.Repositories.SqlServer;
using Sagrisa.Infrastructure.Security;
using Sagrisa.Infrastructure.Services;

namespace Sagrisa.Infrastructure
{
    public static class DependencyInjection
    {
        public static IServiceCollection AddInfrastructure(
            this IServiceCollection services,
            IConfiguration configuration)
        {
            services.Configure<JwtSettings>(configuration.GetSection(JwtSettings.SectionName));
            services.Configure<MicrosoftGraphSettings>(configuration.GetSection(MicrosoftGraphSettings.SectionName));
            services.Configure<PwaStorageSettings>(configuration.GetSection(PwaStorageSettings.SectionName));
            var pwaStorageConn = configuration["PwaStorage:ConnectionString"];
            if (!string.IsNullOrWhiteSpace(pwaStorageConn))
            {
                services.AddSingleton<IPwaMetadataStore, AzureTablePwaMetadataStore>();
            }
            else
            {
                services.AddSingleton<IPwaMetadataStore, InMemoryPwaMetadataStore>();
            }
            services.AddScoped<CorreosPendientesProcessor>();
            var databaseProvider = configuration["Database:Provider"] ?? "SqlServer";
            if (string.Equals(databaseProvider, "InMemory", StringComparison.OrdinalIgnoreCase))
            {
                RegisterInMemoryRepositories(services);
            }
            else if (string.Equals(databaseProvider, "SqlServer", StringComparison.OrdinalIgnoreCase))
            {
                var connectionString = configuration.GetConnectionString("SqlServer");
                if (string.IsNullOrWhiteSpace(connectionString))
                {
                    throw new InvalidOperationException(
                        "Falta ConnectionStrings:SqlServer. Configure la cadena de conexión de SQL Server antes de iniciar la API.");
                }

                services.AddDbContext<SagrisaDbContext>(options =>
                    options.UseSqlServer(connectionString, sql =>
                        sql.EnableRetryOnFailure(3, TimeSpan.FromSeconds(5), null)));

                RegisterSqlServerRepositories(services);
            }
            else
            {
                throw new InvalidOperationException(
                    $"Proveedor de base de datos no soportado: '{databaseProvider}'. Solo se admite SqlServer (o InMemory para pruebas).");
            }

            services.AddSingleton<IPasswordHasher, PasswordHasher>();
            services.AddScoped<IJwtTokenGenerator, JwtTokenGenerator>();

            services.AddScoped<IAuthService, AuthService>();
            services.AddScoped<IClienteService, ClienteService>();
            services.AddScoped<IProductoService, ProductoService>();
            services.AddScoped<IPedidoService, PedidoService>();

            return services;
        }

        private static void RegisterInMemoryRepositories(IServiceCollection services)
        {
            services.AddScoped<IUsuarioRepository, UsuarioRepository>();
            services.AddScoped<IClienteRepository, ClienteRepository>();
            services.AddScoped<IProductoRepository, ProductoRepository>();
            services.AddScoped<IPedidoRepository, PedidoRepository>();
            services.AddScoped<IFacturaRepository, FacturaRepository>();
            services.AddScoped<ICobroRepository, CobroRepository>();
            services.AddScoped<IAprobacionRepository, AprobacionRepository>();
            services.AddScoped<IAuditEventRepository, AuditEventRepository>();
            services.AddScoped<IWebhookEventRepository, WebhookEventRepository>();
            services.AddScoped<IMetaRepository, EmptyMetaRepository>();
        }

        private static void RegisterSqlServerRepositories(IServiceCollection services)
        {
            services.AddScoped<IUsuarioRepository, SqlServerUsuarioRepository>();
            services.AddScoped<IClienteRepository, SqlServerClienteRepository>();
            services.AddScoped<IProductoRepository, SqlServerProductoRepository>();
            services.AddScoped<IPedidoRepository, SqlServerPedidoRepository>();
            services.AddScoped<IFacturaRepository, SqlServerFacturaRepository>();
            services.AddScoped<ICobroRepository, SqlServerCobroRepository>();
            services.AddScoped<IAprobacionRepository, SqlServerAprobacionRepository>();
            services.AddScoped<IAuditEventRepository, SqlServerAuditEventRepository>();
            services.AddScoped<IWebhookEventRepository, SqlServerWebhookEventRepository>();
            services.AddScoped<IMetaRepository, SqlServerMetaRepository>();
        }
    }
}
