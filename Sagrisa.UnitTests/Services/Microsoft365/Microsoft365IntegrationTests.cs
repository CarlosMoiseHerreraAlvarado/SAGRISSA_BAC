using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Azure.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Graph;
using Microsoft.Kiota.Abstractions;
using Microsoft.Kiota.Abstractions.Authentication;
using Sagrisa.Application.DTOs.Microsoft365;
using Sagrisa.Application.Interfaces.Services;
using Sagrisa.Infrastructure;
using Sagrisa.Infrastructure.Configuration;
using Sagrisa.Infrastructure.Services.Microsoft365;

namespace Sagrisa.UnitTests.Services.Microsoft365;

public sealed class Microsoft365IntegrationTests
{
    [Fact]
    public void AddInfrastructure_Microsoft365Disabled_DoesNotRegisterExternalClients()
    {
        var configuration = CreateConfiguration(new Dictionary<string, string?>
        {
            ["Database:Provider"] = "InMemory"
        });
        var services = new ServiceCollection();
        services.AddInfrastructure(configuration);

        using var provider = services.BuildServiceProvider();

        var options = provider.GetRequiredService<IOptions<Microsoft365Options>>().Value;
        Assert.False(options.Graph.Enabled);
          Assert.False(options.Outlook.Enabled);
          Assert.False(options.SharePoint.Enabled);
          Assert.False(options.TeamsWorkflow.Enabled);
          Assert.Null(provider.GetService<TokenCredential>());
          Assert.Null(provider.GetService<HttpClient>());
        Assert.Null(provider.GetService<GraphServiceClient>());
        Assert.Null(provider.GetService<IOutlookEmailSender>());
        Assert.Null(provider.GetService<ISharePointDocumentStore>());
        Assert.Null(provider.GetService<ITeamsWorkflowNotifier>());
    }

      [Fact]
      public void AddInfrastructure_OutlookOnly_DoesNotRequireSharePointConfiguration()
      {
          var settings = CreateGraphEnabledSettings();
          settings["Microsoft365:Outlook:Enabled"] = "true";
          settings["Microsoft365:Outlook:SenderUserId"] = "test-user";
          var services = new ServiceCollection();
          services.AddInfrastructure(CreateConfiguration(settings));
          var graphHandler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
          ReplaceGraphDependenciesWithSimulatedServices(services, graphHandler);

          using var provider = services.BuildServiceProvider();

          Assert.IsType<GraphServiceClient>(provider.GetRequiredService<GraphServiceClient>());
          Assert.IsType<GraphOutlookEmailSender>(provider.GetRequiredService<IOutlookEmailSender>());
          Assert.Null(provider.GetService<ISharePointDocumentStore>());
          Assert.Null(provider.GetService<ITeamsWorkflowNotifier>());
          Assert.Empty(graphHandler.Requests);
      }

      [Fact]
      public void AddInfrastructure_SharePointOnly_DoesNotRequireOutlookConfiguration()
      {
          var settings = CreateGraphEnabledSettings();
          settings["Microsoft365:SharePoint:Enabled"] = "true";
          settings["Microsoft365:SharePoint:DriveId"] = "test-drive";
          var services = new ServiceCollection();
          services.AddInfrastructure(CreateConfiguration(settings));
          var graphHandler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
          ReplaceGraphDependenciesWithSimulatedServices(services, graphHandler);

          using var provider = services.BuildServiceProvider();

          Assert.IsType<GraphServiceClient>(provider.GetRequiredService<GraphServiceClient>());
          Assert.IsType<GraphSharePointDocumentStore>(provider.GetRequiredService<ISharePointDocumentStore>());
          Assert.Null(provider.GetService<IOutlookEmailSender>());
          Assert.Null(provider.GetService<ITeamsWorkflowNotifier>());
          Assert.Empty(graphHandler.Requests);
      }

      [Fact]
      public void AddInfrastructure_TeamsOnly_DoesNotRequireGraphConfiguration()
      {
          var services = new ServiceCollection();
          services.AddInfrastructure(CreateConfiguration(new Dictionary<string, string?>
          {
              ["Database:Provider"] = "InMemory",
              ["Microsoft365:TeamsWorkflow:Enabled"] = "true",
              ["Microsoft365:TeamsWorkflow:WorkflowUrl"] = "https://example.test/workflow",
              ["Microsoft365:TeamsWorkflow:AllowedHosts:0"] = "example.test"
          }));

          using var provider = services.BuildServiceProvider();

          Assert.IsType<TeamsWorkflowNotifier>(provider.GetRequiredService<ITeamsWorkflowNotifier>());
          Assert.Null(provider.GetService<TokenCredential>());
          Assert.Null(provider.GetService<GraphServiceClient>());
          Assert.Null(provider.GetService<HttpClient>());
          Assert.Null(provider.GetService<IOutlookEmailSender>());
          Assert.Null(provider.GetService<ISharePointDocumentStore>());
      }

