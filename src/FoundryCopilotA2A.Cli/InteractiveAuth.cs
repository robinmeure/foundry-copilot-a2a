using Microsoft.Identity.Client;

namespace FoundryCopilotA2A.Cli;

internal static class InteractiveAuth
{
    public static async Task<(string PowerApps, string Graph)> AcquireDiagnosticTokensAsync(
        CliContext context, string tenantId, string clientId, CancellationToken ct)
    {
        var application = CreateApplication(tenantId, clientId);
        context.Out.WriteLine("Opening the system browser for administrator sign-in...");
        try
        {
            var powerApps = await application.AcquireTokenInteractive(["https://service.powerapps.com//.default"])
                .WithUseEmbeddedWebView(false).ExecuteAsync(ct);
            string[] scopes = ["https://graph.microsoft.com/.default"];
            AuthenticationResult graph;
            try
            {
                graph = await application.AcquireTokenSilent(scopes, powerApps.Account).ExecuteAsync(ct);
            }
            catch (MsalUiRequiredException)
            {
                context.Out.WriteLine("Microsoft Graph requires interaction. Sign in with the same account.");
                graph = await application.AcquireTokenInteractive(scopes).WithAccount(powerApps.Account)
                    .WithUseEmbeddedWebView(false).ExecuteAsync(ct);
            }
            if (graph.Account.HomeAccountId.Identifier != powerApps.Account.HomeAccountId.Identifier)
                throw new CliException("Sign in with the same administrator account for both services.");
            return (powerApps.AccessToken, graph.AccessToken);
        }
        catch (MsalException exception)
        {
            throw new CliException($"Diagnostic sign-in failed ({exception.ErrorCode}): {exception.Message}");
        }
    }

    private static IPublicClientApplication CreateApplication(string tenantId, string clientId) =>
        PublicClientApplicationBuilder.Create(clientId)
            .WithAuthority(AzureCloudInstance.AzurePublic, tenantId)
            .WithRedirectUri("http://localhost")
            .Build();

    public static async Task<AuthenticationResult> AcquireAsync(
        CliContext context,
        string tenantId,
        string clientId,
        IEnumerable<string> scopes,
        CancellationToken cancellationToken)
    {
        var application = CreateApplication(tenantId, clientId);

        context.Out.WriteLine("Opening the system browser for administrator sign-in...");
        try
        {
            return await application
                .AcquireTokenInteractive(scopes)
                .WithUseEmbeddedWebView(false)
                .ExecuteAsync(cancellationToken);
        }
        catch (MsalException exception)
        {
            throw new CliException(
                $"Interactive authentication failed ({exception.ErrorCode}): {exception.Message}");
        }
    }
}
