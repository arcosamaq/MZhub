using System.Diagnostics;

namespace NavisworksMcp.Server;

/// <summary>Finds installed Navisworks editions and checks the files the add-in needs.</summary>
public static class Installations
{
    private static readonly int[] Targeted = [2024, 2025, 2026];

    public record Install(string Edition, int Release, string Folder, string Version, bool ApiPresent, bool ClashApiPresent, bool AddInInstalled, string Support);

    public static List<Install> Find()
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Autodesk");
        var found = new List<Install>();
        if (!Directory.Exists(root)) return found;
        foreach (var folder in Directory.GetDirectories(root, "Navisworks *"))
        {
            // The separate "Navisworks Exporters" product has the API files but no application.
            var parts = Path.GetFileName(folder).Split(' ');
            string exe = Path.Combine(folder, "Roamer.exe");
            if (parts.Length != 3 || !int.TryParse(parts[2], out int year) || !File.Exists(exe)) continue;
            string support = parts[1] switch
            {
                "Freedom" => "unsupported: Freedom has no automation API",
                "Simulate" => "limited and untested: Clash Detective is unavailable",
                _ => Targeted.Contains(year) ? "supported" : "untested release"
            };
            found.Add(new(parts[1], year, folder, FileVersionInfo.GetVersionInfo(exe).FileVersion ?? "",
                File.Exists(Path.Combine(folder, "Autodesk.Navisworks.Api.dll")), File.Exists(Path.Combine(folder, "Autodesk.Navisworks.Clash.dll")), AddInInstalled(year), support));
        }
        return found;
    }

    private static bool AddInInstalled(int year) => new[] { Environment.SpecialFolder.ApplicationData, Environment.SpecialFolder.CommonApplicationData }
        .Any(f => File.Exists(Path.Combine(Environment.GetFolderPath(f), "Autodesk", "ApplicationPlugins", "NavisworksMcp.bundle", "Contents", year.ToString(), "NavisworksMcp.AddIn.dll")));

    public static List<int> RunningProcesses()
    {
        var all = Process.GetProcessesByName("Roamer");
        try { return all.Select(p => p.Id).ToList(); } finally { foreach (var p in all) p.Dispose(); }
    }
}
