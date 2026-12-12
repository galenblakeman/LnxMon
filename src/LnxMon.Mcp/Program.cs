using System.Reflection;

internal static class McpProgram
{
    internal static async Task<int> Main(string[] args)
    {
        var version = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? "unknown";
        if (args is ["--version"])
        {
            Console.WriteLine(version);
            return 0;
        }

        if (args.Length != 0)
        {
            Console.Error.WriteLine("Usage: lnxmon-mcp [--version]");
            return 2;
        }

        if (!OperatingSystem.IsLinux())
        {
            Console.Error.WriteLine("LnxMon MCP requires Linux.");
            return 1;
        }

        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += Cancel;
        try
        {
            await new StdioServer(version).RunAsync(Console.In, stop.Token);
            return 0;
        }
        finally
        {
            Console.CancelKeyPress -= Cancel;
        }

        void Cancel(object? sender, ConsoleCancelEventArgs e)
        {
            e.Cancel = true;
            stop.Cancel();
        }
    }
}
