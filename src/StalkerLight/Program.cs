namespace StalkerLight;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        // Friends only ever see the installer. "Make light copy.cmd" opens the other window.
        Form window = args.Contains("--make", StringComparer.OrdinalIgnoreCase) ? new MakeForm() : new InstallForm();
        Application.Run(window);
    }
}
