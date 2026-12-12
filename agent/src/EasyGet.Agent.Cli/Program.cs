using System.Text;
using System.Text.Json;
using EasyGet.Services;
using EasyGet.Services.Agent;

namespace EasyGet.Agent.Cli;

/// <summary>Console entry point for a single, isolated JSON request. No WPF bootstrapping.</summary>
internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        if (args is ["--help"] or ["-h"] || (args.Length == 0 && !Console.IsInputRedirected))
        {
            Console.WriteLine("""
                easyget-agent doctor | setup
                easyget-agent plan | inspect | playlist | download <URL> [...]
                easyget-agent json    (one UTF-8 JSON object on stdin, also the default)
                """);
            return 0;
        }

        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cancellation.Cancel();
        };
        try
        {
            using var input = CreateInput(args);
            await using var output = Console.OpenStandardOutput();
            // Third-party diagnostics must not contaminate the JSON reply.
            Console.SetOut(TextWriter.Null);
            Console.SetError(TextWriter.Null);
            return await AgentHost.RunAsync([], input, output, OpenSessionAsync, cancellation.Token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            return 130;
        }
        catch (IOException)
        {
            return 1;
        }
    }

    private static TextReader CreateInput(string[] args)
    {
        if (args is [] or ["json"] or ["--agent"])
            return new StreamReader(Console.OpenStandardInput(), Encoding.UTF8);
        // All validation remains in the shared protocol, including allowed schemes and commands.
        return new StringReader(JsonSerializer.Serialize(new { command = args[0], urls = args[1..] }));
    }

    private static Task<IUnattendedSession> OpenSessionAsync(Func<string, bool> allowCredentials, CancellationToken token)
        => LocalDownloadSession.OpenAsync(allowCredentials, token, Environment.GetEnvironmentVariable("EASYGET_AGENT_HOME"));
}
