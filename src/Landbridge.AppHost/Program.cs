using System.Security.Cryptography;
using Aspire.Hosting.Docker.Resources.ServiceNodes;

var builder = DistributedApplication.CreateBuilder(args);
var isPublish = builder.ExecutionContext.IsPublishMode;
var aspNetEnvironment = isPublish ? "Production" : "Development";

var compose = builder.AddDockerComposeEnvironment("compose")
    .WithDashboard(enabled: false)
    .ConfigureComposeFile(composeFile =>
    {
        composeFile.AddVolume(new Volume
        {
            Name = "landbridge-v2-server-keys",
            Driver = "local",
        });
        composeFile.AddVolume(new Volume
        {
            Name = "landbridge-v2-dashboard-keys",
            Driver = "local",
        });
    });

var registryEndpoint = builder.Configuration["REGISTRY_ENDPOINT"] ?? "ghcr.io";
var registryRepository = builder.Configuration["REGISTRY_REPOSITORY"] ?? "vezaynk/landbridge";
var imageTag = builder.Configuration["IMAGE_TAG"] ?? "latest";
var registry = builder.AddContainerRegistry("ghcr", registryEndpoint, registryRepository);
_ = compose;

const int serverPort = 5050;
const int dashboardPort = 5080;
const int relayPort = 5100;
const int previewPort = 5200;
const int previewHealthPort = 5202;
const int classifierPort = 5310;
const int electricPort = 5320;
const string containerKeysDir = "/home/app/.landbridge/keys";

string serverUrl = $"http://127.0.0.1:{serverPort}";
string serverListenUrl = $"http://+:{serverPort}";
string dashboardUrl = $"http://127.0.0.1:{dashboardPort}";
string dashboardListenUrl = $"http://+:{dashboardPort}";
string relayWsUrl = $"ws://127.0.0.1:{relayPort}/tunnel";
string relayListenUrl = $"http://+:{relayPort}";
string previewHealthListenUrl = isPublish ? $"http://+:{previewHealthPort}" : $"http://127.0.0.1:{previewHealthPort}";
string classifierListenUrl = $"http://+:{classifierPort}";
string classifierWebhookUrl = $"http://127.0.0.1:{classifierPort}/classify";
string electricUrl = $"http://127.0.0.1:{electricPort}";

var pgPassword = builder.AddParameter("postgres-password", secret: true);

var postgres = builder.AddPostgres("postgres", password: pgPassword)
    .WithDataVolume("landbridge-v2-pgdata")
    .WithArgs("-c", "wal_level=logical", "-c", "max_replication_slots=10", "-c", "max_wal_senders=10");

var landbridgeDb = postgres.AddDatabase("landbridge");

var electric = builder.AddContainer("electric", "electricsql/electric", "latest")
    .WithHttpEndpoint(port: electricPort, targetPort: 3000, name: "http", isProxied: false)
    .WithEnvironment(ctx =>
    {
        var pgEndpoint = postgres.Resource.PrimaryEndpoint;
        ctx.EnvironmentVariables["DATABASE_URL"] = ReferenceExpression.Create(
            $"postgresql://postgres:{pgPassword.Resource}@{pgEndpoint.Property(EndpointProperty.Host)}:{pgEndpoint.Property(EndpointProperty.Port)}/landbridge?sslmode=disable");
    })
    .WaitFor(landbridgeDb);

var classifier = builder.AddProject<Projects.Landbridge_Classifier>("classifier", o => o.ExcludeLaunchProfile = true)
    .WithContainerRegistry(registry)
    .WithRemoteImageTag(imageTag)
    .WithHttpEndpoint(port: classifierPort, targetPort: classifierPort, name: "http", isProxied: false)
    .WithEnvironment("ASPNETCORE_URLS", classifierListenUrl)
    .WithEnvironment("ASPNETCORE_ENVIRONMENT", aspNetEnvironment)
    .WithEnvironment("Classifier__InitialMode", "ApproveAll");

