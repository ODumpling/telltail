using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace TellTail.IntegrationTests;

/// <summary>The test factory itself: starting and stopping servers must not fail tests by chance.</summary>
public sealed class TellTailFactoryTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // See TestEnvironment: watched config files use up Linux's inotify instances once many servers are alive, and the next
    // one fails to build.
    [Fact]
    public async Task Servers_do_not_watch_their_config_files()
    {
        await using var server = new TellTailFactory();

        var config = (IConfigurationRoot)server.Services.GetRequiredService<IConfiguration>();
        var files = config.Providers.OfType<FileConfigurationProvider>().ToList();
        Assert.NotEmpty(files);
        Assert.All(files, f => Assert.False(f.Source.ReloadOnChange, f.Source.Path));
    }

    // The app stops and disposes its own host once stopping is requested; the factory must not stop it a second time.
    [Fact]
    public async Task A_server_that_stopped_itself_disposes_cleanly()
    {
        var server = TellTailFactory.With(new Dictionary<string, string>
        {
            ["Ingest:Syslog:Listeners:0:Protocol"] = "Tcp",
            ["Ingest:Syslog:Listeners:0:Port"] = "0",
            ["Ingest:Syslog:Listeners:0:Address"] = "127.0.0.1",
        });
        using var client = server.CreateClient();
        Assert.True((await client.GetAsync("/health/live", Ct)).IsSuccessStatusCode);

        server.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
        await server.ServicesDisposed.WaitAsync(TimeSpan.FromSeconds(60), Ct);

        await server.DisposeAsync();
    }

    // The app logs a failed start and returns, which the factory took for a start; stopping that host then threw
    // ArgumentNullException ('source') from inside Host.StopAsync, hiding why it failed.
    [Fact]
    public async Task A_server_that_fails_to_start_says_why_and_disposes_cleanly()
    {
        var server = TellTailFactory.With(
            new Dictionary<string, string>(),
            services => services.AddSingleton<IHostedService>(_ => throw new InvalidOperationException("Not today.")));

        var error = Assert.Throws<InvalidOperationException>(() => server.CreateClient());
        Assert.Contains("stopped while starting", error.Message);
        Assert.Equal("Not today.", error.InnerException?.Message);

        await server.DisposeAsync();
    }

    // Disposing stops the server once, through the app: its hosted services are stopped once each.
    [Fact]
    public async Task Disposing_stops_the_server_once()
    {
        var stops = 0;
        var server = TellTailFactory.With(
            new Dictionary<string, string>(),
            services => services.AddSingleton<IHostedService>(new Stopping(() => Interlocked.Increment(ref stops))));
        using var client = server.CreateClient();
        Assert.True((await client.GetAsync("/health/live", Ct)).IsSuccessStatusCode);

        await server.DisposeAsync();

        Assert.Equal(1, Volatile.Read(ref stops));
    }

    // The app logs an error stopping and returns: disposing the factory still fails the test with it.
    [Fact]
    public async Task An_error_stopping_the_server_fails_disposing_it()
    {
        var server = TellTailFactory.With(
            new Dictionary<string, string>(),
            services => services.AddSingleton<IHostedService>(new Stopping(() => throw new InvalidOperationException("Not now."))));
        _ = server.Services;

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => server.DisposeAsync().AsTask());
        Assert.Equal("Not now.", error.InnerException?.Message);
    }

    // The app logs a failed dispose and returns; the services disposed after the failing one never are, so disposing the
    // factory waited the full minute for them and then reported a timeout.
    [Fact]
    public async Task An_error_disposing_the_server_fails_disposing_it_at_once()
    {
        var server = TellTailFactory.With(
            new Dictionary<string, string>(),
            services => services.AddSingleton<IHostedService, NotDisposable>());
        _ = server.Services;

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var error = await Assert.ThrowsAnyAsync<Exception>(() => server.DisposeAsync().AsTask());

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), $"Took {watch.Elapsed}.");

        // On Windows the stores left undisposed also keep the data folder from being deleted.
        var errors = error is AggregateException all ? all.InnerExceptions : [error];
        var disposeError = Assert.Single(errors, e => e.Message.Contains("failed to dispose", StringComparison.Ordinal));
        Assert.Equal("Not disposable.", disposeError.InnerException?.Message);
        Assert.DoesNotContain(errors, e => e.Message.Contains("within a minute", StringComparison.Ordinal));
    }

    private sealed class NotDisposable : IHostedService, IDisposable
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public void Dispose() => throw new InvalidOperationException("Not disposable.");
    }

    private sealed class Stopping(Action stop) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken)
        {
            stop();
            return Task.CompletedTask;
        }
    }
}
