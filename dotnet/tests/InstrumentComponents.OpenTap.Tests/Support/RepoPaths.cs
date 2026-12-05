namespace InstrumentComponents.OpenTap.Tests;

internal static class RepoPaths
{
    public static string Root()
    {
        var configured=Environment.GetEnvironmentVariable("INSTRUMENT_COMPONENTS_REPO_ROOT");
        if(!string.IsNullOrWhiteSpace(configured)){
            var root=Path.GetFullPath(configured);if(!File.Exists(Path.Combine(root,"spec","driver-operations.json")))throw new DirectoryNotFoundException("INSTRUMENT_COMPONENTS_REPO_ROOT lacks the operation manifest");return root;
        }
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "spec", "driver-operations.json")))
                return dir.FullName;
            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("could not find repo root");
    }

    public static string Golden(string fileName) =>
        Path.Combine(Root(), "dotnet", "tests", "InstrumentComponents.OpenTap.Tests", "Golden", fileName);
}