var server = builder.AddProject<Projects.Landbridge_Server>("server", o => o.ExcludeLaunchProfile = true)
    .WithContainerRegistry(registry)
    .WithRemoteImageTag(imageTag)
    .WithReference(landbridgeDb)
    .WaitFor(landbridgeDb)
    .WaitFor(electric)
    .WaitFor(classifier)
    .WithHttpEndpoint(port: serverPort, targetPort: serverPort, name: "http", isProxied: false)
    .WithEnvironment("ASPNETCORE_URLS", serverListenUrl)
    .WithEnvironment("ASPNETCORE_ENVIRONMENT", aspNetEnvironment);

var relay = builder.AddProject<Projects.Landbridge_Relay>("relay", o => o.ExcludeLaunchProfile = true)
    .WithContainerRegistry(registry)
    .WithRemoteImageTag(imageTag)
    .WaitFor(server)
    .WithHttpEndpoint(port: relayPort, targetPort: relayPort, name: "http", isProxied: false)
    .WithEnvironment("ASPNETCORE_URLS", relayListenUrl)
    .WithEnvironment("ASPNETCORE_ENVIRONMENT", aspNetEnvironment);

var preview = builder.AddProject<Projects.Landbridge_Preview>("preview", o => o.ExcludeLaunchProfile = true)
    .WithContainerRegistry(registry)
    .WithRemoteImageTag(imageTag)
    .WaitFor(server)
    .WaitFor(relay)
    .WithEndpoint(port: previewPort, targetPort: previewPort, scheme: "http", name: "gateway", isExternal: isPublish, isProxied: false)
    .WithHttpEndpoint(port: previewHealthPort, targetPort: previewHealthPort, name: "health", isProxied: false)
    .WithEnvironment("ASPNETCORE_URLS", previewHealthListenUrl)
    .WithEnvironment("ASPNETCORE_ENVIRONMENT", aspNetEnvironment)
    .WithEnvironment("Preview__ListenPort", previewPort.ToString());

var dashboard = builder.AddProject<Projects.Landbridge_Dashboard>("dashboard", o => o.ExcludeLaunchProfile = true)
    .WithContainerRegistry(registry)
    .WithRemoteImageTag(imageTag)
    .WaitFor(server)
    .WaitFor(electric)
    .WithHttpEndpoint(port: dashboardPort, targetPort: dashboardPort, name: "http", isProxied: false)
    .WithEnvironment("ASPNETCORE_URLS", dashboardListenUrl)
    .WithEnvironment("ASPNETCORE_ENVIRONMENT", aspNetEnvironment);

