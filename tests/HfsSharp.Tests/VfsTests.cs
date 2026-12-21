using System.Text.Json;
using HfsSharp.Accounts;
using HfsSharp.Config;
using HfsSharp.Foundation;
using HfsSharp.Http;
using HfsSharp.Storage;
using HfsSharp.Vfs;
using Xunit;

namespace HfsSharp.Tests;

public sealed class VfsTests : IDisposable
{
    private readonly string _dir;
    private readonly HfsStore _store;
    private readonly HfsConfigService _config;
    private readonly AccountService _accounts;

    public VfsTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "hfs-vfs-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _store = new HfsStore(Path.Combine(_dir, "hfs.blite"));
        _config = new HfsConfigService(_store);
        _accounts = new AccountService(_config, new EventBus());
    }

    public void Dispose()
    {
        _store.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static JsonElement Json(string raw) => JsonDocument.Parse(raw).RootElement.Clone();
    private static string Q(string value) => JsonSerializer.Serialize(value);

    private VfsTree Tree(string vfsJson, HfsConfig? config = null) =>
        new(Json(vfsJson), _accounts, config ?? new HfsConfig());

    private string NewDir(string name)
    {
        var path = Path.Combine(_dir, name);
        Directory.CreateDirectory(path);
        return path;
    }

    [Fact]
    public void Config_Parses_All_Stored_Fields()
    {
        var tree = Tree("""
        {
          "name": "root",
          "children": [
            {
              "name": "pub", "source": "C:\\share\\", "order": 7, "gui_asset": true,
              "accept": "image/*", "mime": "image/png", "target": "http://example.com",
              "default": "index.html", "children": [{ "name": "index.html" }]
            },
            { "name": "link", "url": "https://example.com" },
            { "name": "renamed", "rename": { "a.txt": "b.txt" } },
            { "name": "cleared", "default": false },
            { "name": "masked", "masks": { "*.tmp": { "can_read": false } } }
          ]
        }
        """);

        var children = tree.Root.Children!;
        var pub = children.Single(x => x.Name == "pub");
        Assert.Equal(@"C:\share\", pub.Source);
        Assert.Equal(7, pub.Order);
        Assert.True(pub.GuiAsset);
        Assert.Equal("image/*", pub.Accept);
        Assert.Equal("image/png", pub.Mime);
        Assert.Equal("http://example.com", pub.Target);
        Assert.Equal("index.html", pub.Default);
        Assert.Equal("/pub", pub.VfsPath);
        Assert.Equal("/pub/index.html", pub.Children![0].VfsPath);

        var link = children.Single(x => x.Name == "link");
        Assert.True(link.IsLink);
        Assert.False(tree.NodeIsFolder(link));

        var renamed = children.Single(x => x.Name == "renamed");
        Assert.Equal("b.txt", renamed.Rename!["a.txt"]);

        var cleared = children.Single(x => x.Name == "cleared");
        Assert.True(cleared.DefaultCleared);
        Assert.Null(cleared.Default);

        var masked = children.Single(x => x.Name == "masked");
        Assert.Equal(WhoKind.NoOne, masked.Masks!["*.tmp"].Permissions[PermissionKeys.CanRead]!.Kind);
    }

    [Fact]
    public void ReviewVfs_Renames_Duplicate_Names()
    {
        var tree = Tree("""
        { "children": [
          { "name": "dup" }, { "name": "dup" },
          { "name": "dup.txt" }, { "name": "dup.txt" }
        ] }
        """);

        Assert.Equal(["dup", "dup 2", "dup.txt", "dup 2.txt"], tree.Root.Children!.Select(x => x.Name));
    }

    [Fact]
    public void UrlToNode_Collapses_Slashes_And_Decodes_Bad_Escape_As_Missing()
    {
        var tree = Tree("""{ "children": [{ "name": "hello world" }] }""");

        Assert.Same(tree.Root, tree.UrlToNode("/"));
        Assert.Same(tree.Root, tree.UrlToNode("///"));
        Assert.Equal("/hello%20world", tree.UrlToNode("//hello%20world")!.VfsPath);
        Assert.Null(tree.UrlToNode("/%ZZ"));
    }

    [Fact]
    public void UrlToNode_Rejects_Path_Traversal()
    {
        var tree = Tree("""{ "children": [{ "name": "safe" }] }""");

        Assert.Null(tree.UrlToNode("/.."));
        Assert.Null(tree.UrlToNode("/%2e%2e"));
        Assert.Null(tree.UrlToNode("/safe/../secret"));
        Assert.Null(tree.UrlToNode("/C:%5CWindows"));
    }

    [Fact]
    public void UrlToNode_Virtual_Child_Wins_And_Rename_Is_Reversed()
    {
        var disk = NewDir("url-disk");
        Directory.CreateDirectory(Path.Combine(disk, "shared"));
        File.WriteAllText(Path.Combine(disk, "secret.txt"), "secret");
        var tree = Tree($$"""
        {
          "source": {{Q(disk)}},
          "rename": { "secret.txt": "public.txt" },
          "children": [{ "name": "shared", "url": "https://example.com" }]
        }
        """);

        var shared = tree.UrlToNode("/shared");
        Assert.NotNull(shared);
        Assert.True(shared!.IsVirtual);
        Assert.True(shared.IsLink);
        Assert.False(shared.IsFolder);
        Assert.Equal("/shared", shared.VfsPath);

        var renamed = tree.UrlToNode("/public.txt");
        Assert.NotNull(renamed);
        Assert.Equal("public.txt", renamed!.Name);
        Assert.Equal(Path.Combine(disk, "secret.txt"), renamed.Source);
        Assert.False(renamed.IsVfsNode);
        Assert.True(renamed.IsDiskDerived);
        Assert.Null(tree.UrlToNode("/secret.txt"));
    }

    [Fact]
    public void UrlToNode_Applies_Hidden_File_Rule()
    {
        var disk = NewDir("hidden-disk");
        var hidden = Path.Combine(disk, ".hidden.txt");
        File.WriteAllText(hidden, "x");
        File.WriteAllText(Path.Combine(disk, "visible.txt"), "x");
        if (OperatingSystem.IsWindows())
            File.SetAttributes(hidden, File.GetAttributes(hidden) | FileAttributes.Hidden);

        var normal = Tree($$""" { "source": {{Q(disk)}} } """);
        Assert.Null(normal.UrlToNode("/.hidden.txt"));
        Assert.NotNull(normal.UrlToNode("/visible.txt"));

        var showHidden = Tree($$""" { "source": {{Q(disk)}} } """, new HfsConfig { ShowHiddenFiles = true });
        Assert.NotNull(showHidden.UrlToNode("/.hidden.txt"));
    }

    [Fact]
    public void WalkNode_Mixes_Virtual_And_Disk_Children_With_Prefixed_Paths()
    {
        var disk = NewDir("walk-disk");
        Directory.CreateDirectory(Path.Combine(disk, "d"));
        File.WriteAllText(Path.Combine(disk, "a.txt"), "a");
        File.WriteAllText(Path.Combine(disk, "d", "b.txt"), "b");
        var hidden = Path.Combine(disk, ".skip");
        File.WriteAllText(hidden, "x");
        if (OperatingSystem.IsWindows())
            File.SetAttributes(hidden, File.GetAttributes(hidden) | FileAttributes.Hidden);

        var tree = Tree($$"""
        { "source": {{Q(disk)}}, "children": [
          { "name": "v", "children": [{ "name": "x" }] }
        ] }
        """);

        var names = tree.WalkNode(tree.Root).Select(x => x.Name).ToHashSet(StringComparer.Ordinal);
        Assert.Equal(new[] { "a.txt", "d", "d/b.txt", "v", "v/x" }, names.OrderBy(x => x, StringComparer.Ordinal));

        var nested = tree.WalkNode(tree.Root).Single(x => x.Name == "d/b.txt");
        Assert.Equal("/d/b.txt", nested.VfsPath);
        var virtualNested = tree.WalkNode(tree.Root).Single(x => x.Name == "v/x");
        Assert.Equal("/v/x", virtualNested.VfsPath);

        var folders = tree.WalkNode(tree.Root, null, new VfsWalkOptions(OnlyFolders: true))
            .Select(x => x.Name).ToHashSet(StringComparer.Ordinal);
        Assert.Equal(new[] { "d", "v", "v/x" }, folders.OrderBy(x => x, StringComparer.Ordinal));
    }

    [Fact]
    public void Masks_Filter_Required_Permission_And_Target_Folders()
    {
        var disk = NewDir("mask-disk");
        Directory.CreateDirectory(Path.Combine(disk, "docs"));
        File.WriteAllText(Path.Combine(disk, "notes.md"), "x");
        File.WriteAllText(Path.Combine(disk, "readme.txt"), "x");
        File.WriteAllText(Path.Combine(disk, "docs", "inside.txt"), "x");

        var tree = Tree($$"""
        {
          "source": {{Q(disk)}},
          "masks": {
            "*.md": { "can_read": false },
            "docs|folders|": { "can_upload": true },
            "!never/**/*.tmp": { "comment": "exception scope" }
          }
        }
        """);

        var items = tree.WalkNode(tree.Root, VfsAccess.Anonymous,
            new VfsWalkOptions(RequiredPerm: PermissionKeys.CanRead));
        var names = items.Select(x => x.Name).ToHashSet(StringComparer.Ordinal);
        Assert.DoesNotContain("notes.md", names);
        Assert.Contains("readme.txt", names);
        Assert.Contains("docs", names);

        var docs = items.Single(x => x.Name == "docs");
        Assert.True(tree.HasPermission(docs, PermissionKeys.CanUpload, new VfsAccess("bob", false)));
        Assert.True(VfsTree.HasNegatedPathMasks(tree.Root));
    }

    [Fact]
    public void Permission_Matrix_Handles_Who_Forms_References_And_Hard_Denials()
    {
        _accounts.AddAccount("alice", new AccountChanges().SetPassword("pw"));
        _accounts.AddAccount("bob", new AccountChanges().SetPassword("pw"));
        var disk = NewDir("upload-disk");

        var tree = Tree($$"""
        { "children": [
          { "name": "open", "can_read": true },
          { "name": "closed", "can_read": false },
          { "name": "members", "can_read": "*" },
          { "name": "admins", "can_read": "admin" },
          { "name": "aliceOnly", "can_read": ["alice"] },
          { "name": "byList", "can_list": true, "can_see": "can_list" },
          { "name": "obj", "can_read": { "this": false, "children": true },
            "children": [{ "name": "kid" }] },
          { "name": "virtualUpload", "can_upload": true },
          { "name": "diskUpload", "source": {{Q(disk)}}, "can_upload": true }
        ] }
        """);

        var children = tree.Root.Children!;
        var anon = VfsAccess.Anonymous;
        var alice = new VfsAccess("alice", false);
        var bob = new VfsAccess("bob", false);
        var admin = new VfsAccess("root", true);

        Assert.True(tree.HasPermission(children.Single(x => x.Name == "open"), PermissionKeys.CanRead, anon));
        Assert.False(tree.HasPermission(children.Single(x => x.Name == "closed"), PermissionKeys.CanRead, anon));
        Assert.Equal(HfsUris.HttpForbidden,
            tree.CheckPermission(children.Single(x => x.Name == "closed"), PermissionKeys.CanRead, anon).Code);
        Assert.Equal(HfsUris.HttpUnauthorized,
            tree.CheckPermission(children.Single(x => x.Name == "members"), PermissionKeys.CanRead, anon).Code);
        Assert.True(tree.HasPermission(children.Single(x => x.Name == "members"), PermissionKeys.CanRead, bob));
        Assert.True(tree.HasPermission(children.Single(x => x.Name == "admins"), PermissionKeys.CanRead, admin));
        Assert.False(tree.HasPermission(children.Single(x => x.Name == "admins"), PermissionKeys.CanRead, bob));
        Assert.True(tree.HasPermission(children.Single(x => x.Name == "aliceOnly"), PermissionKeys.CanRead, alice));
        Assert.False(tree.HasPermission(children.Single(x => x.Name == "aliceOnly"), PermissionKeys.CanRead, bob));
        Assert.True(tree.HasPermission(children.Single(x => x.Name == "byList"), PermissionKeys.CanSee, anon));

        var obj = children.Single(x => x.Name == "obj");
        Assert.False(tree.HasPermission(obj, PermissionKeys.CanRead, anon));
        var kid = tree.UrlToNode("/obj/kid")!;
        Assert.True(tree.HasPermission(kid, PermissionKeys.CanRead, anon));

        var virtualUpload = children.Single(x => x.Name == "virtualUpload");
        Assert.Equal(HfsUris.HttpForbidden,
            tree.CheckPermission(virtualUpload, PermissionKeys.CanUpload, admin).Code);
        Assert.Equal(HfsUris.HttpForbidden,
            tree.CheckPermission(tree.Root, PermissionKeys.CanDelete, admin).Code);
        var diskUpload = tree.UrlToNode("/diskUpload", admin)!;
        Assert.True(tree.HasPermission(diskUpload, PermissionKeys.CanUpload, admin));
    }

    [Fact]
    public void GetDefaultFile_Resolves_Relative_Path_And_Respects_Cleared_Default()
    {
        var tree = Tree("""
        { "children": [
          { "name": "home", "default": "index.html", "children": [{ "name": "index.html" }] },
          { "name": "clear", "default": false }
        ] }
        """);

        var home = tree.UrlToNode("/home")!;
        var index = tree.GetDefaultFile(home, VfsAccess.Anonymous);
        Assert.NotNull(index);
        Assert.Equal("index.html", index!.Name);
        Assert.Equal("/home/index.html", index.VfsPath);

        var clear = tree.UrlToNode("/clear")!;
        Assert.True(clear.DefaultCleared);
        Assert.Null(tree.GetDefaultFile(clear, VfsAccess.Anonymous));
    }

    [Fact]
    public void Unc_Source_Is_Treated_As_Folder_And_Serves_Virtual_Children()
    {
        var tree = Tree($$"""
        {
          "source": {{Q(@"\\server\share\")}},
          "children": [{ "name": "virtual" }]
        }
        """, new HfsConfig { SmartUncFolderDetection = true });

        Assert.Equal("share", VfsNode.DeriveName(@"\\server\share\"));
        Assert.Equal(@"\\server\share\", tree.Root.Source);
        Assert.True(tree.NodeIsFolder(tree.Root));
        Assert.True(tree.UrlToNode("/virtual")!.IsFolder);
    }

    [Fact]
    public void RenameUnderPath_Keeps_Only_Matching_Prefix()
    {
        var rename = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["folder/a.txt"] = "one.txt",
            ["folder/sub/b.txt"] = "two.txt",
            ["other/c.txt"] = "three.txt",
            ["plain.txt"] = "four.txt",
        };

        var underFolder = VfsNode.RenameUnderPath(rename, "folder");
        Assert.NotNull(underFolder);
        Assert.Equal(2, underFolder!.Count);
        Assert.Equal("one.txt", underFolder["a.txt"]);
        Assert.Equal("two.txt", underFolder["sub/b.txt"]);
        Assert.Null(VfsNode.RenameUnderPath(rename, "missing"));
    }

    [Fact]
    public void RootsMapping_Matches_Host_Case_Insensitively_With_Port_And_First_Wins()
    {
        var cfg = new HfsConfig
        {
            Roots = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["site.*"] = "first//",
                ["*.example.com:8080"] = "wild",
                ["site.example"] = "second",
            },
        };

        var roots = RootsMapping.FromConfig(cfg);
        Assert.Equal("/first/", roots.Lookup("SITE.EXAMPLE"));
        Assert.Equal("/wild/", roots.Lookup("WWW.EXAMPLE.COM:8080"));
        Assert.Equal("/first/", roots.Lookup("site.other"));
        Assert.Null(roots.Lookup("unknown.test"));

        Assert.True(RootsMapping.FromConfig(new HfsConfig()).IsEmpty);
    }
}
