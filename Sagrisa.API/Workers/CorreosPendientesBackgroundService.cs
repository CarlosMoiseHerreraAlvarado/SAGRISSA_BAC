using Microsoft.Extensions.Options;
using Sagrisa.Infrastructure.Configuration;
using Sagrisa.Infrastructure.Services;

namespace Sagrisa.API.Workers;

/// <summary>
/// Worker en segundo plano que reemplaza SAG.ProcesarCorreosPendientes (sp_send_dbmail)
/// procesando dbo.CorreosPendientes en SQL Server y enviando notificaciones vía Microsoft Graph
/// desde el remitente institucional iabot@sagrisa.com.
/// </summary>
public sealed class CorreosPendientesBackgroundService(
    IServiceScopeFactory scopeFactory,
    IOptions<MicrosoftGraphSettings> options,
    IOptions<Microsoft365Options> m365Options,
    ILogger<CorreosPendientesBackgroundService> logger) : BackgroundService
{
    private readonly MicrosoftGraphSettings _settings = options.Value;
    private readonly Microsoft365Options _m365 = m365Options.Value;

    public static bool HasActiveEmailCredentials(MicrosoftGraphSettings graph, Microsoft365Options m365) =>
        graph.HasCredentials || (m365.Graph.Enabled && m365.Outlook.Enabled);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_settings.Enabled)
        {
            logger.LogInformation("Worker de Microsoft Graph (CorreosPendientes) deshabilitado por configuración (MicrosoftGraph:Enabled=false).");
            return;
        }

        if (!HasActiveEmailCredentials(_settings, _m365))
        {
            logger.LogWarning("MicrosoftGraph:Enabled=true pero faltan credenciales (MicrosoftGraph o Microsoft365:Graph+Outlook). Worker en espera.");
            return;
        }

        var activeSender = !string.IsNullOrWhiteSpace(_m365.Outlook.SenderUserId) && _m365.Graph.Enabled && _m365.Outlook.Enabled
            ? _m365.Outlook.SenderUserId
            : _settings.SenderEmail;
        var interval = TimeSpan.FromSeconds(Math.Max(10, _settings.PollIntervalSeconds));
        logger.LogInformation(
            "Worker de Microsoft Graph iniciado. Remitente={Sender} Paises={Countries} Intervalo={Seconds}s",
            activeSender,
            string.Join(",", _settings.EnabledCountries ?? []),
            interval.TotalSeconds);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                var processor = scope.ServiceProvider.GetRequiredService<CorreosPendientesProcessor>();
                var result = await processor.ProcessPendingBatchAsync(stoppingToken);

                if (result.ProcessedCount > 0 || result.ErrorCount > 0)
                {
                    logger.LogInformation(
                        "Lote CorreosPendientes procesado: Procesados={Processed} Enviados={Sent} OmitidosPais={Skipped} Errores={Errors}",
                        result.ProcessedCount,
                        result.SentCount,
                        result.SkippedCountryCount,
                        result.ErrorCount);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error inesperado en el ciclo de CorreosPendientesBackgroundService.");
            }

            try
            {
                await Task.Delay(interval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}