if (isPublish)
{
    var operatorApiKeyParam = builder.AddParameter("operator-api-key", secret: true);
    var operatorPassphraseParam = builder.AddParameter("operator-passphrase", secret: true);
    var electricSecretParam = builder.AddParameter("electric-secret", secret: true);
    var publicServerUrlParam = builder.AddParameter("public-server-url");
    var publicDashboardUrlParam = builder.AddParameter("public-dashboard-url");
    var publicRelayWsUrlParam = builder.AddParameter("public-relay-ws-url");
    var previewDomainParam = builder.AddParameter("preview-domain");
    var trustedProxyCidrsParam = builder.AddParameter("trusted-proxy-cidrs", "127.0.0.0/8,::1/128");

    var electricHttp = electric.GetEndpoint("http");
    var classifierHttp = classifier.GetEndpoint("http");
    var serverHttp = server.GetEndpoint("http");

    electric.WithEnvironment("ELECTRIC_SECRET", electricSecretParam);

    classifier.WithEnvironment("Landbridge__TrustedProxyCidrs", trustedProxyCidrsParam);

    server
        .WithEnvironment("Landbridge__DataProtectionKeysDir", containerKeysDir)
        .WithEnvironment("Electric__Url", electricHttp)
        .WithEnvironment("Electric__Secret", electricSecretParam)
        .WithEnvironment("Landbridge__ClassifierWebhookUrl", ReferenceExpression.Create($"{classifierHttp}/classify"))
        .WithEnvironment("Landbridge__OperatorApiKey", operatorApiKeyParam)
        .WithEnvironment("Landbridge__OperatorPassphrase", operatorPassphraseParam)
        .WithEnvironment("Landbridge__PublicServerUrl", publicServerUrlParam)
        .WithEnvironment("Landbridge__PublicDashboardUrl", publicDashboardUrlParam)
        .WithEnvironment("Landbridge__RelayWsUrl", publicRelayWsUrlParam)
        .WithEnvironment("Landbridge__TrustForwardedHeaders", "true")
        .WithEnvironment("Landbridge__TrustedProxyCidrs", trustedProxyCidrsParam)
        .PublishAsDockerComposeService((_, service) =>
        {
            service.AddVolume(new Volume
            {
                Name = "landbridge-v2-server-keys",
                Source = "landbridge-v2-server-keys",
                Target = containerKeysDir,
                Type = "volume",
                ReadOnly = false,
            });
        });

    relay
        .WithEnvironment("Landbridge__ServerUrl", serverHttp)
        .WithEnvironment("Landbridge__TrustedProxyCidrs", trustedProxyCidrsParam);

    preview
        .WithEnvironment("Preview__Domain", previewDomainParam)
        .WithEnvironment("Landbridge__ServerUrl", serverHttp)
        .WithEnvironment("Landbridge__RelayWsUrl", publicRelayWsUrlParam)
        .WithEnvironment("Landbridge__OperatorApiKey", operatorApiKeyParam)
        .WithEnvironment("Landbridge__TrustedProxyCidrs", trustedProxyCidrsParam);

    dashboard
        .WithEnvironment("Landbridge__DataProtectionKeysDir", containerKeysDir)
        .WithEnvironment("Electric__Url", electricHttp)
        .WithEnvironment("Electric__Secret", electricSecretParam)
        .WithEnvironment("Landbridge__ServerUrl", serverHttp)
        .WithEnvironment("Landbridge__PublicServerUrl", publicServerUrlParam)
        .WithEnvironment("Landbridge__OperatorApiKey", operatorApiKeyParam)
        .WithEnvironment("Landbridge__OperatorPassphrase", operatorPassphraseParam)
        .WithEnvironment("Landbridge__TrustForwardedHeaders", "true")
        .WithEnvironment("Landbridge__TrustedProxyCidrs", trustedProxyCidrsParam)
        .PublishAsDockerComposeService((_, service) =>
        {
            service.AddVolume(new Volume
            {
                Name = "landbridge-v2-dashboard-keys",
                Source = "landbridge-v2-dashboard-keys",
                Target = containerKeysDir,
                Type = "volume",
                ReadOnly = false,
            });
        });
}
else
{
    var localOperatorApiKey = builder.Configuration["Landbridge:OperatorApiKey"]
        ?? Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));

    electric.WithEnvironment("ELECTRIC_INSECURE", "true");

    server
        .WithEnvironment("Electric__Url", electricUrl)
        .WithEnvironment("Landbridge__ClassifierWebhookUrl", classifierWebhookUrl)
        .WithEnvironment("Landbridge__OperatorApiKey", localOperatorApiKey)
        .WithEnvironment("Landbridge__PublicServerUrl", serverUrl)
        .WithEnvironment("Landbridge__PublicDashboardUrl", dashboardUrl)
        .WithEnvironment("Landbridge__RelayWsUrl", relayWsUrl);

    relay.WithEnvironment("Landbridge__ServerUrl", serverUrl);

    preview
        .WithEnvironment("Preview__Domain", "preview.localhost")
        .WithEnvironment("Landbridge__ServerUrl", serverUrl)
        .WithEnvironment("Landbridge__RelayWsUrl", relayWsUrl)
        .WithEnvironment("Landbridge__OperatorApiKey", localOperatorApiKey);

    dashboard
        .WithEnvironment("Electric__Url", electricUrl)
        .WithEnvironment("Landbridge__ServerUrl", serverUrl)
        .WithEnvironment("Landbridge__PublicServerUrl", serverUrl)
        .WithEnvironment("Landbridge__OperatorApiKey", localOperatorApiKey);
}

builder.Build().Run();