      [Fact]
      public void AddInfrastructure_GraphOnly_DoesNotRegisterBusinessAdapters()
      {
          var services = new ServiceCollection();
          services.AddInfrastructure(CreateConfiguration(CreateGraphEnabledSettings()));
          var graphHandler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
          ReplaceGraphDependenciesWithSimulatedServices(services, graphHandler);

          using var provider = services.BuildServiceProvider();

          Assert.IsType<GraphServiceClient>(provider.GetRequiredService<GraphServiceClient>());
          Assert.IsType<SimulatedTokenCredential>(provider.GetRequiredService<TokenCredential>());
          Assert.Null(provider.GetService<IOutlookEmailSender>());
          Assert.Null(provider.GetService<ISharePointDocumentStore>());
          Assert.Null(provider.GetService<ITeamsWorkflowNotifier>());
          Assert.Empty(graphHandler.Requests);
      }

    [Fact]
    public void AddInfrastructure_GraphEnabledWithoutCredentials_FailsOptionsValidation()
    {
        var configuration = CreateConfiguration(new Dictionary<string, string?>
        {
            ["Database:Provider"] = "InMemory",
            ["Microsoft365:Graph:Enabled"] = "true"
        });
        var services = new ServiceCollection();
        services.AddInfrastructure(configuration);

        using var provider = services.BuildServiceProvider();

        Assert.Throws<OptionsValidationException>(() =>
            _ = provider.GetRequiredService<IOptions<Microsoft365Options>>().Value);
    }

    [Fact]
    public void AddInfrastructure_EnabledServices_ResolvesWithoutCallingMicrosoft365()
    {
        var configuration = CreateConfiguration(new Dictionary<string, string?>
        {
            ["Database:Provider"] = "InMemory",
            ["Microsoft365:Graph:Enabled"] = "true",
            ["Microsoft365:Graph:TenantId"] = "test-only-placeholder",
            ["Microsoft365:Graph:ClientId"] = "test-only-placeholder",
            ["Microsoft365:Graph:ClientSecret"] = "test-only-placeholder",
            ["Microsoft365:Outlook:Enabled"] = "true",
            ["Microsoft365:Outlook:SenderUserId"] = "test-user",
            ["Microsoft365:SharePoint:Enabled"] = "true",
            ["Microsoft365:SharePoint:DriveId"] = "test-drive",
            ["Microsoft365:TeamsWorkflow:Enabled"] = "true",
            ["Microsoft365:TeamsWorkflow:WorkflowUrl"] = "https://example.test/workflow",
            ["Microsoft365:TeamsWorkflow:AllowedHosts:0"] = "example.test"
        });
        var services = new ServiceCollection();
        services.AddInfrastructure(configuration);

          var graphHttpHandler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
          services.Remove(services.Last(descriptor => descriptor.ServiceType == typeof(HttpClient)));
          services.AddSingleton(new HttpClient(graphHttpHandler));

        // Replace the real credential factory with a local token stub; no credential is read or used.
        services.Remove(services.Last(descriptor => descriptor.ServiceType == typeof(TokenCredential)));
        services.AddSingleton<TokenCredential, SimulatedTokenCredential>();

        using var provider = services.BuildServiceProvider();

        Assert.IsType<GraphServiceClient>(provider.GetRequiredService<GraphServiceClient>());
        Assert.IsType<GraphOutlookEmailSender>(provider.GetRequiredService<IOutlookEmailSender>());
        Assert.IsType<GraphSharePointDocumentStore>(provider.GetRequiredService<ISharePointDocumentStore>());
        Assert.IsType<TeamsWorkflowNotifier>(provider.GetRequiredService<ITeamsWorkflowNotifier>());
          Assert.Empty(graphHttpHandler.Requests);
    }

    [Fact]
    public void AddInfrastructure_TeamsWorkflowRequiresHttpsEndpoint()
    {
        var configuration = CreateConfiguration(new Dictionary<string, string?>
        {
            ["Database:Provider"] = "InMemory",
            ["Microsoft365:TeamsWorkflow:Enabled"] = "true",
            ["Microsoft365:TeamsWorkflow:WorkflowUrl"] = "http://example.test/workflow"
        });
        var services = new ServiceCollection();
        services.AddInfrastructure(configuration);

        using var provider = services.BuildServiceProvider();

        Assert.Throws<OptionsValidationException>(() =>
            _ = provider.GetRequiredService<IOptions<Microsoft365Options>>().Value);
    }

    [Fact]
    public void AddInfrastructure_TeamsWorkflowRequiresConfiguredHostAllowlist()
    {
        var configuration = CreateConfiguration(new Dictionary<string, string?>
        {
            ["Database:Provider"] = "InMemory",
            ["Microsoft365:TeamsWorkflow:Enabled"] = "true",
            ["Microsoft365:TeamsWorkflow:WorkflowUrl"] = "https://example.test/workflow",
            ["Microsoft365:TeamsWorkflow:AllowedHosts:0"] = "other.test"
        });
        var services = new ServiceCollection();
        services.AddInfrastructure(configuration);

        using var provider = services.BuildServiceProvider();

        Assert.Throws<OptionsValidationException>(() =>
            _ = provider.GetRequiredService<IOptions<Microsoft365Options>>().Value);
    }

