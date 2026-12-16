using System.IO;

namespace QwenStudio;

internal static class Program
{
    /// <summary>
    /// Crash dumps land in %LOCALAPPDATA%\QwenStudio\logs. Previously they were written to a
    /// hardcoded C:\Projects\QwenStudio\crash.log, which fails outright on any machine where
    /// that folder does not exist — i.e. every machine except one.
    /// </summary>
    private static string CrashLogPath
    {
        get
        {
            try
            {
                var dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "QwenStudio", "logs");
                Directory.CreateDirectory(dir);
                return Path.Combine(dir, "crash.log");
            }
            catch
            {
                return Path.Combine(Path.GetTempPath(), "QwenStudio-crash.log");
            }
        }
    }

    private static void WriteCrashLog(string content)
    {
        try { File.WriteAllText(CrashLogPath, content); } catch { }
    }

    [STAThread]
    static int Main(string[] args)
    {
        if (args.Any(a => string.Equals(a, "--headless", StringComparison.OrdinalIgnoreCase)))
        {
            return HeadlessRunner.Run(args);
        }

        ApplicationConfiguration.Initialize();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        AppDomain.CurrentDomain.UnhandledException += (s, e) =>
        {
            WriteCrashLog(e.ExceptionObject?.ToString() ?? "Unknown exception");
        };
        Application.ThreadException += (s, e) =>
        {
            WriteCrashLog(e.Exception?.ToString() ?? "Unknown thread exception");
        };

        try
        {
            Application.Run(new MainForm());
            return 0;
        }
        catch (Exception ex)
        {
            WriteCrashLog(ex.ToString());
            return 1;
        }
    }
}
