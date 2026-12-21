using System.Text.RegularExpressions;
using Xunit;

namespace HfsSharp.Tests;

public sealed class AotAuditTests
{
    private static readonly string[] ForbiddenRuntimeTokens =
    [
        "child_process",
        "node:",
        "Process.Start(",
        "Assembly.Load(",
        "Assembly.LoadFrom(",
        "Activator.CreateInstance",
        "Type.GetType(",
        "CodePagesEncodingProvider",
        "Encoding.GetEncoding(",
        "Microsoft.JScript",
        "Jint.Runtime",
        "ClearScript",
    ];

    [Fact]
    public void Product_Project_Has_No_Node_Runtime_Packages()
    {
        var csproj = File.ReadAllText(Path.Combine(FindRepoRoot(), "src", "HfsSharp", "HfsSharp.csproj"));
        var packages = Regex.Matches(csproj, @"<PackageReference\s+Include=""(?<id>[^""]+)""")
            .Select(match => match.Groups["id"].Value)
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(["BLite"], packages);
        Assert.Contains("Microsoft.Windows.SDK.CPP.x64", csproj);
        Assert.Contains("<PublishAot>true</PublishAot>", csproj);
        Assert.DoesNotContain("vite", csproj, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("playwright", csproj, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Product_Sources_Have_No_Node_Or_Dynamic_Runtime_Calls()
    {
        var sourceRoot = Path.Combine(FindRepoRoot(), "src", "HfsSharp");
        var hits = new List<string>();
        foreach (var path in Directory.EnumerateFiles(sourceRoot, "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(sourceRoot, path).Replace('\\', '/');
            var lineNumber = 0;
            foreach (var line in File.ReadLines(path))
            {
                lineNumber++;
                if (line.TrimStart().StartsWith("//", StringComparison.Ordinal))
                    continue;
                foreach (var token in ForbiddenRuntimeTokens)
                {
                    if (line.Contains(token, StringComparison.Ordinal))
                        hits.Add($"{relative}:{lineNumber}: {token}");
                }
            }
        }

        Assert.Empty(hits);
    }

    [Fact]
    public void Embedded_WebUI_Artifacts_Are_Declared_And_Present()
    {
        var root = FindRepoRoot();
        var csproj = File.ReadAllText(Path.Combine(root, "src", "HfsSharp", "HfsSharp.csproj"));
        Assert.Contains("HfsSharp.WebUI.admin.index.html.gz", csproj);
        Assert.Contains("HfsSharp.WebUI.frontend.index.html.gz", csproj);
        Assert.True(File.Exists(Path.Combine(root, "src", "HfsSharp", "WebUI", "admin.index.html.gz")));
        Assert.True(File.Exists(Path.Combine(root, "src", "HfsSharp", "WebUI", "frontend.index.html.gz")));
    }

    [Fact]
    public void Published_Output_Is_Single_File_When_Publish_Artifacts_Exist()
    {
        var publishDir = Path.Combine(FindRepoRoot(), "artifacts", "publish", "win-x64");
        if (!Directory.Exists(publishDir))
            return;

        var files = Directory.GetFiles(publishDir, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetFileName(path))
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(["hfs.exe"], files);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "src", "HfsSharp", "HfsSharp.csproj")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Cannot locate repository root from " + AppContext.BaseDirectory);
    }
}
