namespace Sagrisa.Application.DTOs.Microsoft365;

public sealed record OutlookEmailRequest(
    IReadOnlyCollection<string> Recipients,
    string Subject,
    string Body,
    bool IsHtml = false,
    IReadOnlyCollection<string>? BccRecipients = null);

public sealed record SharePointUploadRequest(string ItemPath, Stream Content);

public sealed record SharePointFileReference(string Id, string? WebUrl);
