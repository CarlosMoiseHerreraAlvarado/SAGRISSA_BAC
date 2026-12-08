using Microsoft.Graph;
using Microsoft.Graph.Models;
using Microsoft.Extensions.Options;
using Microsoft.Kiota.Http.HttpClientLibrary.Middleware.Options;
using Sagrisa.Application.DTOs.Microsoft365;
using Sagrisa.Application.Interfaces.Services;
using Sagrisa.Infrastructure.Configuration;

namespace Sagrisa.Infrastructure.Services.Microsoft365;

public sealed class GraphSharePointDocumentStore(
    GraphServiceClient graphClient,
    IOptions<Microsoft365Options> options) : ISharePointDocumentStore
{
    public async Task<SharePointFileReference> UploadAsync(
        SharePointUploadRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Content);

        if (!request.Content.CanRead)
        {
            throw new ArgumentException("El contenido del archivo debe permitir lectura.", nameof(request));
        }

        // The caller owns this stream: keep it open and do not change its contents or seek it
        // until this method completes. A seekable stream is required to validate size before HTTP.
        if (!request.Content.CanSeek)
        {
            throw new ArgumentException(
                "El tamaño debe poder determinarse antes de iniciar la carga.",
                nameof(request));
        }

        if (!IsSafeRelativeItemPath(request.ItemPath))
        {
            throw new ArgumentException("La ruta debe ser relativa al drive y no contener segmentos de navegación.", nameof(request));
        }

        var settings = options.Value;
        var remainingBytes = request.Content.Length - request.Content.Position;
        if (remainingBytes < 0 || remainingBytes > settings.SharePoint.MaximumSimpleUploadSizeBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(request),
                $"El contenido excede el máximo configurado de {settings.SharePoint.MaximumSimpleUploadSizeBytes} bytes para carga simple.");
        }

        var driveId = settings.SharePoint.DriveId;
        var uploadRequest = graphClient.Drives[driveId]
            .Root
            .ItemWithPath(request.ItemPath)
            .Content
            .ToPutRequestInformation(request.Content);

        // Use Graph's server-side conflict policy so an existing document is not overwritten.
        // This operation is a simple upload; larger uploads need an approved resumable-upload policy.
        uploadRequest.URI = new Uri($"{uploadRequest.URI}?@microsoft.graph.conflictBehavior=fail");
        uploadRequest.AddRequestOptions([
            // ponytail: Disable retries only for this upload; leave the shared Graph pipeline unchanged.
            new RetryHandlerOption { ShouldRetry = static (_, _, _) => false },
            new RedirectHandlerOption { ShouldRedirect = static _ => false }
        ]);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(settings.Graph.RequestTimeout);

        DriveItem? uploadedItem;
        try
        {
            uploadedItem = await graphClient.RequestAdapter.SendAsync<DriveItem>(
                uploadRequest,
                DriveItem.CreateFromDiscriminatorValue,
                cancellationToken: timeoutCts.Token);
        }
        catch (OperationCanceledException exception)
            when (!cancellationToken.IsCancellationRequested && timeoutCts.IsCancellationRequested)
        {
            throw new TimeoutException("La carga a SharePoint superó el tiempo máximo configurado.", exception);
        }

        if (string.IsNullOrWhiteSpace(uploadedItem?.Id))
        {
            throw new InvalidOperationException("Microsoft Graph no devolvió la referencia del archivo cargado.");
        }

        return new SharePointFileReference(uploadedItem.Id, uploadedItem.WebUrl);
    }

    private static bool IsSafeRelativeItemPath(string? itemPath)
    {
        if (string.IsNullOrWhiteSpace(itemPath) || itemPath.StartsWith('/') || itemPath.Contains('\\'))
        {
            return false;
        }

        return itemPath.Split('/').All(segment => segment.Length > 0 && segment is not "." and not "..");
    }
}
