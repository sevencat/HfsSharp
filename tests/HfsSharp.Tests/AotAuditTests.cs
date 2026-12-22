using System.Text;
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
        "Jint",
        "Jurassic",
        "Esprima",
        "ClearScript",
        "Microsoft.CodeAnalysis",
        "System.Reflection.Emit",
        "AssemblyLoadContext",
        "LoadFromAssemblyPath",
        "node.dll",
        "v8.dll",
        "new Function(",
        "eval(",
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
        foreach (var engine in new[] { "Jint", "Jurassic", "Esprima", "ClearScript", "Microsoft.CodeAnalysis" })
            Assert.DoesNotContain(engine, csproj, StringComparison.OrdinalIgnoreCase);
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

    [Fact]
    public void Published_Exe_Has_No_JS_Runtime_Or_External_Dependencies()
    {
        var publishDir = Path.Combine(FindRepoRoot(), "artifacts", "publish", "win-x64");
        if (!Directory.Exists(publishDir))
            return;

        var files = Directory.GetFiles(publishDir, "*", SearchOption.AllDirectories);
        Assert.DoesNotContain(files, path =>
            !string.Equals(Path.GetFileName(path), "hfs.exe", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(files, path =>
            string.Equals(Path.GetExtension(path), ".dll", StringComparison.OrdinalIgnoreCase));

        var exeText = Encoding.ASCII.GetString(File.ReadAllBytes(Path.Combine(publishDir, "hfs.exe")));
        var hits = new List<string>();
        foreach (var marker in new[]
                 {
                     "Jint.Runtime", "ClearScript", "Microsoft.JScript",
                     "Assembly.Load(", "node.dll", "v8.dll",
                     "System.Reflection.Emit", "Microsoft.CodeAnalysis",
                 })
        {
            if (exeText.Contains(marker, StringComparison.OrdinalIgnoreCase))
                hits.Add(marker);
        }
        Assert.Empty(hits);
    }

    [Fact]
    public void Plugin_Manifest_And_Example_Are_Compile_Time_Only()
    {
        var root = FindRepoRoot();
        var program = File.ReadAllText(Path.Combine(root, "src", "HfsSharp", "Program.cs"));
        Assert.Contains("PluginManifest.Register(", program, StringComparison.Ordinal);
        Assert.Contains("new ExamplePlugin()", program, StringComparison.Ordinal);

        var examplePath = Path.Combine(root, "src", "HfsSharp", "Plugins", "ExamplePlugin.cs");
        Assert.True(File.Exists(examplePath));
        var example = File.ReadAllText(examplePath);
        Assert.Contains("public sealed class ExamplePlugin : PluginBase", example, StringComparison.Ordinal);
        Assert.Contains("RegisterTranslations", example, StringComparison.Ordinal);
        Assert.Contains("RegisterMiddleware", example, StringComparison.Ordinal);
        Assert.Contains("RegisterRoute", example, StringComparison.Ordinal);

        var docsPath = Path.Combine(root, "docs", "dev-plugins.md");
        Assert.True(File.Exists(docsPath));
        var docs = File.ReadAllText(docsPath);
        Assert.Contains("enable_plugins", docs, StringComparison.Ordinal);
        Assert.Contains("suspend_plugins", docs, StringComparison.Ordinal);
        Assert.Contains("AOT", docs, StringComparison.Ordinal);
    }

    [Fact]
    public void Admin_Pages_Have_No_Legacy_Script_Or_Online_Plugin_Entries()
    {
        var root = FindRepoRoot();
        var views = Path.Combine(root, "web-quasar", "src", "admin", "views");
        var options = File.ReadAllText(Path.Combine(views, "OptionsView.vue"));
        Assert.Contains("t('serverCodeUnsupported')", options, StringComparison.Ordinal);
        Assert.DoesNotContain("server_code", options, StringComparison.Ordinal);

        var plugins = File.ReadAllText(Path.Combine(views, "PluginsView.vue"));
        Assert.Contains("t('onlinePluginsUnsupported')", plugins, StringComparison.Ordinal);
        foreach (var api in new[]
                 {
                     "get_online_plugins", "download_plugin",
                     "update_plugin", "uninstall_plugin",
                 })
            Assert.DoesNotContain(api, plugins, StringComparison.Ordinal);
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
