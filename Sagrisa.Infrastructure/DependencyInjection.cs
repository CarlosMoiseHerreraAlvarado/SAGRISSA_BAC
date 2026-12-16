using Azure.Core;
using Azure.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Graph;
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
using Sagrisa.Infrastructure.Services.Microsoft365;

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

            var microsoft365Section = configuration.GetSection(Microsoft365Options.SectionName);
            services.AddOptions<Microsoft365Options>()
                .Bind(microsoft365Section)
                .Validate(options => !options.Graph.Enabled ||
                    (!string.IsNullOrWhiteSpace(options.Graph.TenantId) &&
                     !string.IsNullOrWhiteSpace(options.Graph.ClientId) &&
                     !string.IsNullOrWhiteSpace(options.Graph.ClientSecret)),
                    "Microsoft365:Graph requiere TenantId, ClientId y ClientSecret cuando está habilitado.")
                .Validate(options => !options.Graph.Enabled ||
                    Microsoft365Options.IsValidRequestTimeout(options.Graph.RequestTimeout),
                    "Microsoft365:Graph:RequestTimeout debe ser mayor que cero y no superar 10 minutos.")
                .Validate(options => !options.Outlook.Enabled ||
                    (options.Graph.Enabled && !string.IsNullOrWhiteSpace(options.Outlook.SenderUserId)),
                    "Microsoft365:Outlook requiere Graph habilitado y SenderUserId.")
                .Validate(options => !options.SharePoint.Enabled ||
                    (options.Graph.Enabled &&
                     !string.IsNullOrWhiteSpace(options.SharePoint.DriveId) &&
                     options.SharePoint.MaximumSimpleUploadSizeBytes > 0 &&
                     options.SharePoint.MaximumSimpleUploadSizeBytes <= Microsoft365Options.GraphSimpleUploadMaximumSizeBytes),
                    "Microsoft365:SharePoint requiere Graph, DriveId y un máximo de carga simple entre 1 y 250 MB.")
                .Validate(options => !options.TeamsWorkflow.Enabled ||
                    (options.TeamsWorkflow.IsAllowedWorkflowUrl(options.TeamsWorkflow.WorkflowUrl) &&
                     Microsoft365Options.IsValidRequestTimeout(options.TeamsWorkflow.RequestTimeout)),
                    "Microsoft365:TeamsWorkflow requiere una URL HTTPS en AllowedHosts y un timeout válido cuando está habilitado.")
                .ValidateOnStart();

            var microsoft365Options = new Microsoft365Options();
            microsoft365Section.Bind(microsoft365Options);

            if (microsoft365Options.Graph.Enabled)
            {
                services.AddSingleton<TokenCredential>(provider =>
                {
                    var graphOptions = provider.GetRequiredService<IOptions<Microsoft365Options>>().Value.Graph;
                    return new ClientSecretCredential(
                        graphOptions.TenantId,
                        graphOptions.ClientId,
                        graphOptions.ClientSecret);
                });
                services.AddSingleton<HttpClient>(_ =>
                {
                    var httpClient = Microsoft365GraphHttpClientFactory.Create();
                    httpClient.Timeout = Timeout.InfiniteTimeSpan;
                    return httpClient;
                });
                services.AddSingleton(provider => new GraphServiceClient(
                    provider.GetRequiredService<HttpClient>(),
                    provider.GetRequiredService<TokenCredential>(),
                    ["https://graph.microsoft.com/.default"]));
            }

            if (microsoft365Options.Graph.Enabled && microsoft365Options.Outlook.Enabled)
            {
                services.AddScoped<IOutlookEmailSender, GraphOutlookEmailSender>();
            }

            if (microsoft365Options.Graph.Enabled && microsoft365Options.SharePoint.Enabled)
            {
                services.AddScoped<ISharePointDocumentStore, GraphSharePointDocumentStore>();
            }

            if (microsoft365Options.TeamsWorkflow.Enabled)
            {
                services.AddSingleton<ITeamsWorkflowNotifier>(provider =>
                {
                    var handler = new SocketsHttpHandler
                    {
                        AllowAutoRedirect = false,
                        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
                    };
                    var httpClient = new HttpClient(handler, disposeHandler: true);
                    httpClient.Timeout = Timeout.InfiniteTimeSpan;
                    return new TeamsWorkflowNotifier(
                        httpClient,
                        provider.GetRequiredService<IOptions<Microsoft365Options>>());
                });
            }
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

                services.AddScoped<ICobroEmailNotifier, CobroEmailNotifier>();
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
