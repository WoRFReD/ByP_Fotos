using System.Windows;

namespace AsistenteFotosAndroid;

public partial class App : System.Windows.Application
{
    public const string AppVersion = "1.10";
    public static int TestLimitPerFolder { get; private set; } = 0;

    private void Application_Startup(object sender, StartupEventArgs e)
    {
        ParseArguments(e.Args);

        var mainWindow = new MainWindow(TestLimitPerFolder);
        mainWindow.Show();
    }

    private static void ParseArguments(string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i].Trim();
            if (arg.Equals("--demo", StringComparison.OrdinalIgnoreCase) ||
                arg.Equals("--prueba", StringComparison.OrdinalIgnoreCase))
            {
                TestLimitPerFolder = 4;
            }
            else if ((arg.Equals("--limit", StringComparison.OrdinalIgnoreCase) ||
                      arg.Equals("--test-limit", StringComparison.OrdinalIgnoreCase)) &&
                     i + 1 < args.Length &&
                     int.TryParse(args[i + 1], out int limit) && limit > 0)
            {
                TestLimitPerFolder = limit;
                i++;
            }
            else if (arg.StartsWith("--limit=", StringComparison.OrdinalIgnoreCase) &&
                     int.TryParse(arg.Substring("--limit=".Length), out int eqLimit) && eqLimit > 0)
            {
                TestLimitPerFolder = eqLimit;
            }
        }
    }
}
