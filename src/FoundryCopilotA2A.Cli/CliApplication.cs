namespace FoundryCopilotA2A.Cli;

internal sealed record CliContext(
    TextWriter Out,
    TextWriter Error,
    ProcessRunner Processes,
    HttpClient HttpClient);

internal sealed class CliApplication(CliContext context)
{
    public async Task<int> RunAsync(string[] arguments, CancellationToken cancellationToken)
    {
        if (arguments.Length == 0 ||
            arguments[0] is "-h" or "--help" or "help")
        {
            WriteHelp();
            return 0;
        }

        try
        {
            var command = arguments[0].ToLowerInvariant();
            var commandArguments = CommandArguments.Parse(arguments.Skip(1));

            if (commandArguments.Has("help"))
            {
                WriteCommandHelp(command);
                return 0;
            }

            return command switch
            {
                "register-app" => await EntraCommands.RegisterAppAsync(
                    context, commandArguments, cancellationToken),
                "register-spa" => await EntraCommands.RegisterSpaAsync(
                    context, commandArguments, cancellationToken),
                "register-oauth-client" => await EntraCommands.RegisterOAuthClientAsync(
                    context, commandArguments, cancellationToken),
                "register-hub" => await EntraCommands.RegisterHubAsync(
                    context, commandArguments, cancellationToken),
                "add-federated-credential" => await EntraCommands.AddFederatedCredentialAsync(
                    context, commandArguments, cancellationToken),
                "grant-hub-access" => await EntraCommands.GrantHubAccessAsync(
                    context, commandArguments, cancellationToken),
                "preauthorize-client" => await EntraCommands.PreauthorizeClientAsync(
                    context, commandArguments, cancellationToken),
                "register-web-redirect" => await EntraCommands.RegisterWebRedirectAsync(
                    context, commandArguments, cancellationToken),
                "register-consent-bypass-app" =>
                    await ConsentBypassAppRegistrationCommands.RegisterAsync(
                        context, commandArguments, cancellationToken),
                "register-spa-redirect" => await FoundryAccessCommands.RegisterSpaRedirectAsync(
                    context, commandArguments, cancellationToken),
                "delete-app" => await EntraCommands.DeleteAppAsync(
                    context, commandArguments, cancellationToken),
                "consent" => await EntraCommands.ConsentAsync(
                    context, commandArguments, cancellationToken),
                "get-connector-consent-bypass" =>
                    await CopilotStudioConsentBypassCommands.GetAsync(
                        context, commandArguments, cancellationToken),
                "set-connector-consent-bypass" =>
                    await CopilotStudioConsentBypassCommands.SetAsync(
                        context, commandArguments, cancellationToken),
                "grant-foundry-consent" => await FoundryAccessCommands.GrantConsentAsync(
                    context, commandArguments, cancellationToken),
                "register-foundry-redirect" => await FoundryAccessCommands.RegisterRedirectAsync(
                    context, commandArguments, cancellationToken),
                "run-adapter" => await RuntimeCommands.RunAdapterAsync(
                    context, commandArguments, cancellationToken),
                "run-mock" => await RuntimeCommands.RunMockAsync(
                    context, commandArguments, cancellationToken),
                "run-knowledge" => await KnowledgeCommands.RunAsync(context, commandArguments, cancellationToken),
                "create-knowledge-index" => await KnowledgeCommands.CreateIndexAsync(context, commandArguments, cancellationToken),
                "test-knowledge-search" => await KnowledgeCommands.TestSearchAsync(context, commandArguments, cancellationToken),
                "register-knowledge-api" => await EntraCommands.RegisterKnowledgeApiAsync(context, commandArguments, cancellationToken),
                "grant-knowledge-consent" => await EntraCommands.GrantKnowledgeConsentAsync(context, commandArguments, cancellationToken),
                "enable-connector-obo" => await EntraCommands.EnableConnectorOboAsync(context, commandArguments, cancellationToken),
                "convert-connector-obo" => await ConnectorOboCommands.ConvertAsync(context, commandArguments, cancellationToken),
                "share-connector" => await ConnectorOboCommands.ShareAsync(context, commandArguments, cancellationToken),
                "configure-search-knowledge" => await SearchKnowledgeCommands.ConfigureAsync(context, commandArguments, cancellationToken),
                "publish-search-connector" => await SearchKnowledgeCommands.PublishAsync(context, commandArguments, cancellationToken),
                "provision-search-connector" => await SearchConnectorProvisioning.RunAsync(context, commandArguments, cancellationToken),
                "diagnose-search-obo" => await ConnectorOboCommands.DiagnoseSearchAsync(context, commandArguments, cancellationToken),
                "test-search-knowledge" => await SearchKnowledgeCommands.TestAsync(context, commandArguments, cancellationToken),
                "ensure-acldocs-audience-group" => await AclDocsCommands.EnsureAudienceGroupAsync(
                    context, commandArguments, cancellationToken),
                "configure-acldocs-obo" => await AclDocsCommands.ConfigureOboIdentityAsync(
                    context, commandArguments, cancellationToken),
                "configure-acldocs-knowledge" => await AclDocsCommands.ConfigureApiAsync(
                    context, commandArguments, cancellationToken),
                "baseline-acldocs" => await AclDocsCommands.BaselineAsync(context, commandArguments, cancellationToken),
                "configure-acldocs-validation" => await AclDocsCommands.ConfigureValidationAsync(context, commandArguments, cancellationToken),
                "provision-acldocs" => await AclDocsCommands.ProvisionIndexAsync(
                    context, commandArguments, cancellationToken),
                "new-skill" => await SkillCommands.NewAsync(context, commandArguments, cancellationToken),
                "validate-skills" => await SkillCommands.ValidateAsync(context, commandArguments, cancellationToken),
                "start-tunnel" => await RuntimeCommands.StartTunnelAsync(
                    context, commandArguments, cancellationToken),
                "test-adapter" => await SmokeTestCommands.TestAdapterAsync(
                    context, commandArguments, cancellationToken),
                "test-copilot-file-upload" => await CopilotFileUploadProbe.RunAsync(
                    context, commandArguments, cancellationToken),
                "test-adaptive-cards" => await AdaptiveCardProbe.RunAsync(
                    context, commandArguments, cancellationToken),
                "configure-citadel" => await CitadelCommands.ConfigureAsync(
                    context, commandArguments, cancellationToken),
                "update-a2a-cors" => await A2ACorsCommands.RunAsync(
                    context, commandArguments, cancellationToken),
                "configure-hub" => await HubCommands.ConfigureAsync(
                    context, commandArguments, cancellationToken),
                "set-hub-backend" => await HubCommands.SetBackendAsync(
                    context, commandArguments, cancellationToken),
                "test-citadel" => await CitadelSmokeTest.RunAsync(
                    context, commandArguments, cancellationToken),
                "test-foundry" => await SmokeTestCommands.TestFoundryAsync(
                    context, commandArguments, cancellationToken),
                "enable-foundry-a2a" => await FoundryCommands.EnableA2AAsync(
                    context, commandArguments, cancellationToken),
                "configure-foundry-chain" => await FoundryCommands.ConfigureChainAsync(
                    context, commandArguments, cancellationToken),
                _ => throw new CliException(
                    $"Unknown command '{command}'. Run with --help to list commands.")
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            context.Error.WriteLine("Canceled.");
            return 130;
        }
        catch (OperationCanceledException)
        {
            context.Error.WriteLine("Error: The operation timed out.");
            return 1;
        }
        catch (CliException exception)
        {
            context.Error.WriteLine($"Error: {exception.Message}");
            return 2;
        }
        catch (ExternalCommandException exception)
        {
            context.Error.WriteLine($"Error: {exception.Message}");
            return 1;
        }
        catch (HttpRequestException exception)
        {
            context.Error.WriteLine($"HTTP error: {exception.Message}");
            return 1;
        }
        catch (System.Text.Json.JsonException exception)
        {
            context.Error.WriteLine($"Invalid JSON response: {exception.Message}");
            return 1;
        }
        catch (System.Text.RegularExpressions.RegexMatchTimeoutException)
        {
            context.Error.WriteLine("Error: The expected-output pattern exceeded its matching time limit.");
            return 2;
        }
    }

    private void WriteHelp()
    {
        context.Out.WriteLine(
            """
            Foundry Copilot A2A CLI

            Usage:
              dotnet run --project src/FoundryCopilotA2A.Cli -- <command> [options]

            Commands:
              register-app  Create the backend API app used by the adapter and OBO flow.
              register-spa  Create a frontend SPA app with delegated access to the backend API.
              register-oauth-client
                            Create a confidential OAuth client registration without a credential.
              register-hub  Create the API Hub app the gateway uses to exchange caller tokens.
              add-federated-credential
                            Bind a managed identity to an existing app registration.
              grant-hub-access
                            Grant an existing frontend delegated access to the API Hub scope.
              preauthorize-client
                            Preauthorize a client for an API scope, avoiding a consent prompt.
              register-web-redirect
                            Add an HTTPS Web callback to an existing OAuth client.
              register-consent-bypass-app
                            Create the public-client app used by consent-bypass administrators.
              register-spa-redirect
                            Add a SPA redirect URI to an existing frontend registration.
              consent       Grant CopilotStudio.Copilots.Invoke for the signed-in user.
              get-connector-consent-bypass
                            Read a Copilot Studio agent's connector consent-card bypass.
              set-connector-consent-bypass
                            Enable or disable connector consent-card bypass for one agent.
              grant-foundry-consent
                            Grant only Foundry's delegated scope to the existing backend app.
              register-foundry-redirect
                            Add a generated Foundry OAuth Web callback to the existing backend.
              run-adapter   Start the adapter against a live Copilot Studio connection URL.
              run-mock      Start the adapter with its local mock backend.
              run-knowledge Start the document RAG WebAPI (Mock or Azure).
              create-knowledge-index
                            Preview or create the RAG Search index; never replace an existing index.
              test-knowledge-search
                            Replay a read-only Search JSON request and report upstream validation errors.
              register-knowledge-api
                            Create an isolated read-only OAuth audience for Search knowledge.
              grant-knowledge-consent
                            Retry admin consent for a client requesting only the knowledge API scope.
              enable-connector-obo
                            Prepare a connector OAuth client for Copilot Studio on-behalf-of login.
              convert-connector-obo
                            Convert an A2A wizard connector to single-auth Entra ID on-behalf-of login.
              share-connector
                            Let a user or group view a custom connector, so on-behalf-of connections are silent.
              configure-search-knowledge
                            Preview or publish a read-only enhanced Search API in existing APIM.
              publish-search-connector
                            Create a Power Platform enhanced connector and register its OAuth callback.
              provision-search-connector
                            Preview or provision Entra identities, an enhanced OBO connector and group access.
              diagnose-search-obo
                            Inspect Search connector OBO prerequisites and user connections without changes.
              test-search-knowledge
                            Verify OAuth and enhanced knowledge discovery/query through APIM.
              ensure-acldocs-audience-group
                            Preview or create the approved dynamic tenant-user security group.
              configure-acldocs-obo
                            Grant Search delegated access and federate the APIM identity for downstream OBO.
              configure-acldocs-knowledge
                            Preview or configure the dedicated ACL Docs APIM API and connector export.
              baseline-acldocs
                            Re-extract metadata fingerprints without accessing Search.
              configure-acldocs-validation
                            Enable or disable the restricted Knowledge Chat validation path.
              provision-acldocs
                            Extract the four planned PDFs and create or resume the ACL-enabled acldocs index.
              new-skill     Scaffold a Knowledge API skill folder for an APIM agent, Search index or Graph source.
              validate-skills
                            Validate the Knowledge API skill folders without starting the API.
              test-adapter  Exercise an adapter directly over A2A.
              test-copilot-file-upload
                            Probe file-grounded answers through the Copilot Studio SDK.
              test-adaptive-cards
                            Verify a known card through the SDK and/or the A2A wire matrix.
              start-tunnel  Expose the local adapter through an anonymous Dev Tunnel.
              configure-citadel
                            Publish a separate delegated-OAuth API in an existing APIM instance.
              update-a2a-cors
                            Preview or apply extension headers to explicit existing API CORS policies.
              configure-hub
                            Publish the API Hub that exchanges hub tokens for adapter tokens.
              set-hub-backend
                            Switch an owned hub API between App Service and Dev Tunnel backends.
              test-citadel   Exercise browser CORS, streaming, traces, and optional OBO through APIM.
              test-foundry  Connect Foundry to an adapter and run the cloud smoke test.
              enable-foundry-a2a
                            Expose an existing Foundry prompt agent through incoming A2A.
              configure-foundry-chain
                            Add an authenticated Copilot Studio A2A tool to a Foundry prompt agent.
              delete-app    Delete a temporary adapter app registration.

            Run '<command> --help' for command-specific options.
            """);
    }

    private void WriteCommandHelp(string command)
    {
        var help = command switch
        {
            "run-knowledge" =>
                "run-knowledge [--backend Mock|Azure] [--urls http://localhost:5100] [--allowed-origin <origin>]",
            "create-knowledge-index" =>
                "create-knowledge-index --endpoint <https-search-root> [--index localrag] [--dimensions 3072] [--apply]",
            "test-knowledge-search" =>
                "test-knowledge-search --endpoint <https-search-root> [--index kamervragen-openai] --request-file <json-path>",
            "register-knowledge-api" =>
                "register-knowledge-api --display-name <name> [--api-scope <name>] [--preauthorize-azure-cli] [--resume-client-id <incomplete-app-id>]",
            "grant-knowledge-consent" =>
                "grant-knowledge-consent --api-client-id <id> --oauth-client-id <id> [--api-scope <name>]",
            "enable-connector-obo" =>
                """
                enable-connector-obo --client-id <connector-oauth-client-id> [--admin-only-scope]

                --admin-only-scope requests Admin instead of User for a new connector scope.

                Prepares an existing single-tenant connector OAuth client for Copilot Studio
                on-behalf-of login: exposes api://<client-id>/access_as_user (keeping existing
                scopes and identifier URIs) and preauthorizes the Azure API Connections service
                principal on it. The client must already hold an admin-consented delegated API
                permission. Idempotent; creates no credential. Then republish the connector with
                publish-search-connector --on-behalf-of-login, or convert an A2A connector with
                convert-connector-obo.
                """,
            "convert-connector-obo" =>
                """
                convert-connector-obo --environment-id <guid> --tenant-id <guid>
                    (--connector-name <shared_...> | --display-name <exact-connector-name>)

                Converts a connector generated by the Copilot Studio A2A wizard (generic OAuth 2.0)
                to Microsoft Entra ID with on-behalf-of login through the Power Platform API, so
                Copilot Studio creates each user's connection silently. Keeps the wizard's client ID
                and scope, takes the resource from the api://<backend>/<scope> scope, and removes the
                wizard's client-credentials security definition so the connector has one
                authentication type. Use it instead of the Power Apps Security tab, which keeps that
                definition as a second connection parameter set. Rotates the connector's own
                six-month credential, registers its OAuth callback, and verifies the Power Platform
                and Dataverse definitions. Run enable-connector-obo for the client first.
                """,
            "share-connector" =>
                """
                share-connector --environment-id <guid>
                    (--connector-name <shared_...> | --display-name <exact-connector-name>)
                    --principal-id <entra-object-id> [--principal-type User|Group]

                Gives a user or group view-only access to a custom connector. Copilot Studio creates a
                user's on-behalf-of connection silently only when the user can view the connector;
                otherwise the user gets a "Connect your account" card. Solution connectors are shared
                as Dataverse read access (a group needs an existing Microsoft Entra group team);
                environment connectors get the CanView role. Verifies the resulting access.
                """,
            "test-search-knowledge" =>
                "test-search-knowledge --gateway-url <https-apim-api-base> --api-client-id <id> --index <index>",
            "ensure-acldocs-audience-group" =>
                """
                ensure-acldocs-audience-group [--apply]

                Creates or verifies the dynamic 'ACL Docs Users' security group for enabled tenant user accounts.
                Preview by default. Check dynamic membership processing before publishing the connector.
                """,
            "configure-acldocs-obo" =>
                """
                configure-acldocs-obo --api-client-id <knowledge-api-application-id>
                    --managed-identity-principal-id <apim-system-identity-object-id> [--apply]

                Preview by default. With --apply, adds only Azure AI Search's user_impersonation delegated
                permission, verifies tenant-wide admin consent, and adds a named managed-identity
                federated credential to the confidential knowledge API app. No client secret is created.
                """,
            "configure-acldocs-knowledge" =>
                """
                configure-acldocs-knowledge --subscription-id <id> --resource-group <apim-rg>
                    --service-name <apim> --search-resource-group <search-rg> --search-service <search>
                    --tenant-id <id> --api-client-id <knowledge-api-app-id>
                    --connector-client-id <connector-oauth-app-id> --output-directory <new-directory> [--apply]

                Preview by default. With --apply, configures only the owned /acldocs-knowledge API.
                The API validates the tenant, knowledge API audience, connector client and delegated scope.
                SearchDocuments and GetItems perform a fail-closed OBO exchange for Search and overwrite
                the query-source token header. The APIM managed identity separately authenticates to Search.
                """,
            "baseline-acldocs" => "baseline-acldocs --document-intelligence-endpoint <url> [--directory search_docs] [--apply]",
            "configure-acldocs-validation" =>
                """
                configure-acldocs-validation --subscription-id <id> --resource-group <apim-rg>
                    --service-name <apim> --tenant-id <id> --api-client-id <knowledge-api-app-id>
                    --connector-client-id <connector-oauth-app-id> [--apply]
                    (--disable | --spa-client-id <id> --admin-upn <upn> --rmeure-upn <upn>
                     --admin-baseline <count:sha256> --rmeure-baseline <count:sha256>)
                --disable restores only the connector-only API policy. Entra configuration is retained.
                """,
            "provision-acldocs" =>
                """
                provision-acldocs --search-endpoint <https-search-root>
                    --document-intelligence-endpoint <https-resource-root>
                    --rmeure-upn <user-principal-name> --admin-upn <user-principal-name>
                    --audience-group-id <group-object-id> [--directory <search_docs>] [--apply]

                Preview by default. With --apply, extracts the exact four planned PDFs using the configured
                Azure AI Services Document Intelligence resource, resolves both ACL users and verifies the
                dynamic audience group, then creates or resumes only the owned 'acldocs' ACL index.
                Chunks receive either the audience group grant or their single-user grant. No extracted text
                is printed. The group ID comes from ensure-acldocs-audience-group.
                """,
            "configure-search-knowledge" =>
                """
                configure-search-knowledge --subscription-id <id> --resource-group <apim-rg> --service-name <apim>
                    --search-resource-group <search-rg> --search-service <search> --index <index>
                    --fields <comma-separated-scalar-fields> [--citation-field <public-url-field>] --tenant-id <id>
                    --api-client-id <id> --oauth-client-id <id> --output-directory <new-directory>
                    [--also-accept <api-client-id>:<oauth-client-id>[,...]]
                    [--api-id kamervragen-knowledge] [--apply] [--update-policies]

                Preview by default. Creates only an absent API and never modifies the Search index.
                --update-policies upserts the operations and policies of an API this command created; it exports
                connector files only when --output-directory is given, and warns before it stops accepting a
                current caller.
                --api-client-id/--oauth-client-id are the audience and OAuth client of the exported connector.
                --also-accept keeps other connectors (each with its own audience and client) working on the API.
                --citation-field exposes a string field of public HTTPS document links as the citation URL.
                Grants APIM's existing system identity Search Index Data Reader at Search service scope.
                Exports secretless enhanced connector files. Requires semantic configuration named 'semantic'.
                """,
            "diagnose-search-obo" =>
#if SEARCH_DIAGNOSTICS
                """
                SearchOboDiagnostics.exe --tenant-id <tenant-guid> --admin-client-id <public-client-guid>
                    --environment-id <guid> --user-id <affected-user-Entra-object-guid>
                    (--display-name <connector-display-name> | --connector-name <shared_resource_name>)

                Read-only. Sign in as an administrator in the browser. No Azure CLI or .NET installation needed.
                Run before and after a test-pane question without clicking Create. CHECK means manual verification.
                """,
#else
                """
                diagnose-search-obo --environment-id <guid> --user-id <Entra-object-guid>
                    (--display-name <connector-display-name> | --connector-name <shared_resource_name>)
                    [--tenant-id <tenant-guid> --admin-client-id <public-client-guid>]

                Read-only. Uses Azure CLI unless both browser sign-in options are provided.
                Requires Power Platform admin and Graph read access. Does not create or repair connections.
                """,
#endif
            "provision-search-connector" =>
                """
                provision-search-connector --config <local-json-file> [--apply]

                Preview offline by default. With --apply, use the signed-in Azure CLI tenant to
                create the dedicated applications, verify delegated consent, publish the enhanced
                connector with OBO, and share it with the configured security groups.
                Reads apiDefinition.json and apiProperties.json. Does not change APIM or agents.
                Keep the adjacent .state.json to resume without rotating connector credentials.
                """,
            "publish-search-connector" =>
                """
                publish-search-connector --directory <export-directory> --environment-id <guid>
                    [--display-name <name>] [--existing-connector-name <power-apps-resource-name>]
                    [--on-behalf-of-login]

                Publishes through the Power Platform resource provider, generates a six-month
                OAuth credential, verifies federatedKnowledgeSource metadata, and registers its
                per-connector callback. Requires Azure CLI sign-in and an existing confidential
                OAuth client with admin-consented API scope. Never prints or writes the credential.
                --on-behalf-of-login lets Copilot Studio create each user's connection from their
                sign-in; run enable-connector-obo for the OAuth client first. Without the flag the
                connector is saved with on-behalf-of login disabled.
                """,
            "new-skill" =>
                """
                new-skill --connector apim-a2a|azure-ai-search|graph|office-documents --name <skill-name> --description <text>
                    [--label <display-name>] [--agent-id <apim-agent-id>] [--source <graph-source>]
                    [--directory <skills-folder>]

                Writes <directory>/<name>/SKILL.md (and connector.json for azure-ai-search), then validates
                the whole folder. Existing skills are never overwritten. The description is what the model
                sees before it loads the skill: say what the agent or index knows and when to use it.
                apim-a2a requires --agent-id; graph requires --source mail|calendar|todo|planner|teams|people.
                Default directory: the repository's skills folder.
                """,
            "validate-skills" =>
                "validate-skills [--directory <skills-folder>]",
            "test-adaptive-cards" =>
                """
                test-adaptive-cards
                    [--direct-connect-url-env <variable>]
                    [--bearer-token-env <variable>] [--obo]
                    [--tenant-id-env <variable>] [--client-id-env <variable>]
                    [--client-secret-env <variable>]
                    [--a2a-url-env <variable>] [--a2a-bearer-token-env <variable>]
                    [--agent-id <configured-agent-id>]
                    [--prompt <published-topic-trigger>] [--expected-marker <visible-text>]
                    [--timeout-seconds <10-600>]

                Supply an SDK direct-connect URL, a full A2A runtime URL, or both via environment
                variables. Publish a deterministic topic that sends a real Adaptive Card with
                the marker in a visible TextBlock. Defaults: prompt "show adaptive card test",
                marker "A2A-CARD-PROBE-001", total timeout 300 seconds.

                SDK authentication uses the same delegated-token/OBO options and defaults as
                test-copilot-file-upload (Copilot Studio Client 1.8.77). A2A uses a SEPARATE
                adapter/gateway-audience token; no token is copied between the two paths.
                Without --a2a-bearer-token-env the A2A requests are anonymous (for mock use).
                URLs require HTTPS, except HTTP loopback for A2A. Redirects are not followed.

                A2A checks 1.0/0.3, JSON/SSE, ordinary answer text and card-envelope fallbacks.
                With both paths it also compares card content against the SDK result.
                Set Adapter:AdaptiveCardsEnabled=true on the tested adapter.
                Only safe assertions/counts are printed, never payloads, URLs or credentials.
                No settings, registrations or grants are changed. Browser rendering,
                Action.Submit and native orchestrator pass-through are NOT verified.
                """,
            "test-copilot-file-upload" =>
                """
                test-copilot-file-upload
                    --direct-connect-url-env <variable>
                    [--bearer-token-env <variable>] [--obo]
                    [--tenant-id-env <variable>] [--client-id-env <variable>]
                    [--client-secret-env <variable>] [--timeout-seconds <10-600>]

                Sends an in-memory synthetic TXT attachment using Copilot Studio Client 1.8.77.
                Requires file-grounded facts, a follow-up answer, and a separate no-file control.
                No agent settings, registrations, or consent grants are changed.

                By default the bearer-token variable contains an existing delegated Copilot Studio
                token. With --obo it contains an adapter-audience user token, exchanged using the
                existing backend credentials. If absent in OBO mode, device-code sign-in is used.
                Defaults: COPILOT_STUDIO_BEARER_TOKEN, COPILOT_STUDIO_TENANT_ID,
                COPILOT_STUDIO_CLIENT_ID, COPILOT_STUDIO_CLIENT_SECRET; timeout 300 seconds.
                Connection URLs, credentials, bearer tokens, and answers are not printed.
                A failure is scoped to this agent and candidate payload, not all SDK file input.
                """,
            "register-app" =>
                """
                register-app [--display-name <name>] [--preauthorize-azure-cli] [--admin-consent]
                             [--no-client-secret] [--owner-object-id <object-id>]

                Creates the single-tenant backend API app in the tenant selected by `az login`,
                exposes access_as_user, adds CopilotStudio.Copilots.Invoke, enables the optional
                device-code consent workflow, and creates a one-year OBO client secret unless
                --no-client-secret is supplied for managed-identity federation.
                """,
            "register-spa" =>
                """
                register-spa --api-client-id <backend-application-id>
                             [--display-name <name>] [--redirect-uri <url>] [--admin-consent]
                             [--owner-object-id <object-id>]

                Creates a secretless single-tenant SPA app and grants it delegated access to the
                backend API's access_as_user scope. The redirect URI defaults to
                http://localhost:5173. Admin consent is opt-in.
                """,
            "register-oauth-client" =>
                """
                register-oauth-client --api-client-id <api-application-id>
                                      --display-name <name>
                                      [--api-scope <name>]
                                      [--owner-object-id <object-id>] [--admin-consent]

                Creates a single-tenant confidential OAuth client, grants access to the API's
                selected scope (default access_as_user), and creates its service principal. It intentionally creates
                no credential or redirect URI; add those only after the target platform generates
                its callback and an approved secret store is available.
                """,
            "register-hub" =>
                """
                register-hub --api-client-id <adapter-backend-application-id>
                             [--display-name <name>]
                             [--managed-identity-principal-id <object-id>]
                             [--preauthorize-client-ids <client-id>[,<client-id>...]]
                             [--admin-consent] [--owner-object-id <object-id>]

                Creates the single-tenant API Hub application used by the gateway, exposes its own
                access_as_user scope, and grants it delegated access to the adapter API. Supplying
                the gateway managed identity's object (principal) ID adds a federated identity
                credential so API Management can act as the hub without a client secret. No client
                secret is created. The default display name is foundry-copilot-a2a-hub.
                """,
            "add-federated-credential" =>
                """
                add-federated-credential --client-id <application-id>
                                         --principal-id <managed-identity-object-id>
                                         [--name <credential-name>]

                Adds or verifies a managed-identity federated credential using the active tenant
                issuer and api://AzureADTokenExchange audience. A same-name credential with
                different trust settings is rejected rather than overwritten.
                """,
            "grant-hub-access" =>
                """
                grant-hub-access --client-id <frontend-application-id>
                                 --hub-client-id <hub-application-id>
                                 [--admin-consent]

                Grants an existing frontend registration delegated access to the API Hub's
                access_as_user scope, so the browser requests a hub-audience token. Existing
                adapter permissions and redirect URIs are preserved; remove them separately once
                every caller uses the hub.
                """,
            "update-a2a-cors" =>
                """
                update-a2a-cors --subscription-id <subscription-id> --resource-group <rg>
                  --service-name <apim-name> --api-ids <api-id,api-id> [--apply]

                Defaults to a read-only preview. Adds A2A-Extensions and X-A2A-Extensions
                to allowed/exposed CORS headers without changing origins, authentication or
                routing. Requires an existing API-level CORS policy; writes use ETags and
                verify the complete saved policy. Tokens and policy bodies are never printed.
                """,
            "configure-hub" =>
                """
                configure-hub --subscription-id <subscription-id> --resource-group <rg>
                              --service-name <apim-name>
                              --tenant-id <tenant-id>
                              --hub-client-id <hub-application-id>
                              --adapter-client-id <adapter-application-id>
                              [--backend-url <single-adapter-origin> |
                               --app-service-backend-url <app-service-origin>
                               --dev-tunnel-backend-url <https-devtunnels-origin>
                               --backend-mode <appservice|devtunnel>]
                              [--api-id <id>] [--api-path <path>]
                              [--identity-client-id <user-assigned-identity-client-id>]
                              [--allowed-origins <origin>[,<origin>...]] [--replace]

                Publishes the API Hub API. Callers present a hub-audience delegated token; the
                gateway exchanges it on-behalf-of the same user for an adapter-audience token and
                forwards that to the adapter. The gateway authenticates as the hub through a
                federated identity credential, so no client secret is stored. Discovery operations
                stay public. Requires a managed identity on the API Management service.
                """,
            "set-hub-backend" =>
                """
                set-hub-backend --subscription-id <subscription-id> --resource-group <rg>
                                --service-name <apim-name>
                                --backend-mode <appservice|devtunnel>
                                [--api-id <id>]

                Switches an API created by configure-hub between its preconfigured App Service and
                Dev Tunnel origins by changing only the owned backend-mode named value. Refuses
                unowned APIs and missing backend configuration.
                """,
            "preauthorize-client" =>
                """
                preauthorize-client --api-client-id <api-application-id>
                                    --client-id <client-application-id>
                                    [--scope <scope-name>]

                Preauthorizes a client application for an API's delegated scope, so the client
                receives it without a consent prompt. This is the supported way to let a middle
                tier obtain a scope in the OBO flow without a privileged consent operation. The
                scope defaults to access_as_user. Existing preauthorized entries are preserved,
                and the command is idempotent.
                """,
            "register-web-redirect" =>
                """
                register-web-redirect --client-id <oauth-client-application-id>
                                      --redirect-uri <https-callback>

                Adds one exact HTTPS Web callback while preserving existing callbacks. Credentials,
                query strings, fragments, and non-HTTPS callbacks are rejected. The command is
                idempotent.
                """,
            "register-consent-bypass-app" =>
                """
                register-consent-bypass-app --tenant-id <tenant-id>
                                            [--display-name <name>]
                                            [--admin-consent]

                Creates or verifies a secretless, single-tenant native public-client application
                with only the http://localhost redirect and delegated Power Platform API permission
                CopilotStudio.AdminActions.Invoke. The default display name is
                foundry-copilot-a2a-consent-admin. A conflicting same-name app is never overwritten.
                Tenant-wide admin consent is opt-in; otherwise an authorized administrator can
                consent during the first interactive get/set command.
                """,
            "register-spa-redirect" =>
                """
                register-spa-redirect --tenant-id <tenant-id> --client-id <frontend-application-id>
                                      --redirect-uri <url>

                Adds and verifies a SPA redirect URI on an existing application in the specified
                tenant. Preserves existing redirects, permissions, credentials, and other platforms.
                Uses the current Azure CLI identity; does not create a new registration or grant consent.
                """,
            "delete-app" =>
                """
                delete-app --client-id <application-id>

                Deletes the app registration and its service principal through Azure CLI.
                """,
            "consent" =>
                """
                consent --tenant-id <tenant-id> --client-id <application-id>
                        [--scope <space-separated-scopes>]

                Runs MSAL device-code authentication and records a per-user delegated grant.
                The backend app must have public client flow enabled; register-app configures it.
                """,
            "get-connector-consent-bypass" =>
                """
                get-connector-consent-bypass --tenant-id <tenant-id>
                                             --admin-client-id <admin-application-id>
                                             --environment-id <power-platform-environment-guid>
                                             --bot-id <dataverse-bot-guid>

                Opens an interactive administrator sign-in and reads the standard-harness
                Copilot Studio agent's connector consent-card bypass. The separate single-tenant
                public-client app must use http://localhost and have delegated Power Platform API
                permission CopilotStudio.AdminActions.Invoke. The account must be a Power Platform
                Administrator, AI Administrator, or Global Administrator.
                """,
            "set-connector-consent-bypass" =>
                """
                set-connector-consent-bypass --tenant-id <tenant-id>
                                             --admin-client-id <admin-application-id>
                                             --environment-id <power-platform-environment-guid>
                                             --bot-id <dataverse-bot-guid>
                                             --enabled <true|false>

                Explicitly enables or disables connector consent-card bypass for one
                standard-harness Copilot Studio agent. This per-agent setting affects all users;
                it doesn't create shared credentials, repair stale connections, or bypass
                Microsoft Entra and resource authorization.
                """,
            "grant-foundry-consent" =>
                """
                grant-foundry-consent --tenant-id <tenant-id> --api-client-id <backend-application-id>

                Resolves the Entra service principal for https://ai.azure.com, adds its enabled
                user_impersonation delegated permission to the existing backend registration,
                and grants tenant-wide consent for that resource only. Requires an authorized
                tenant administrator's Azure CLI login. Preserves other permissions and grants;
                does not create an app, rotate credentials, or grant application roles.
                Consumers separately need Foundry Agent Consumer access to the calling agent.
                """,
            "register-foundry-redirect" =>
                """
                register-foundry-redirect --tenant-id <tenant-id>
                                         --api-client-id <backend-application-id>
                                         --redirect-uri <generated-azure-apim-consent-callback>

                Adds only the actual callback returned for a new native Foundry OAuth connection
                as a Web redirect on the existing access_as_user backend. Accepts HTTPS callbacks
                on the Azure APIM consent domain. Preserves existing Web settings and redirects,
                does not change credentials or permissions, and does not create an application.
                Native end-user connection consent is a separate step after attaching the tool.
                """,
            "run-adapter" =>
                """
                run-adapter --tenant-id <tenant-id> --client-id <application-id>
                            --direct-connect-url <Copilot-Studio-connection-string>
                            [--client-secret-env <name>] [--urls <url>]
                            [--public-base-url <url>] [--allowed-origin <origin>]
                            [--adapter-project <path>]

                Reads the client secret from COPILOT_STUDIO_CLIENT_SECRET by default. It is
                intentionally not accepted as an argument, because command lines are observable.
                """,
            "test-adapter" =>
                """
                test-adapter [--base-url <url>] [--expected-output-pattern <regex>]
                             [--tenant-id <tenant> --client-id <application-id>]
                             [--bearer-token-env <name>]

                Checks the agent card and sends one A2A 1.0 message. For an authenticated adapter,
                tenant plus client id acquires an access_as_user token by device code. An existing
                bearer token can instead be read from a named environment variable.
                """,
            "run-mock" =>
                """
                run-mock [--urls <url>] [--public-base-url <url>]
                         [--allowed-origin <origin>] [--adapter-project <path>]

                Starts the mock backend in explicit anonymous-development mode. This mode cannot
                be enabled accidentally for the live Copilot Studio backend.
                """,
            "start-tunnel" =>
                """
                start-tunnel [--port <port>] [--tunnel-id <persistent-tunnel-id>]

                Runs `devtunnel host --allow-anonymous` for the local adapter port. Supply a
                tunnel ID to keep the APIM backend URL stable across local sessions.
                """,
            "configure-citadel" =>
                """
                configure-citadel --resource-group <name> --service-name <existing-apim>
                                  --backend-url <https-dev-tunnel-or-adapter-base-url>
                                  --tenant-id <tenant-id> --api-client-id <backend-client-id>
                                  [--subscription-id <id>]
                                  [--allowed-origin <origin> |
                                   --allowed-origins <comma-separated-origins>]
                                  [--api-id <id>] [--api-path <path>]
                                  [--agent-ids <comma-separated-specialist-ids>] [--replace]

                Defaults to a separate copilot-studio-local API and browser origin
                http://localhost:5173. Pass --allowed-origin http://localhost:5174 for
                Orchestrator Chat, or --allowed-origins for multiple approved browser origins.
                Creates no APIM service or app registrations. Only APIs owned by this command
                may be updated, and only with --replace. Existing hosted APIs are untouched.
                Optional configured Copilot Studio or Foundry agents each receive a separate
                card/runtime API beneath <api-path>/a2a-agents/<id>. Set Adapter:PublicBaseUrl and the frontend's
                VITE_GATEWAY_BASE_URL to the printed gateway API base URL, including its path.
                Uses the current Azure CLI login for management operations. No client secret
                or delegated user token is stored in APIM; Authorization is forwarded unchanged.
                """,
            "test-citadel" =>
                """
                test-citadel --base-url <https-gateway-api-base-url>
                             --bearer-token-env <environment-variable-name>
                             --agent-id <agent-id> --prompt <text>
                             --expected-output-pattern <regex>
                             [--allowed-origin <origin>] [--require-obo]
                             [--specialist-route | --chain-target <specialist-id>]
                             [--require-native-callback]

                Checks the gateway's card and catalog, CORS preflight, unauthenticated rejection,
                streamed A2A answer, and caller-scoped trace. --require-obo also requires an
                on_behalf_of trace span. The token must target the backend API, not APIM or
                Power Platform. Keep token values in the environment, never command arguments.
                --specialist-route invokes the target-bound endpoint that native agents use.
                --chain-target selects a configured Foundry or Copilot Studio orchestrator target.
                --require-native-callback additionally requires an observed successful specialist
                execution in the same trace, not merely a generated answer or a requested target.
                """,
            "test-foundry" =>
                """
                test-foundry --adapter-url <url> --project-endpoint <url>
                             --resource-group <name> --account-name <name>
                             --project-name <name> --model-deployment <name>
                             [--connection-name <name>] [--agent-name <name>]
                             [--expected-output-pattern <regex>] [--prompt <text>]

                Creates or updates an unauthenticated remote-A2A connection and prompt agent,
                invokes it, and requires matching A2A tool output.
                """,
            "enable-foundry-a2a" =>
                """
                enable-foundry-a2a --agent-url <Foundry-agent-or-responses-url>
                                   --description <text> --skill-id <id>
                                   --skill-name <name> --skill-description <text>
                                   [--card-version <version>] [--replace-card]
                                   [--smoke-prompt <text>]

                Enables the responses and A2A protocols on an existing Foundry prompt agent,
                publishes the explicitly supplied agent card, and verifies its discovery URL.
                Existing cards are preserved unless --replace-card is specified. A smoke prompt
                also verifies a live A2A JSON-RPC 1.0 call.
                """,
            "configure-foundry-chain" =>
                """
                configure-foundry-chain --agent-url <Foundry-agent-url>
                                        --adapter-url <public-adapter-or-gateway-base-url>
                                        --audience <adapter-application-id-uri>
                                        --tenant-id <tenant-id>
                                        --subscription-id <subscription-id>
                                        --resource-group <name> --account-name <name>
                                        --project-name <name> --target-agent-id <id>
                                        --target-agent-name <display-name>
                                        [--auth-mode <oauth|user-entra-token|project-managed-identity>]
                                        [--oauth-client-id <application-id>]
                                        [--oauth-client-secret-env <name>]
                                        [--reuse-connection]
                                        [--prepare-connection]
                                        [--replace-connection-name <old-connection>]
                                        [--connection-name <name>] [--smoke-prompt <text>]

                Creates an authenticated remote-A2A connection to one target-specific adapter
                route, then publishes a new version of the existing Foundry prompt agent. The
                current Azure Developer CLI login bootstraps projects with no existing connections.
                Model, instructions, description, and metadata are preserved. A2A tools whose
                project connection no longer exists are pruned so a replaced connection does not
                leave a dangling reference.
                OAuth identity passthrough is the default and requires --oauth-client-id. The
                client secret is read from FOUNDRY_A2A_OAUTH_CLIENT_SECRET by default. The command
                prints Foundry's redirect URL, which must be registered before user authorization.
                OAuth needs a connector gateway and interactive consent; when that infrastructure
                is unavailable the tool call fails inside Foundry with "Received 500 from a service
                request" and no consent link appears.
                project-managed-identity avoids the connector gateway and consent entirely by
                calling the target as the project identity, at the cost of end-user identity
                passthrough. UserEntraToken remains available for supported managed Microsoft
                services.
                --reuse-connection attaches an existing named project connection without reading
                or replacing its credentials. Its target, authentication mode, delegated OAuth
                scope, and connector metadata must match the requested specialist endpoint.
                --replace-connection-name replaces this agent's old tool reference for the same
                specialist, without deleting the shared project connection. Create a NEW OAuth
                connection when migrating from a tunnel to Citadel; reuse does not retarget it.
                --prepare-connection creates and reads back a new connection without publishing
                an agent version. Register its real generated callback before attaching with
                --reuse-connection. Creation follows the documented Custom OAuth ARM contract;
                metadata is not proof of native user consent or successful specialist execution.
                Existing OAuth connections are never overwritten by the creation path.
                """,
            _ => $"Unknown command '{command}'."
        };

        context.Out.WriteLine(help);
    }
}
