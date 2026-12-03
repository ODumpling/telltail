var builder = DistributedApplication.CreateBuilder(args);

var server = builder.AddDotnetProject("server", "../TellTail.Server/TellTail.Server.csproj")
    .WithHttpHealthCheck("/health/ready");

// Opt in with `-- --ClickHouse=true` (or ClickHouse=true in config): the server stores events in a ClickHouse container.
if (bool.TryParse(builder.Configuration["ClickHouse"], out var useClickHouse) && useClickHouse)
{
    var password = builder.AddParameter("clickhouse-password", new GenerateParameterDefault { MinLength = 16, Special = false }, secret: true);
    var clickHouse = builder.AddContainer("clickhouse", "clickhouse/clickhouse-server", "25.8")
        .WithEnvironment("CLICKHOUSE_USER", "telltail")
        .WithEnvironment("CLICKHOUSE_PASSWORD", password)
        .WithHttpEndpoint(targetPort: 8123, name: "http")
        .WithHttpHealthCheck("/ping", endpointName: "http")
        .WithVolume("telltail-clickhouse", "/var/lib/clickhouse");
    var http = clickHouse.GetEndpoint("http");

    server
        .WithEnvironment("Storage__Provider", "ClickHouse")
        .WithEnvironment(
            "Storage__ClickHouse__ConnectionString",
            ReferenceExpression.Create(
                $"Host={http.Property(EndpointProperty.Host)};Port={http.Property(EndpointProperty.Port)};Protocol=http;Database=telltail;Username=telltail;Password={password}"))
        .WaitFor(clickHouse);
}

// Opt in with `dotnet run --project src/TellTail.AppHost -- --Metadata:Provider=Postgres`: metadata in a Postgres container.
if (string.Equals(builder.Configuration["Metadata:Provider"], "Postgres", StringComparison.OrdinalIgnoreCase))
{
    var metadata = builder.AddPostgres("postgres").AddDatabase("metadata", "telltail");
    server.WithEnvironment("Metadata__Provider", "Postgres")
        .WithEnvironment("Metadata__ConnectionString", metadata)
        .WaitFor(metadata);
}

builder.AddViteApp("web", "../../web")
    .WithPnpm()
    .WithReference(server)
    .WaitFor(server)
    .WithExternalHttpEndpoints();

builder.Build().Run();
