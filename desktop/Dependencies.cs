using System;
using System.IO;
using System.Diagnostics;
using Microsoft.Win32;

static class Dependencies
{
    internal static string FindNode()
    {
        var installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "nodejs", "node.exe");
        if (File.Exists(installed)) return installed;
        return FindOnPath("node.exe");
    }

    internal static string FindOllama(string name)
    {
        var installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Ollama", name);
        if (File.Exists(installed)) return installed;
        return FindOnPath(name);
    }

    internal static string FindOnPath(string name)
    {
        foreach (var path in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
        {
            if (String.IsNullOrWhiteSpace(path)) continue;
            var candidate = Path.Combine(path.Trim().Trim('"'), name);
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    internal static ProcessStartInfo Hidden(string executable, string args)
    {
        return new ProcessStartInfo(executable, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
    }

    internal static Version NodeVersion(string path)
    {
        if (String.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        using (var process = Process.Start(Hidden(path, "--version")))
        {
            if (!process.WaitForExit(4000)) { process.Kill(); return null; }
            Version version;
            return process.ExitCode == 0 && Version.TryParse(process.StandardOutput.ReadToEnd().Trim().TrimStart('v'), out version)
                ? version : null;
        }
    }
}