    [Theory]
    [InlineData("https://example.test:444/workflow")]
    [InlineData("https://example.test:8443/workflow")]
    public void TeamsWorkflowOptions_RejectsPortsOtherThan443(string workflowUrl)
    {
        var options = new TeamsWorkflowOptions
        {
            WorkflowUrl = workflowUrl,
            AllowedHosts = ["example.test"]
        };

        Assert.False(options.IsAllowedWorkflowUrl(workflowUrl));
    }

    [Fact]
    public void TeamsWorkflowOptions_RejectsInvalidAllowedHostEntries()
    {
        var options = new TeamsWorkflowOptions
        {
            WorkflowUrl = "https://example.test/workflow",
            AllowedHosts = ["example.test", "*.other.test"]
        };

        Assert.False(options.IsAllowedWorkflowUrl(options.WorkflowUrl));
    }

      [Theory]
      [InlineData("127.0.0.1", "https://127.0.0.1/workflow")]
      [InlineData("10.20.30.40", "https://10.20.30.40/workflow")]
      [InlineData("172.16.10.20", "https://172.16.10.20/workflow")]
      [InlineData("192.168.1.5", "https://192.168.1.5/workflow")]
      [InlineData("169.254.169.254", "https://169.254.169.254/workflow")]
      [InlineData("100.64.0.1", "https://100.64.0.1/workflow")]
      [InlineData("::1", "https://[::1]/workflow")]
      [InlineData("fc00::1", "https://[fc00::1]/workflow")]
      [InlineData("fe80::1", "https://[fe80::1]/workflow")]
      [InlineData("::ffff:10.20.30.40", "https://[::ffff:10.20.30.40]/workflow")]
      public void TeamsWorkflowOptions_RejectsLocalOrPrivateIpHosts(string allowedHost, string workflowUrl)
      {
          var options = new TeamsWorkflowOptions
          {
              WorkflowUrl = workflowUrl,
              AllowedHosts = [allowedHost]
          };

          Assert.False(options.IsAllowedWorkflowUrl(workflowUrl));
      }

      [Theory]
      [InlineData("localhost")]
      [InlineData("api.localhost")]
      [InlineData("printer.local")]
      [InlineData("intranet")]
      public void TeamsWorkflowOptions_RejectsLocalHostNames(string host)
      {
          var options = new TeamsWorkflowOptions
          {
              WorkflowUrl = $"https://{host}/workflow",
              AllowedHosts = [host]
          };

          Assert.False(options.IsAllowedWorkflowUrl(options.WorkflowUrl));
      }

    [Fact]
    public void TeamsWorkflowOptions_AllowsConfiguredHostOnStandardHttpsPort()
    {
        var options = new TeamsWorkflowOptions
        {
            WorkflowUrl = "https://example.test/workflow",
            AllowedHosts = ["example.test"]
        };

        Assert.True(options.IsAllowedWorkflowUrl(options.WorkflowUrl));
    }

