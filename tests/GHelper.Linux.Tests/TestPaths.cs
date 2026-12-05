namespace GHelper.Linux.Tests;

public static class TestPaths
{
    internal static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "src", "GHelper.Linux.csproj")))
                return dir.FullName;
        throw new DirectoryNotFoundException("repo root not found");
    }
}
