using Azmcp.Server.Hosting;
using Azmcp.Server.Models;

namespace Azmcp.Server;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        try
        {
            if (args is ["--help"] or ["-h"])
            {
                Console.WriteLine("azmcp-quar [server start] [--transport stdio|http] [--urls <binding>] [--read-only]");
                return 0;
            }

            var options = ServerOptions.Parse(args);
            using var host = options.Transport == "http"
                ? ServerHost.CreateHttpApplication(options)
                : ServerHost.CreateStdioHost(options);
            await host.RunAsync();
            return 0;
        }
        catch (ToolInputException exception)
        {
            Console.Error.WriteLine(exception.Message);
            return 1;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(
                $"Server startup failed ({exception.GetType().Name}). Check the configuration and port binding.");
            return 1;
        }
    }
}