    [Fact]
    public async Task OutlookSender_PostsMailThroughSimulatedGraphRequest()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.Accepted));
        using var httpClient = CreateGraphHttpClient(handler);
        var graphClient = CreateGraphClient(httpClient);
        var options = Options.Create(new Microsoft365Options
        {
            Outlook = new OutlookOptions { SenderUserId = "test-user" }
        });
        var sender = new GraphOutlookEmailSender(graphClient, options);

        await sender.SendAsync(new OutlookEmailRequest(
            ["recipient@example.test"],
            "Test subject",
            "Test body"));

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.EndsWith("/users/test-user/sendMail", request.Uri.AbsolutePath);
        Assert.Contains("recipient@example.test", request.Body);
        Assert.Equal("Bearer simulated-token", request.Authorization);
    }

      [Fact]
      public async Task OutlookSender_PreservesHtmlContentAndContentType()
      {
          const string htmlBody = "<p>Approved <strong>content</strong></p>";
          var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.Accepted));
          using var httpClient = CreateGraphHttpClient(handler);
          var sender = new GraphOutlookEmailSender(
              CreateGraphClient(httpClient),
              Options.Create(new Microsoft365Options
              {
                  Graph = new MicrosoftGraphOptions { RequestTimeout = TimeSpan.FromSeconds(5) },
                  Outlook = new OutlookOptions { SenderUserId = "test-user" }
              }));

          await sender.SendAsync(new OutlookEmailRequest(
              ["recipient@example.test"],
              "HTML test",
              htmlBody,
              IsHtml: true));

        var request = Assert.Single(handler.Requests);
        using var message = JsonDocument.Parse(request.Body);
        var graphMessage = message.RootElement.EnumerateObject()
            .Single(property => string.Equals(property.Name, "message", StringComparison.OrdinalIgnoreCase))
            .Value;
        var body = graphMessage.GetProperty("body");
        var contentType = body.EnumerateObject()
            .Single(property => string.Equals(property.Name, "contentType", StringComparison.OrdinalIgnoreCase))
            .Value;
        Assert.Equal("html", contentType.GetString());
        Assert.Equal(htmlBody, body.GetProperty("content").GetString());
      }

    [Theory]
    [InlineData("invalid-address")]
    [InlineData("person@example.test trailing")]
    public async Task OutlookSender_RejectsMalformedRecipientsBeforeHttp(string recipient)
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.Accepted));
        using var httpClient = CreateGraphHttpClient(handler);
        var sender = new GraphOutlookEmailSender(
            CreateGraphClient(httpClient),
            Options.Create(new Microsoft365Options
            {
                Graph = new MicrosoftGraphOptions { RequestTimeout = TimeSpan.FromSeconds(5) },
                Outlook = new OutlookOptions { SenderUserId = "test-user" }
            }));

        await Assert.ThrowsAsync<ArgumentException>(() => sender.SendAsync(
            new OutlookEmailRequest([recipient], "Test subject", "Test body")));

        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task OutlookSender_RejectsNullBodyButAllowsEmptyBody()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.Accepted));
        using var httpClient = CreateGraphHttpClient(handler);
        var sender = new GraphOutlookEmailSender(
            CreateGraphClient(httpClient),
            Options.Create(new Microsoft365Options
            {
                Graph = new MicrosoftGraphOptions { RequestTimeout = TimeSpan.FromSeconds(5) },
                Outlook = new OutlookOptions { SenderUserId = "test-user" }
            }));

        await Assert.ThrowsAsync<ArgumentException>(() => sender.SendAsync(
            new OutlookEmailRequest(["recipient@example.test"], "Test subject", null!)));
        Assert.Empty(handler.Requests);

        await sender.SendAsync(new OutlookEmailRequest(["recipient@example.test"], "Test subject", string.Empty));
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData(400)]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(404)]
    [InlineData(409)]
    [InlineData(500)]
    [InlineData(429)]
    [InlineData(503)]
    public async Task OutlookSender_PropagatesGraphErrorsWithoutRetry(int statusCode)
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage((HttpStatusCode)statusCode)
        {
            Content = new StringContent(
                "{\"error\":{\"code\":\"SimulatedFailure\",\"message\":\"Simulated failure\"}}",
                Encoding.UTF8,
                "application/json")
        });
        using var httpClient = CreateGraphHttpClient(handler);
        var sender = new GraphOutlookEmailSender(
            CreateGraphClient(httpClient),
            Options.Create(new Microsoft365Options
            {
                Graph = new MicrosoftGraphOptions { RequestTimeout = TimeSpan.FromSeconds(5) },
                Outlook = new OutlookOptions { SenderUserId = "test-user" }
            }));

        var exception = await Record.ExceptionAsync(() => sender.SendAsync(
            new OutlookEmailRequest(["recipient@example.test"], "Test subject", "Test body")));

        var graphException = Assert.IsAssignableFrom<ApiException>(exception);
        Assert.Equal(statusCode, graphException.ResponseStatusCode);
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData(301)]
    [InlineData(302)]
    [InlineData(303)]
    [InlineData(307)]
    [InlineData(308)]
    public async Task OutlookSender_RejectsRedirectWithoutRepostingMail(int statusCode)
    {
        var redirectUri = new Uri("https://redirect.example.test/mail-target");
        var handler = new RecordingHandler(_ => new HttpResponseMessage((HttpStatusCode)statusCode)
        {
            Headers = { Location = redirectUri }
        });
        using var httpClient = CreateGraphHttpClient(handler);
        var sender = new GraphOutlookEmailSender(
            CreateGraphClient(httpClient),
            Options.Create(new Microsoft365Options
            {
                Graph = new MicrosoftGraphOptions { RequestTimeout = TimeSpan.FromSeconds(5) },
                Outlook = new OutlookOptions { SenderUserId = "test-user" }
            }));

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() => sender.SendAsync(new OutlookEmailRequest(
            ["recipient@example.test"],
            "Redirect test subject",
            "Redirect test body")));

        Assert.Equal((HttpStatusCode)statusCode, exception.StatusCode);
        var original = Assert.Single(handler.Requests);
        Assert.Equal("https://graph.microsoft.com", original.Uri.GetLeftPart(UriPartial.Authority));
        Assert.EndsWith("/users/test-user/sendMail", original.Uri.AbsolutePath);
        Assert.Equal(HttpMethod.Post, original.Method);
        Assert.Equal("Bearer simulated-token", original.Authorization);
        Assert.Contains("Redirect test body", original.Body);
        Assert.DoesNotContain(handler.Requests, request => request.Uri == redirectUri);
    }

    [Fact]
    public async Task OutlookSender_UsesConfiguredTimeout()
    {
        var handler = new BlockingHandler();
        using var httpClient = CreateGraphHttpClient(handler);
        var sender = new GraphOutlookEmailSender(
            CreateGraphClient(httpClient),
            Options.Create(new Microsoft365Options
            {
                Graph = new MicrosoftGraphOptions { RequestTimeout = TimeSpan.FromMilliseconds(30) },
                Outlook = new OutlookOptions { SenderUserId = "test-user" }
            }));

        await Assert.ThrowsAsync<TimeoutException>(() => sender.SendAsync(
            new OutlookEmailRequest(["recipient@example.test"], "Test subject", "Test body")));

        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public async Task OutlookSender_RespectsCallerCancellation()
    {
        var handler = new BlockingHandler();
        using var httpClient = CreateGraphHttpClient(handler);
        var sender = new GraphOutlookEmailSender(
            CreateGraphClient(httpClient),
            Options.Create(new Microsoft365Options
            {
                Graph = new MicrosoftGraphOptions { RequestTimeout = TimeSpan.FromSeconds(5) },
                Outlook = new OutlookOptions { SenderUserId = "test-user" }
            }));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sender.SendAsync(
            new OutlookEmailRequest(["recipient@example.test"], "Test subject", "Test body"),
            cancellation.Token));
    }

    [Fact]
    public async Task SharePointStore_UploadsWithNoOverwritePolicyThroughSimulatedGraphRequest()
    {
        const string graphResponse = """
            {"id":"test-item-id","webUrl":"https://example.test/document"}
            """;
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.Created)
        {
            Content = new StringContent(graphResponse, Encoding.UTF8, "application/json")
        });
        using var httpClient = CreateGraphHttpClient(handler);
        var graphClient = CreateGraphClient(httpClient);
        var options = Options.Create(new Microsoft365Options
        {
            Graph = new MicrosoftGraphOptions { RequestTimeout = TimeSpan.FromSeconds(5) },
            SharePoint = new SharePointOptions
            {
                DriveId = "test-drive",
                MaximumSimpleUploadSizeBytes = 13
            }
        });
        var store = new GraphSharePointDocumentStore(graphClient, options);
        using var content = new MemoryStream(Encoding.UTF8.GetBytes("test document"));

        var reference = await store.UploadAsync(new SharePointUploadRequest("test-folder/document.txt", content));

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Put, request.Method);
        Assert.Contains("test-drive", request.Uri.AbsoluteUri);
        Assert.Contains("conflictBehavior=fail", Uri.UnescapeDataString(request.Uri.Query));
        Assert.Equal("test-item-id", reference.Id);
        Assert.Equal("https://example.test/document", reference.WebUrl);
    }

    [Fact]
    public async Task SharePointStore_RejectsOversizedFileBeforeHttp()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.Created));
        using var httpClient = CreateGraphHttpClient(handler);
        var store = new GraphSharePointDocumentStore(
            CreateGraphClient(httpClient),
            Options.Create(new Microsoft365Options
            {
                Graph = new MicrosoftGraphOptions { RequestTimeout = TimeSpan.FromSeconds(5) },
                SharePoint = new SharePointOptions
                {
                    DriveId = "test-drive",
                    MaximumSimpleUploadSizeBytes = 4
                }
            }));
        using var content = new MemoryStream([1, 2, 3, 4, 5]);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            store.UploadAsync(new SharePointUploadRequest("test-folder/document.bin", content)));

        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task SharePointStore_RejectsNonSeekableFileBeforeHttp()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.Created));
        using var httpClient = CreateGraphHttpClient(handler);
        var store = new GraphSharePointDocumentStore(
            CreateGraphClient(httpClient),
            Options.Create(new Microsoft365Options
            {
                Graph = new MicrosoftGraphOptions { RequestTimeout = TimeSpan.FromSeconds(5) },
                SharePoint = new SharePointOptions { DriveId = "test-drive" }
            }));
        using var content = new NonSeekableReadStream([1, 2, 3]);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.UploadAsync(new SharePointUploadRequest("test-folder/document.bin", content)));

        Assert.Empty(handler.Requests);
    }

      [Fact]
      public async Task SharePointStore_RejectsUnreadableFileBeforeHttp()
      {
          var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.Created));
          using var httpClient = CreateGraphHttpClient(handler);
          var store = new GraphSharePointDocumentStore(
              CreateGraphClient(httpClient),
              Options.Create(new Microsoft365Options
              {
                  Graph = new MicrosoftGraphOptions { RequestTimeout = TimeSpan.FromSeconds(5) },
                  SharePoint = new SharePointOptions { DriveId = "test-drive" }
              }));
          var content = new MemoryStream([1, 2, 3]);
          content.Dispose();

          await Assert.ThrowsAsync<ArgumentException>(() =>
              store.UploadAsync(new SharePointUploadRequest("test-folder/document.bin", content)));

          Assert.Empty(handler.Requests);
      }

    [Fact]
    public async Task SharePointStore_ConflictDoesNotRetryOrOverwrite()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.Conflict)
        {
            Content = new StringContent(
                "{\"error\":{\"code\":\"nameAlreadyExists\",\"message\":\"Conflict\"}}",
                Encoding.UTF8,
                "application/json")
        });
        using var httpClient = CreateGraphHttpClient(handler);
        var store = new GraphSharePointDocumentStore(
            CreateGraphClient(httpClient),
            Options.Create(new Microsoft365Options
            {
                Graph = new MicrosoftGraphOptions { RequestTimeout = TimeSpan.FromSeconds(5) },
                SharePoint = new SharePointOptions { DriveId = "test-drive" }
            }));
        using var content = new MemoryStream([1, 2, 3]);

          var exception = await Assert.ThrowsAsync<ApiException>(() =>
              store.UploadAsync(new SharePointUploadRequest("test-folder/document.bin", content)));

          Assert.Equal((int)HttpStatusCode.Conflict, exception.ResponseStatusCode);
        Assert.Single(handler.Requests);
        Assert.Contains("conflictBehavior=fail", Uri.UnescapeDataString(handler.Requests[0].Uri.Query));
    }

      [Theory]
      [InlineData(401)]
      [InlineData(403)]
      [InlineData(404)]
      [InlineData(500)]
      public async Task SharePointStore_PropagatesGraphErrorsWithoutRetry(int statusCode)
      {
          var handler = new RecordingHandler(_ => new HttpResponseMessage((HttpStatusCode)statusCode)
          {
              Content = new StringContent(
                  "{\"error\":{\"code\":\"SimulatedFailure\",\"message\":\"Simulated failure\"}}",
                  Encoding.UTF8,
                  "application/json")
          });
          using var httpClient = CreateGraphHttpClient(handler);
          var store = new GraphSharePointDocumentStore(
              CreateGraphClient(httpClient),
              Options.Create(new Microsoft365Options
              {
                  Graph = new MicrosoftGraphOptions { RequestTimeout = TimeSpan.FromSeconds(5) },
                  SharePoint = new SharePointOptions { DriveId = "test-drive" }
              }));
          const string fileBody = "error-test-file-body";
          using var content = new MemoryStream(Encoding.UTF8.GetBytes(fileBody));

          var exception = await Assert.ThrowsAsync<ApiException>(() =>
              store.UploadAsync(new SharePointUploadRequest("test-folder/document.txt", content)));

          Assert.Equal(statusCode, exception.ResponseStatusCode);
          var request = Assert.Single(handler.Requests);
          Assert.Equal(HttpMethod.Put, request.Method);
          Assert.Equal(fileBody, request.Body);
      }

    [Theory]
    [InlineData(429)]
    [InlineData(503)]
    [InlineData(504)]
    public async Task SharePointStore_TransientErrorsDoNotRetryOrResendBody(int statusCode)
    {
        const string fileBody = "transient-error-file-body";
        var handler = new RecordingHandler(_ =>
        {
            var response = new HttpResponseMessage((HttpStatusCode)statusCode)
            {
                Content = new StringContent(
                    "{\"error\":{\"code\":\"SimulatedFailure\",\"message\":\"Simulated failure\"}}",
                    Encoding.UTF8,
                    "application/json")
            };
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero);
            return response;
        });
        using var httpClient = CreateGraphHttpClient(handler);
        var store = new GraphSharePointDocumentStore(
            CreateGraphClient(httpClient),
            Options.Create(new Microsoft365Options
            {
                Graph = new MicrosoftGraphOptions { RequestTimeout = TimeSpan.FromSeconds(5) },
                SharePoint = new SharePointOptions { DriveId = "test-drive" }
            }));
        using var content = new MemoryStream(Encoding.UTF8.GetBytes(fileBody));

        var exception = await Assert.ThrowsAsync<ApiException>(() =>
            store.UploadAsync(new SharePointUploadRequest("test-folder/document.txt", content)));

        Assert.Equal(statusCode, exception.ResponseStatusCode);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Put, request.Method);
        Assert.Equal(fileBody, request.Body);
        Assert.Contains("conflictBehavior=fail", Uri.UnescapeDataString(request.Uri.Query));
    }

    [Theory]
    [InlineData(301)]
    [InlineData(302)]
    [InlineData(303)]
    [InlineData(307)]
    [InlineData(308)]
    public async Task SharePointStore_RejectsRedirectWithoutReuploadingFile(int statusCode)
    {
        var redirectUri = new Uri("https://redirect.example.test/file-target");
        var handler = new RecordingHandler(_ => new HttpResponseMessage((HttpStatusCode)statusCode)
        {
            Headers = { Location = redirectUri }
        });
        using var httpClient = CreateGraphHttpClient(handler);
        var store = new GraphSharePointDocumentStore(
            CreateGraphClient(httpClient),
            Options.Create(new Microsoft365Options
            {
                Graph = new MicrosoftGraphOptions { RequestTimeout = TimeSpan.FromSeconds(5) },
                SharePoint = new SharePointOptions { DriveId = "test-drive" }
            }));
        using var content = new MemoryStream(Encoding.UTF8.GetBytes("redirect-test-file-body"));

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() =>
            store.UploadAsync(new SharePointUploadRequest("test-folder/document.txt", content)));

        Assert.Equal((HttpStatusCode)statusCode, exception.StatusCode);
        var original = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Put, original.Method);
        Assert.Equal("Bearer simulated-token", original.Authorization);
        Assert.EndsWith(
            "/drives/test-drive/root:/test-folder/document.txt:/content",
            Uri.UnescapeDataString(original.Uri.AbsolutePath));
        Assert.Equal("?@microsoft.graph.conflictBehavior=fail", Uri.UnescapeDataString(original.Uri.Query));
        Assert.Equal("redirect-test-file-body", original.Body);
        Assert.DoesNotContain(handler.Requests, request => request.Uri == redirectUri);
    }

    [Fact]
    public async Task GraphRedirectGuard_LeavesUnmarkedGraphRequestsUnchanged()
    {
        var redirectUri = new Uri("https://redirect.example.test/user-target");
        var handler = new RecordingHandler(request => request.RequestUri!.Host == "graph.microsoft.com"
            ? new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = redirectUri } }
            : new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"id\":\"redirected-user\"}", Encoding.UTF8, "application/json")
            });
        using var httpClient = CreateGraphHttpClient(handler);

        var user = await CreateGraphClient(httpClient).Users["test-user"].GetAsync();

        Assert.Equal("redirected-user", user?.Id);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(redirectUri, handler.Requests[1].Uri);
    }

    [Fact]
    public async Task GraphRetryDefaultsRemainEnabledForOtherOperations()
    {
        var responseCount = 0;
        var handler = new RecordingHandler(_ =>
        {
            if (Interlocked.Increment(ref responseCount) == 1)
            {
                var retryResponse = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                retryResponse.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero);
                return retryResponse;
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"id\":\"recovered-user\"}", Encoding.UTF8, "application/json")
            };
        });
        using var httpClient = CreateGraphHttpClient(handler);

        var user = await CreateGraphClient(httpClient).Users["test-user"].GetAsync();

        Assert.Equal("recovered-user", user?.Id);
        Assert.Equal(2, handler.Requests.Count);
        Assert.All(handler.Requests, request => Assert.Equal(HttpMethod.Get, request.Method));
    }

    [Fact]
    public async Task SharePointStore_UsesConfiguredTimeout()
    {
        var handler = new BlockingHandler();
        using var httpClient = CreateGraphHttpClient(handler);
        var store = new GraphSharePointDocumentStore(
            CreateGraphClient(httpClient),
            Options.Create(new Microsoft365Options
            {
                Graph = new MicrosoftGraphOptions { RequestTimeout = TimeSpan.FromMilliseconds(30) },
                SharePoint = new SharePointOptions { DriveId = "test-drive" }
            }));
        using var content = new MemoryStream([1, 2, 3]);

        await Assert.ThrowsAsync<TimeoutException>(() =>
            store.UploadAsync(new SharePointUploadRequest("test-folder/document.bin", content)));

        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public async Task SharePointStore_RespectsCallerCancellation()
    {
        var handler = new BlockingHandler();
        using var httpClient = CreateGraphHttpClient(handler);
        var store = new GraphSharePointDocumentStore(
            CreateGraphClient(httpClient),
            Options.Create(new Microsoft365Options
            {
                Graph = new MicrosoftGraphOptions { RequestTimeout = TimeSpan.FromSeconds(5) },
                SharePoint = new SharePointOptions { DriveId = "test-drive" }
            }));
        using var content = new MemoryStream([1, 2, 3]);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.UploadAsync(
            new SharePointUploadRequest("test-folder/document.bin", content),
            cancellation.Token));
    }

    [Fact]
    public async Task SharePointStore_RejectsPathTraversalWithoutSendingRequest()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using var httpClient = CreateGraphHttpClient(handler);
        var graphClient = CreateGraphClient(httpClient);
        var store = new GraphSharePointDocumentStore(
            graphClient,
            Options.Create(new Microsoft365Options
            {
                SharePoint = new SharePointOptions { DriveId = "test-drive" }
            }));
        using var content = new MemoryStream([1, 2, 3]);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.UploadAsync(new SharePointUploadRequest("../outside.txt", content)));

        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task TeamsNotifier_PostsJsonToConfiguredWorkflowUsingSimulatedHttp()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.Accepted));
        using var httpClient = new HttpClient(handler);
        using var notifier = new TeamsWorkflowNotifier(
            httpClient,
            Options.Create(new Microsoft365Options
            {
                TeamsWorkflow = new TeamsWorkflowOptions
                {
                    WorkflowUrl = "https://example.test/workflow",
                    AllowedHosts = ["example.test"]
                }
            }));
        using var payloadDocument = JsonDocument.Parse("{\"eventType\":\"test\"}");

        await notifier.NotifyAsync(payloadDocument.RootElement);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://example.test/workflow", request.Uri.AbsoluteUri);
        Assert.Equal("{\"eventType\":\"test\"}", request.Body);
    }

    [Theory]
    [InlineData(301)]
    [InlineData(302)]
    [InlineData(307)]
    [InlineData(308)]
    public async Task TeamsNotifier_DoesNotFollowRedirectResponses(int statusCode)
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage((HttpStatusCode)statusCode)
        {
            Headers = { Location = new Uri("https://redirect.example.test/next") }
        });
        using var httpClient = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        using var notifier = new TeamsWorkflowNotifier(httpClient, Options.Create(new Microsoft365Options
        {
            TeamsWorkflow = new TeamsWorkflowOptions
            {
                WorkflowUrl = "https://example.test/workflow",
                AllowedHosts = ["example.test"]
            }
        }));
        using var payloadDocument = JsonDocument.Parse("{\"eventType\":\"test\"}");

        await Assert.ThrowsAsync<HttpRequestException>(() => notifier.NotifyAsync(payloadDocument.RootElement));

        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData(400)]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(404)]
    [InlineData(409)]
    [InlineData(500)]
    public async Task TeamsNotifier_PropagatesHttpErrors(int statusCode)
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage((HttpStatusCode)statusCode));
        using var httpClient = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        using var notifier = new TeamsWorkflowNotifier(httpClient, Options.Create(new Microsoft365Options
        {
            TeamsWorkflow = new TeamsWorkflowOptions
            {
                WorkflowUrl = "https://example.test/workflow",
                AllowedHosts = ["example.test"]
            }
        }));
        using var payloadDocument = JsonDocument.Parse("{\"eventType\":\"test\"}");

        await Assert.ThrowsAsync<HttpRequestException>(() => notifier.NotifyAsync(payloadDocument.RootElement));

        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task TeamsNotifier_RejectsHostOutsideConfiguredAllowlistBeforeHttp()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.Accepted));
        using var httpClient = new HttpClient(handler);
        using var notifier = new TeamsWorkflowNotifier(httpClient, Options.Create(new Microsoft365Options
        {
            TeamsWorkflow = new TeamsWorkflowOptions
            {
                WorkflowUrl = "https://other.test/workflow",
                AllowedHosts = ["example.test"]
            }
        }));
        using var payloadDocument = JsonDocument.Parse("{\"eventType\":\"test\"}");

        await Assert.ThrowsAsync<InvalidOperationException>(() => notifier.NotifyAsync(payloadDocument.RootElement));

        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task TeamsNotifier_UsesConfiguredTimeout()
    {
        var handler = new BlockingHandler();
        using var httpClient = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        using var notifier = new TeamsWorkflowNotifier(httpClient, Options.Create(new Microsoft365Options
        {
            TeamsWorkflow = new TeamsWorkflowOptions
            {
                WorkflowUrl = "https://example.test/workflow",
                AllowedHosts = ["example.test"],
                RequestTimeout = TimeSpan.FromMilliseconds(30)
            }
        }));
        using var payloadDocument = JsonDocument.Parse("{\"eventType\":\"test\"}");

        await Assert.ThrowsAsync<TimeoutException>(() => notifier.NotifyAsync(payloadDocument.RootElement));

        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public async Task TeamsNotifier_RespectsCallerCancellation()
    {
        var handler = new BlockingHandler();
        using var httpClient = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        using var notifier = new TeamsWorkflowNotifier(httpClient, Options.Create(new Microsoft365Options
        {
            TeamsWorkflow = new TeamsWorkflowOptions
            {
                WorkflowUrl = "https://example.test/workflow",
                AllowedHosts = ["example.test"]
            }
        }));
        using var payloadDocument = JsonDocument.Parse("{\"eventType\":\"test\"}");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            notifier.NotifyAsync(payloadDocument.RootElement, cancellation.Token));
    }

      private static Dictionary<string, string?> CreateGraphEnabledSettings() => new()
      {
          ["Database:Provider"] = "InMemory",
          ["Microsoft365:Graph:Enabled"] = "true",
          ["Microsoft365:Graph:TenantId"] = "test-only-placeholder",
          ["Microsoft365:Graph:ClientId"] = "test-only-placeholder",
          ["Microsoft365:Graph:ClientSecret"] = "test-only-placeholder"
      };

      private static void ReplaceGraphDependenciesWithSimulatedServices(
          IServiceCollection services,
          RecordingHandler graphHttpHandler)
      {
          services.Remove(services.Last(descriptor => descriptor.ServiceType == typeof(HttpClient)));
          services.AddSingleton(new HttpClient(graphHttpHandler));
          services.Remove(services.Last(descriptor => descriptor.ServiceType == typeof(TokenCredential)));
          services.AddSingleton<TokenCredential, SimulatedTokenCredential>();
      }

      private static IConfiguration CreateConfiguration(Dictionary<string, string?> settings) =>
        new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

    private static HttpClient CreateGraphHttpClient(HttpMessageHandler finalHandler) =>
        Microsoft365GraphHttpClientFactory.Create(finalHandler);

    private static GraphServiceClient CreateGraphClient(HttpClient httpClient) =>
        new(httpClient, new SimulatedGraphAuthenticationProvider());

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> responseFactory) : HttpMessageHandler
    {
        public List<RecordedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new RecordedRequest(
                request.Method,
                request.RequestUri!,
                body,
                request.Headers.Authorization?.ToString()));
            var response = responseFactory(request);
            response.RequestMessage ??= request;
            return response;
        }
    }

    private sealed record RecordedRequest(HttpMethod Method, Uri Uri, string Body, string? Authorization);

    private sealed class BlockingHandler : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestCount++;
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("The simulated request should stop only through cancellation.");
        }
    }

    private sealed class NonSeekableReadStream(byte[] content) : MemoryStream(content)
    {
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }
    }

    private sealed class SimulatedGraphAuthenticationProvider : IAuthenticationProvider
    {
        public Task AuthenticateRequestAsync(
            RequestInformation request,
            Dictionary<string, object>? additionalAuthenticationContext = null,
            CancellationToken cancellationToken = default)
        {
            request.Headers.Add("Authorization", "Bearer simulated-token");
            return Task.CompletedTask;
        }
    }

    private sealed class SimulatedTokenCredential : TokenCredential
    {
        private static readonly AccessToken Token = new("simulated-token", DateTimeOffset.MaxValue);

        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) => Token;

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            ValueTask.FromResult(Token);
    }
}
