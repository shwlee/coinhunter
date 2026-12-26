internal static class TestServiceAssembly
{
    internal static string CSharpHost(string root) => Resolve(root, "CoinHunter.CSharp.Host");

    internal static string Resolve(string root, string service)
    {
        var output = new DirectoryInfo(AppContext.BaseDirectory);
        var parent = output.Parent!;
        var fileName = service + ".dll";
        // ArtifactsPath uses bin/<project>/<configuration>. The default build
        // uses each project's own bin/<configuration>/<target framework>.
        var path = parent.Name == "CoinHunter.Backend.Checks"
            ? Path.Combine(parent.Parent!.FullName, service, output.Name, fileName)
            : Path.Combine(root, "src", service, "bin", parent.Name, output.Name, fileName);
        if (!File.Exists(path))
            throw new FileNotFoundException($"Build {service} in the same configuration as the backend checks.", path);
        return path;
    }
}
