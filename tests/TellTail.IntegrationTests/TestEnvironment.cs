using System.Runtime.CompilerServices;

namespace TellTail.IntegrationTests;

internal static class TestEnvironment
{
    /// <summary>
    /// Every test host (and server process the tests start) would watch its config files and web root with inotify; hundreds
    /// of hosts run out of Linux's default 128 instances per user, and a host then fails to start (#222). Tests never change
    /// config files, so turn reloading off and poll the web root instead.
    /// </summary>
    [ModuleInitializer]
    internal static void DontWatchFiles()
    {
        Environment.SetEnvironmentVariable("DOTNET_hostBuilder__reloadConfigOnChange", "false");
        Environment.SetEnvironmentVariable("DOTNET_USE_POLLING_FILE_WATCHER", "true");
    }
}
