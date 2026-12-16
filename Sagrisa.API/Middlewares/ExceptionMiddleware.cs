using System.Net;
using System.Text.Json;
using Sagrisa.Application.DTOs.Cobros;
using Sagrisa.Domain.Common;

namespace Sagrisa.API.Middlewares
{
    public class ExceptionMiddleware
    {
        private readonly RequestDelegate _next;
        private readonly ILogger<ExceptionMiddleware> _logger;
        private readonly IHostEnvironment _environment;

        public ExceptionMiddleware(RequestDelegate next, ILogger<ExceptionMiddleware> logger, IHostEnvironment environment)
        {
            _next = next;
            _logger = logger;
            _environment = environment;
        }

        public async Task InvokeAsync(HttpContext context)
        {
            try
            {
                await _next(context);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Excepción no controlada en {Method} (TraceId={TraceId})",
                    context.Request.Method, context.TraceIdentifier);

                await HandleExceptionAsync(context, ex, _environment.IsDevelopment());
            }
        }

        private static async Task HandleExceptionAsync(HttpContext context, Exception ex, bool isDevelopment)
        {
            context.Response.ContentType = "application/json";

            var (statusCode, mensaje) = ex switch
            {
                CobroSaldoInsuficienteException => (HttpStatusCode.BadRequest, ex.Message),
                CobroEnProcesoException => (HttpStatusCode.Conflict, ex.Message),
                ArgumentException => (HttpStatusCode.BadRequest, ex.Message),
                KeyNotFoundException => (HttpStatusCode.NotFound, ex.Message),
                UnauthorizedAccessException => (HttpStatusCode.Unauthorized, "Acceso no autorizado."),
                _ => (HttpStatusCode.InternalServerError, "Ha ocurrido un error interno en el servidor. Por favor intente más tarde.")
            };

            context.Response.StatusCode = (int)statusCode;

            List<string> errors = isDevelopment || statusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.Conflict
                ? [ex.Message]
                : [$"TraceId: {context.TraceIdentifier}"];

            var response = ApiResponse.Fail(mensaje, errors);

            var json = JsonSerializer.Serialize(response, new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                WriteIndented = false
            });

            await context.Response.WriteAsync(json);
        }
    }
}
