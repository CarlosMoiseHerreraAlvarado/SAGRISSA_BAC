using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Sagrisa.Application.Interfaces.Services;
using Sagrisa.Infrastructure.Configuration;

namespace Sagrisa.Infrastructure.Services.Microsoft365;

public sealed class TeamsWorkflowNotifier(
    HttpClient httpClient,
    IOptions<Microsoft365Options> options) : ITeamsWorkflowNotifier, IDisposable
{
    public async Task NotifyAsync(JsonElement payload, CancellationToken cancellationToken = default)
    {
        if (payload.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            throw new ArgumentException("El contenido de la notificación es obligatorio.", nameof(payload));
        }

        var settings = options.Value.TeamsWorkflow;
        if (!settings.IsAllowedWorkflowUrl(settings.WorkflowUrl))
        {
            throw new InvalidOperationException("La URL configurada para Teams no pertenece a un host HTTPS permitido.");
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(settings.RequestTimeout);

        try
        {
            using var response = await httpClient.PostAsJsonAsync(
                settings.WorkflowUrl,
                payload,
                timeoutCts.Token);
            response.EnsureSuccessStatusCode();
        }
        catch (OperationCanceledException exception)
            when (!cancellationToken.IsCancellationRequested && timeoutCts.IsCancellationRequested)
        {
            throw new TimeoutException("La notificación a Teams superó el tiempo máximo configurado.", exception);
        }
    }

    public void Dispose() => httpClient.Dispose();
}
