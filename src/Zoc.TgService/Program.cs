using System.Text;

namespace Zoc.TgService;

internal static class Program
{
    private static int Main(string[] args)
    {
        var configPath = GetOption(args, "--config");
        if (string.IsNullOrWhiteSpace(configPath))
        {
            Console.Error.WriteLine("Usage: ZocTgService.exe --config <path> [--console]");
            return 2;
        }

        if (!File.Exists(configPath))
        {
            Console.Error.WriteLine("Config not found: " + configPath);
            return 3;
        }

        if (args.Contains("--console", StringComparer.OrdinalIgnoreCase))
        {
            return RunConsole(configPath);
        }

        return ServiceRunner.Run(configPath);
    }

    private static int RunConsole(string configPath)
    {
        try
        {
            var config = ServiceConfig.Load(configPath);
            using var cancellation = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                cancellation.Cancel();
            };

            var host = new ProxyHost(config);
            var thread = new Thread(() => host.Run(cancellation.Token))
            {
                IsBackground = true,
            };
            thread.Start();
            Console.WriteLine("tg-service console mode. Press Ctrl+C to stop.");
            while (!cancellation.IsCancellationRequested)
            {
                Thread.Sleep(200);
            }

            host.Stop();
            thread.Join(5000);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("tg-service failed: " + ex);
            return 1;
        }
    }

    private static string? GetOption(string[] args, string name)
    {
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i].StartsWith(name + "=", StringComparison.OrdinalIgnoreCase))
            {
                return args[i][(name.Length + 1)..].Trim('"');
            }

            if (args[i].Equals(name, StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                return args[i + 1].Trim('"');
            }
        }

        return null;
    }
}
