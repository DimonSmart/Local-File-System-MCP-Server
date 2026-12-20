namespace LocalFileSystemMcpServer.Tests;

internal static class ProcessTestCommand
{
    public static (string Executable, string[] Arguments) Create(TemporaryDirectory directory, string script, params string[] arguments)
    {
        if (OperatingSystem.IsWindows())
        {
            var scriptPath = Path.Combine(directory.RootPath, $"process-{Guid.NewGuid():N}.ps1");
            File.WriteAllText(scriptPath, script);
            var executable = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System),
                "WindowsPowerShell",
                "v1.0",
                "powershell.exe");
            return (executable, ["-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", scriptPath, .. arguments]);
        }

        var shellScriptPath = Path.Combine(directory.RootPath, $"process-{Guid.NewGuid():N}.sh");
        File.WriteAllText(shellScriptPath, script);
        return ("/bin/sh", [shellScriptPath, .. arguments]);
    }

    public static string QuoteShellPath(string path) => $"'{path.Replace("'", "'\\''", StringComparison.Ordinal)}'";

    public static string QuotePowerShellPath(string path) => $"'{path.Replace("'", "''", StringComparison.Ordinal)}'";
}
