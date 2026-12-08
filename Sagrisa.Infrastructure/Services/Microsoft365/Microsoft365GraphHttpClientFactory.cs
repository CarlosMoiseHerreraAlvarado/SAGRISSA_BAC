using System.Net;
using Microsoft.Graph;
using Microsoft.Kiota.Abstractions;
using Microsoft.Kiota.Http.HttpClientLibrary.Middleware;
using Microsoft.Kiota.Http.HttpClientLibrary.Middleware.Options;

namespace Sagrisa.Infrastructure.Services.Microsoft365;

public static class Microsoft365GraphHttpClientFactory
{
    public static HttpClient Create(HttpMessageHandler? finalHandler = null)
    {
        var options = new GraphClientOptions();
        var handlers = GraphClientFactory.CreateDefaultHandlers(options).ToList();
        var redirectHandlerIndex = handlers.FindIndex(handler => handler is RedirectHandler);

        if (redirectHandlerIndex < 0)
        {
            throw new InvalidOperationException("No se encontró el RedirectHandler predeterminado de Microsoft Graph.");
        }

        // This must be immediately inside RedirectHandler: it sees the raw response before redirects are followed.
        handlers.Insert(redirectHandlerIndex + 1, new RedirectResponseGuardHandler());
        return GraphClientFactory.Create(handlers, finalHandler: finalHandler);
    }

    private sealed class RedirectResponseGuardHandler : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var statusCode = (int)response.StatusCode;

            if (statusCode is < 300 or >= 400 || !IsRedirectDisabledForRequest(request, response))
            {
                return response;
            }

            var redirectStatusCode = response.StatusCode;
            response.Dispose();
            throw new HttpRequestException(
                $"Microsoft Graph devolvió HTTP {(int)redirectStatusCode}; esta operación no permite redirecciones.",
                inner: null,
                statusCode: redirectStatusCode);
        }

        private static bool IsRedirectDisabledForRequest(
            HttpRequestMessage request,
            HttpResponseMessage response)
        {
            var optionKey = new HttpRequestOptionsKey<IRequestOption>(typeof(RedirectHandlerOption).FullName!);
            return request.Options.TryGetValue(optionKey, out var requestOption) &&
                   requestOption is RedirectHandlerOption redirectOption &&
                   (redirectOption.MaxRedirect <= 0 ||
                    redirectOption.ShouldRedirect is null ||
                    !redirectOption.ShouldRedirect(response));
        }
    }
}
