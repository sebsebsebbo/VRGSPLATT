using System.Diagnostics;

namespace PicoSplat;

public static class Log
{
    public static void Info(string m) => Console.WriteLine($"  {m}");
    public static void Step(string m) { Console.ForegroundColor = ConsoleColor.Cyan; Console.WriteLine($"==> {m}"); Console.ResetColor(); }
    public static void Warn(string m) { Console.ForegroundColor = ConsoleColor.Yellow; Console.WriteLine($"  warning: {m}"); Console.ResetColor(); }
}

public static class Proc
{
    /// Runs a tool, streaming its output, and throws if it fails.
    public static void Run(string exe, params string[] args)
    {
        Log.Info($"$ {Path.GetFileName(exe)} {string.Join(' ', args.Select(Quote))}");
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new Exception($"could not start {exe}");
        p.WaitForExit();
        if (p.ExitCode != 0) throw new Exception($"{Path.GetFileName(exe)} exited with code {p.ExitCode}");
    }

    public static string Capture(string exe, params string[] args)
    {
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardOutput = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new Exception($"could not start {exe}");
        string output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0) throw new Exception($"{Path.GetFileName(exe)} exited with code {p.ExitCode}");
        return output;
    }

    /// Finds an executable: explicit path, then environment variable, then PATH.
    public static string? Find(string? explicitPath, string envVar, params string[] names)
    {
        if (!string.IsNullOrEmpty(explicitPath)) return File.Exists(explicitPath) ? explicitPath : null;
        var env = Environment.GetEnvironmentVariable(envVar);
        if (!string.IsNullOrEmpty(env) && File.Exists(env)) return env;
        var exts = OperatingSystem.IsWindows() ? new[] { ".exe", ".bat", ".cmd" } : new[] { "" };
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            foreach (var n in names)
                foreach (var e in exts)
                {
                    var c = Path.Combine(dir, n + e);
                    if (File.Exists(c)) return c;
                }
        return null;
    }

    static string Quote(string a) => a.Contains(' ') ? $"\"{a}\"" : a;
}
