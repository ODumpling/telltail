var builder = DistributedApplication.CreateBuilder(args);

var server = builder.AddDotnetProject("server", "../TellTail.Server/TellTail.Server.csproj")
    .WithHttpHealthCheck("/health/ready");

builder.AddViteApp("web", "../../web")
    .WithPnpm()
    .WithReference(server)
    .WaitFor(server)
    .WithExternalHttpEndpoints();

builder.Build().Run();
