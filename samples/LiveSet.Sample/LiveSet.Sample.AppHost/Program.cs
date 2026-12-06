var builder = DistributedApplication.CreateBuilder(args);

const string databaseName = "liveset";
const int samplePort = 5180;

// Dev-only password, same as the old compose file. It is a parameter so Electric's URL and
// the Npgsql connection string stay in lockstep when it changes.
var user = builder.AddParameter("postgres-user", "postgres");
var password = builder.AddParameter("postgres-password", "postgres", secret: true);

var postgres = builder.AddPostgres("postgres", userName: user, password: password)
    .WithImage("postgres", "16")
    .WithArgs("-c", "wal_level=logical", "-c", "max_replication_slots=10", "-c", "max_wal_senders=10")
    // schema.sql runs once, into this database, the first time the volume is empty.
    // AddDatabase creates the same database afterwards and ignores "already exists".
    .WithEnvironment("POSTGRES_DB", databaseName)
    .WithInitFiles("../schema.sql")
    .WithDataVolume("liveset-sample-pgdata");

var database = postgres.AddDatabase("liveset", databaseName);

// Electric runs secured: only the server knows the secret (generated once, kept in user secrets).
var electricSecret = builder.AddParameter("electric-secret", new GenerateParameterDefault { MinLength = 32, Special = false }, secret: true, persist: true);

var electric = builder.AddContainer("electric", "electricsql/electric", "latest")
    .WithHttpEndpoint(targetPort: 3000, name: "http", isProxied: false)
    .WithEnvironment("ELECTRIC_SECRET", electricSecret)
    .WithEnvironment(ctx =>
    {
        var pgEndpoint = postgres.Resource.PrimaryEndpoint;
        ctx.EnvironmentVariables["DATABASE_URL"] = ReferenceExpression.Create(
            $"postgresql://{user.Resource}:{password.Resource}@{pgEndpoint.Property(EndpointProperty.Host)}:{pgEndpoint.Property(EndpointProperty.Port)}/{databaseName}?sslmode=disable");
    })
    .WithHttpHealthCheck("/v1/health")
    .WaitFor(database);

builder.AddProject<Projects.LiveSet_Sample>("sample", o => o.ExcludeLaunchProfile = true)
    .WithReference(database, connectionName: "Postgres")
    .WaitFor(database)
    .WaitFor(electric)
    .WithHttpEndpoint(port: samplePort, targetPort: samplePort, name: "http", isProxied: false)
    .WithEnvironment("ASPNETCORE_URLS", "http://+:" + samplePort)
    .WithEnvironment("ASPNETCORE_ENVIRONMENT", "Development")
    .WithEnvironment("Electric__Url", electric.GetEndpoint("http"))
    .WithEnvironment("Electric__Secret", electricSecret);

builder.Build().Run();
