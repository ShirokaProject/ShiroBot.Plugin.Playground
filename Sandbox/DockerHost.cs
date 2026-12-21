namespace ShiroBot.Plugin.Playground.Sandbox;

internal sealed record DockerConnection(string Executable, string? Host = null);

internal static class DockerHost
{
    internal static DockerConnection Discover(string configured)
    {
        var automatic = string.IsNullOrWhiteSpace(configured) || configured is "auto" or "docker" or "docker.exe";
        if (!automatic) return new(configured);
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsMacOS() && !string.IsNullOrEmpty(profile))
        {
            var socket = Path.Combine(profile, ".orbstack", "run", "docker.sock");
            string[] candidates = [Path.Combine(profile, ".orbstack", "bin", "docker"),
                Path.Combine(profile, "Applications", "OrbStack.app", "Contents", "MacOS", "xbin", "docker"),
                "/Applications/OrbStack.app/Contents/MacOS/xbin/docker"];
            var executable = candidates.FirstOrDefault(File.Exists);
            if (executable is not null || File.Exists(socket))
                return new(executable ?? FindExecutable("docker"), "unix://" + socket);
        }
        return new(FindExecutable("docker"));
    }

    internal static string FindExecutable(string configured)
    {
        if (configured is not ("docker" or "docker.exe")) return configured;
        var filename = OperatingSystem.IsWindows() ? "docker.exe" : "docker";
        var directories = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator,
            StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(path => path.Trim('"')).ToList();
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(profile))
        {
            directories.Add(Path.Combine(profile, ".docker", "bin"));
            directories.Add(Path.Combine(profile, ".orbstack", "bin"));
        }
        if (OperatingSystem.IsWindows())
        {
            var programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            if (!string.IsNullOrEmpty(programs)) directories.Add(Path.Combine(programs, "Docker", "Docker", "resources", "bin"));
        }
        else directories.AddRange(["/usr/local/bin", "/opt/homebrew/bin", "/usr/bin", "/bin"]);
        foreach (var directory in directories.Where(Path.IsPathFullyQualified).Distinct())
        {
            var candidate = Path.Combine(directory, filename);
            if (File.Exists(candidate)) return candidate;
        }
        return configured;
    }

    internal static string BindMount(string source, string target, bool readOnly = false)
    {
        // --mount parses CSV even when the complete argument is passed without a shell.
        var field = "source=" + Path.GetFullPath(source);
        if (field.IndexOfAny([',', '"', '\r', '\n']) >= 0) field = "\"" + field.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
        return "type=bind," + field + ",target=" + target + (readOnly ? ",readonly" : "");
    }
}
