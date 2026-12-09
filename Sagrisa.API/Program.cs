using System.Security.Claims;
using System.Text;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using Sagrisa.API.Middlewares;
using Sagrisa.API.Workers;
using Sagrisa.Application.Interfaces.Services;
using Sagrisa.Infrastructure;
using Sagrisa.API.Health;
using Sagrisa.Infrastructure.Configuration;
using Sagrisa.Infrastructure.Services;

var builder = WebApplication.CreateBuilder(args);

// 1. Inyeccion de dependencias de Infrastructure (Repositorios, Seguridad, Servicios de Negocio)
builder.Services.AddInfrastructure(builder.Configuration);
builder.Services.AddHttpClient<IGraphEmailSender, MicrosoftGraphEmailSender>(client =>
{
    client.Timeout = TimeSpan.FromSeconds(30);
});
builder.Services.AddHostedService<CorreosPendientesBackgroundService>();

// 2. Configuracion de Controladores y formateo JSON
builder.Services.AddControllers();

// 3. Configuracion de Autenticacion JWT
var jwtSection = builder.Configuration.GetSection(JwtSettings.SectionName);
var jwtSettings = jwtSection.Get<JwtSettings>() ?? new JwtSettings();
var databaseProvider = builder.Configuration["Database:Provider"] ?? "SqlServer";
if (!builder.Environment.IsDevelopment())
{
    if (string.IsNullOrWhiteSpace(jwtSettings.SecretKey) || jwtSettings.SecretKey.Length < 32)
        throw new InvalidOperationException("JwtSettings:SecretKey debe configurarse fuera de Development y tener al menos 32 caracteres.");
    if (string.IsNullOrWhiteSpace(jwtSettings.Issuer) || string.IsNullOrWhiteSpace(jwtSettings.Audience))
        throw new InvalidOperationException("JwtSettings:Issuer y JwtSettings:Audience son obligatorios fuera de Development.");
    if (string.Equals(databaseProvider, "InMemory", StringComparison.OrdinalIgnoreCase))
        throw new InvalidOperationException("La API no puede usar Database:Provider=InMemory fuera de Development.");
    if (!string.Equals(databaseProvider, "SqlServer", StringComparison.OrdinalIgnoreCase))
        throw new InvalidOperationException("Staging y Producción requieren Database:Provider=SqlServer.");
    if (string.IsNullOrWhiteSpace(builder.Configuration["PwaStorage:ConnectionString"]))
        throw new InvalidOperationException("PwaStorage:ConnectionString es obligatorio fuera de Development (Azure Table Storage o Azurite) para garantizar idempotencia distribuida y metadatos PWA.");
}
var key = Encoding.UTF8.GetBytes(jwtSettings.SecretKey);

builder.Services.AddAuthentication(options =>
{
    options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
    options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
})
.AddJwtBearer(options =>
{
    options.RequireHttpsMetadata = !builder.Environment.IsDevelopment();
    options.SaveToken = true;
    options.TokenValidationParameters = new TokenValidationParameters
    {
        ValidateIssuerSigningKey = true,
        IssuerSigningKey = new SymmetricSecurityKey(key),
        ValidateIssuer = true,
        ValidIssuer = jwtSettings.Issuer,
        ValidateAudience = true,
        ValidAudience = jwtSettings.Audience,
        ClockSkew = TimeSpan.Zero
    };
});

builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("AdminOnly", policy => policy.RequireRole("Admin", "Gerente"));
    options.AddPolicy("Ventas", policy => policy.RequireRole("Vendedor", "Supervisor", "Gerente", "Admin"));
});

// 4. Configuracion de CORS para PWA
builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
    {
        var configured = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
        if (!builder.Environment.IsDevelopment() && configured.Length == 0)
            throw new InvalidOperationException("Cors:AllowedOrigins debe configurarse en staging y producción.");
        var origins = configured.Length > 0
            ? configured
            : ["http://localhost:5173", "http://127.0.0.1:5173"];
        policy.WithOrigins(origins).AllowAnyHeader().AllowAnyMethod();
    });
});

// 5. Health check de SQL Server y Rate Limiting nativo (.NET 10).
var healthChecks = builder.Services.AddHealthChecks();
if (!string.Equals(databaseProvider, "InMemory", StringComparison.OrdinalIgnoreCase))
    healthChecks.AddCheck<DatabaseHealthCheck>("database");

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("auth", httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown-ip",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 20,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true
            }));

    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(httpContext =>
    {
        var subject = httpContext.User.FindFirstValue("sub")
            ?? httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? httpContext.User.Identity?.Name;
        var key = !string.IsNullOrWhiteSpace(subject)
            ? $"sub:{subject}"
            : $"ip:{httpContext.Connection.RemoteIpAddress?.ToString() ?? "anonymous"}";
        return RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: key,
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 240,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true
            });
    });
});

// 6. Swagger con soporte de Authorization Bearer Token
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "SAGRISA API",
        Version = "v1",
        Description = "API de Integración y Servicios Comerciales SAGRISA (PWA + SQL Server / ERP Dynamics GP)"
    });

    c.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Description = "Autenticación JWT usando el esquema Bearer. Ejemplo: 'Bearer {token}'",
        Name = "Authorization",
        In = ParameterLocation.Header,
        Type = SecuritySchemeType.ApiKey,
        Scheme = "Bearer"
    });

    c.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        {
            new OpenApiSecurityScheme
            {
                Reference = new OpenApiReference
                {
                    Type = ReferenceType.SecurityScheme,
                    Id = "Bearer"
                }
            },
            Array.Empty<string>()
        }
    });
});

var app = builder.Build();

// 7. Manejo de encabezados proxy del hosting de la API.
app.UseForwardedHeaders(new ForwardedHeadersOptions
{
    ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto
});

// 8. Middleware global de captura de excepciones y encabezados de seguridad HTTP
app.UseMiddleware<ExceptionMiddleware>();
app.Use(async (context, next) =>
{
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["X-Frame-Options"] = "DENY";
    context.Response.Headers["Referrer-Policy"] = "no-referrer";
    context.Response.Headers["Content-Security-Policy"] = "default-src 'none'; frame-ancestors 'none'";
    await next();
});

// 9. Documentacion OpenAPI / Swagger solo en Development o cuando Swagger:Enabled=true
if (app.Environment.IsDevelopment() || builder.Configuration.GetValue<bool>("Swagger:Enabled"))
{
    app.UseSwagger();
    app.UseSwaggerUI(c =>
    {
        c.SwaggerEndpoint("/swagger/v1/swagger.json", "SAGRISA API v1");
        c.RoutePrefix = string.Empty;
    });
}

// 10. CORS, Autenticacion, Rate Limiting (por claim sub tras autenticar) y Autorizacion
app.UseCors();
app.UseAuthentication();
app.UseRateLimiter();
app.UseAuthorization();

// 11. Health Check Endpoint
app.MapHealthChecks("/health");

// 12. Mapeo de Controladores
app.MapControllers();

app.Run();
