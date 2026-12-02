using System.Security.Cryptography;

var builder = DistributedApplication.CreateBuilder(args);

const int serverPort = 5050;
const int dashboardPort = 5080;
const int relayPort = 5100;
const int previewPort = 5200;
const int previewHealthPort = 5202;
const int classifierPort = 5310;
const int electricPort = 5320;

string serverUrl = $"http://127.0.0.1:{serverPort}";
string serverListenUrl = $"http://+:{serverPort}";
string dashboardUrl = $"http://127.0.0.1:{dashboardPort}";
string dashboardListenUrl = $"http://+:{dashboardPort}";
string relayWsUrl = $"ws://127.0.0.1:{relayPort}/tunnel";
string relayListenUrl = $"http://+:{relayPort}";
string previewHealthListenUrl = $"http://127.0.0.1:{previewHealthPort}";
string classifierListenUrl = $"http://+:{classifierPort}";
string classifierWebhookUrl = $"http://127.0.0.1:{classifierPort}/classify";
string electricUrl = $"http://127.0.0.1:{electricPort}";

var operatorApiKey = builder.Configuration["Landbridge:OperatorApiKey"]
    ?? Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));

var pgPassword = builder.AddParameter("postgres-password", secret: true);

var postgres = builder.AddPostgres("postgres", password: pgPassword)
    .WithDataVolume("landbridge-v2-pgdata")
    .WithArgs("-c", "wal_level=logical", "-c", "max_replication_slots=10", "-c", "max_wal_senders=10");

var landbridgeDb = postgres.AddDatabase("landbridge");

var electric = builder.AddContainer("electric", "electricsql/electric", "latest")
    .WithHttpEndpoint(port: electricPort, targetPort: 3000, name: "http", isProxied: false)
    .WithEnvironment("ELECTRIC_INSECURE", "true")
    .WithEnvironment(ctx =>
    {
        var pgEndpoint = postgres.Resource.PrimaryEndpoint;
        ctx.EnvironmentVariables["DATABASE_URL"] = ReferenceExpression.Create(
            $"postgresql://postgres:{pgPassword.Resource}@{pgEndpoint.Property(EndpointProperty.Host)}:{pgEndpoint.Property(EndpointProperty.Port)}/landbridge?sslmode=disable");
    })
    .WaitFor(landbridgeDb);

var classifier = builder.AddProject<Projects.Landbridge_Classifier>("classifier", o => o.ExcludeLaunchProfile = true)
    .WithHttpEndpoint(port: classifierPort, targetPort: classifierPort, isProxied: false)
    .WithEnvironment("ASPNETCORE_URLS", classifierListenUrl)
    .WithEnvironment("ASPNETCORE_ENVIRONMENT", "Development")
    .WithEnvironment("Classifier__InitialMode", "ApproveAll");

var server = builder.AddProject<Projects.Landbridge_Server>("server", o => o.ExcludeLaunchProfile = true)
    .WithReference(landbridgeDb)
    .WaitFor(landbridgeDb)
    .WaitFor(electric)
    .WaitFor(classifier)
    .WithHttpEndpoint(port: serverPort, targetPort: serverPort, isProxied: false)
    .WithEnvironment("ASPNETCORE_URLS", serverListenUrl)
    .WithEnvironment("ASPNETCORE_ENVIRONMENT", "Development")
    .WithEnvironment("Electric__Url", electricUrl)
    .WithEnvironment("Landbridge__OperatorApiKey", operatorApiKey)
    .WithEnvironment("Landbridge__PublicServerUrl", serverUrl)
    .WithEnvironment("Landbridge__PublicDashboardUrl", dashboardUrl)
    .WithEnvironment("Landbridge__RelayWsUrl", relayWsUrl)
    .WithEnvironment("Landbridge__ClassifierWebhookUrl", classifierWebhookUrl);

var relay = builder.AddProject<Projects.Landbridge_Relay>("relay", o => o.ExcludeLaunchProfile = true)
    .WaitFor(server)
    .WithHttpEndpoint(port: relayPort, targetPort: relayPort, isProxied: false)
    .WithEnvironment("ASPNETCORE_URLS", relayListenUrl)
    .WithEnvironment("ASPNETCORE_ENVIRONMENT", "Development")
    .WithEnvironment("Landbridge__ServerUrl", serverUrl);

var preview = builder.AddProject<Projects.Landbridge_Preview>("preview", o => o.ExcludeLaunchProfile = true)
    .WaitFor(server)
    .WaitFor(relay)
    .WithHttpEndpoint(port: previewHealthPort, targetPort: previewHealthPort, isProxied: false)
    .WithEnvironment("ASPNETCORE_URLS", previewHealthListenUrl)
    .WithEnvironment("ASPNETCORE_ENVIRONMENT", "Development")
    .WithEnvironment("Preview__ListenPort", previewPort.ToString())
    .WithEnvironment("Preview__Domain", "preview.localhost")
    .WithEnvironment("Landbridge__ServerUrl", serverUrl)
    .WithEnvironment("Landbridge__RelayWsUrl", relayWsUrl)
    .WithEnvironment("Landbridge__OperatorApiKey", operatorApiKey);

var dashboard = builder.AddProject<Projects.Landbridge_Dashboard>("dashboard", o => o.ExcludeLaunchProfile = true)
    .WaitFor(server)
    .WaitFor(electric)
    .WithHttpEndpoint(port: dashboardPort, targetPort: dashboardPort, isProxied: false)
    .WithEnvironment("ASPNETCORE_URLS", dashboardListenUrl)
    .WithEnvironment("ASPNETCORE_ENVIRONMENT", "Development")
    .WithEnvironment("Electric__Url", electricUrl)
    .WithEnvironment("Landbridge__ServerUrl", serverUrl)
    .WithEnvironment("Landbridge__PublicServerUrl", serverUrl)
    .WithEnvironment("Landbridge__OperatorApiKey", operatorApiKey);

_ = classifier;
_ = preview;
_ = dashboard;

builder.Build().Run();
