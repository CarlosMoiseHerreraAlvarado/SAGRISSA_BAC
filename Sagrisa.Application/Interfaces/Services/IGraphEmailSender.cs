namespace Sagrisa.Application.Interfaces.Services;

public interface IGraphEmailSender
{
    Task SendHtmlEmailAsync(
        string toEmail,
        IReadOnlyCollection<string> bccEmails,
        string subject,
        string htmlBody,
        CancellationToken cancellationToken = default);
}
