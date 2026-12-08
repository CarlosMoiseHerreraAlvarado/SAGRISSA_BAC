using System.Text.Json;
using Sagrisa.Application.DTOs.Microsoft365;

namespace Sagrisa.Application.Interfaces.Services;

public interface IOutlookEmailSender
{
    Task SendAsync(OutlookEmailRequest request, CancellationToken cancellationToken = default);
}

public interface ISharePointDocumentStore
{
    Task<SharePointFileReference> UploadAsync(
        SharePointUploadRequest request,
        CancellationToken cancellationToken = default);
}

public interface ITeamsWorkflowNotifier
{
    Task NotifyAsync(JsonElement payload, CancellationToken cancellationToken = default);
}
