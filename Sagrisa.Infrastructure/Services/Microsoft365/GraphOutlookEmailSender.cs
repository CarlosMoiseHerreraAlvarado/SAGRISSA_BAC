using System.Net.Mail;
using Microsoft.Graph;
using Microsoft.Graph.Models;
using Microsoft.Extensions.Options;
using Microsoft.Kiota.Http.HttpClientLibrary.Middleware.Options;
using Sagrisa.Application.DTOs.Microsoft365;
using Sagrisa.Application.Interfaces.Services;
using Sagrisa.Infrastructure.Configuration;

namespace Sagrisa.Infrastructure.Services.Microsoft365;

public sealed class GraphOutlookEmailSender(
    GraphServiceClient graphClient,
    IOptions<Microsoft365Options> options) : IOutlookEmailSender
{
    public async Task SendAsync(OutlookEmailRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Recipients);

        if (request.Recipients.Count == 0 || request.Recipients.Any(address =>
                string.IsNullOrWhiteSpace(address) ||
                !MailAddress.TryCreate(address, out var parsedAddress) ||
                !string.Equals(parsedAddress.Address, address, StringComparison.OrdinalIgnoreCase)))
        {
            throw new ArgumentException("Debe indicarse al menos un destinatario válido.", nameof(request));
        }

        if (string.IsNullOrWhiteSpace(request.Subject))
        {
            throw new ArgumentException("El asunto del correo es obligatorio.", nameof(request));
        }

        if (request.Body is null)
        {
            throw new ArgumentException("El contenido del correo no puede ser nulo.", nameof(request));
        }

        var senderUserId = options.Value.Outlook.SenderUserId;
        var message = new Message
        {
            Subject = request.Subject,
            Body = new ItemBody
            {
                ContentType = request.IsHtml ? BodyType.Html : BodyType.Text,
                Content = request.Body
            },
            ToRecipients = request.Recipients
                .Select(address => new Recipient
                {
                    EmailAddress = new EmailAddress { Address = address }
                })
                .ToList(),
            BccRecipients = request.BccRecipients is { Count: > 0 }
                ? request.BccRecipients
                    .Where(address => !string.IsNullOrWhiteSpace(address) && MailAddress.TryCreate(address.Trim(), out _))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Select(address => new Recipient
                    {
                        EmailAddress = new EmailAddress { Address = address.Trim() }
                    })
                    .ToList()
                : null
        };

        var requestTimeout = options.Value.Graph.RequestTimeout;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(requestTimeout);

        try
        {
            await graphClient.Users[senderUserId].SendMail.PostAsync(
                new()
                {
                    Message = message
                },
                requestConfiguration: configuration =>
                {
                    configuration.Options.Add(new RetryHandlerOption
                    {
                        // Sending mail is not safely repeatable after an ambiguous response.
                        ShouldRetry = static (_, _, _) => false
                    });
                    configuration.Options.Add(new RedirectHandlerOption
                    {
                        ShouldRedirect = static _ => false
                    });
                },
                cancellationToken: timeoutCts.Token);
        }
        catch (OperationCanceledException exception)
            when (!cancellationToken.IsCancellationRequested && timeoutCts.IsCancellationRequested)
        {
            throw new TimeoutException("El envío de correo superó el tiempo máximo configurado.", exception);
        }
    }
}
