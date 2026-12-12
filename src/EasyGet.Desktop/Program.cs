using System.IO;
using System.Text;
using EasyGet.Services;
using EasyGet.Services.Agent;

namespace EasyGet;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // Route requests before App.InitializeComponent loads XAML and the desktop dispatcher.
        if (args.FirstOrDefault() == "--agent")
            return RunAgent(args);

        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }

    private static int RunAgent(string[] args)
    {
        try
        {
            using var input = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8);
            using var output = Console.OpenStandardOutput();
            // Redirect incidental library writes only in this dedicated child process.
            Console.SetOut(TextWriter.Null);
            Console.SetError(TextWriter.Null);
            return AgentHost.RunAsync(args, input, output, LocalDownloadSession.OpenAsync)
                .GetAwaiter().GetResult();
        }
        catch (IOException)
        {
            // The parent can close its pipes before the reply is written.
            return 1;
        }
    }
}
