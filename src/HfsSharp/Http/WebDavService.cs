using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using HfsSharp.Accounts;
using HfsSharp.Config;
using HfsSharp.Foundation;
using HfsSharp.Vfs;
using Microsoft.AspNetCore.Http;

namespace HfsSharp.Http;

/// <summary>
/// WebDAV baseline ported from ref/hfs-3.4.3code/src/webdav.ts. This stage covers
/// OPTIONS, PROPFIND, PUT, MKCOL, DELETE, COPY/MOVE, LOCK/UNLOCK, PROPPATCH, condition
/// headers, authentication challenges and WebDAV-aware GET/HEAD hand-off.
/// </summary>
public sealed class WebDavService
{
    private const string DavNamespace = "DAV:";
    private const int MaxRecursionDepth = 16;
    private const int LockDefaultSeconds = 3600;
    private const int LockMaxSeconds = 24 * 60 * 60;
    private const int MaxPropPatchBytes = 1024 * 1024;

    private static readonly HashSet<string> ProtectedLiveProps = new(StringComparer.OrdinalIgnoreCase)
    {
        "creationdate", "displayname", "getcontentlanguage", "getcontentlength", "getcontenttype",
        "getetag", "getlastmodified", "lockdiscovery", "resourcetype", "supportedlock",
    };

    private static readonly Regex WebDavAgent = new(
        "webdav|miniredir|davclnt|microsoft office|ms-office",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private const RegexOptions AgentRegexOptions =
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    private static readonly Regex MatchAllAgents = new(".*", AgentRegexOptions);
    private static readonly Regex NoAgents = new("(?!x)x", AgentRegexOptions);
    private static readonly TimeSpan AgentCacheTtl = TimeSpan.FromDays(1);

    private static readonly string[] HintHeaders =
    [
        "Depth", "Destination", "Overwrite", "Translate", "If", "Lock-Token", "X-Expected-Entity-Length",
    ];

    private static readonly string[] WebDavMethods =
    [
        "PROPFIND", "PROPPATCH", "MKCOL", "MOVE", "COPY", "LOCK", "UNLOCK",
    ];

    private readonly HfsConfigService _config;
    private readonly AccountService _accounts;
    private readonly FileBrowserService _browser;
    private readonly UploadService? _uploads;
    private readonly FileOpsService? _fileOps;
    private readonly WebDavLockStore _locks = new();
    private readonly ExpiringCache<string, bool> _webdavPrompted = new(AgentCacheTtl);
    private readonly ExpiringCache<string, bool> _detectedAgents = new(AgentCacheTtl);
    private readonly ConcurrentDictionary<string, Regex> _agentPatterns = new(StringComparer.Ordinal);

    public WebDavService(
        HfsConfigService config,
        AccountService accounts,
        FileBrowserService browser,
        UploadService? uploads = null,
        FileOpsService? fileOps = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _accounts = accounts ?? throw new ArgumentNullException(nameof(accounts));
        _browser = browser ?? throw new ArgumentNullException(nameof(browser));
        _uploads = uploads;
        _fileOps = fileOps;
    }

    public async Task<bool> HandleAsync(HttpContext context, HfsRequestState state)
    {
        var path = NormalizePath(state.Path);
        if (path.StartsWith("~/.", StringComparison.Ordinal) || path.StartsWith("/.well-known/", StringComparison.Ordinal))
            return false;

        var method = context.Request.Method;
        if (method == "OPTIONS"
            && !string.IsNullOrEmpty(context.Request.Headers["Access-Control-Request-Method"].ToString()))
            return false;

        var ua = context.Request.Headers.UserAgent.ToString();
        if (!IsWebDavRequest(context, state, ua))
            return false;

        if (ShouldChallengeWebdav(context, state, ua))
        {
            SetHeaders(context, authenticate: true);
            await WriteEmptyAsync(context, HfsUris.HttpUnauthorized).ConfigureAwait(false);
            return true;
        }
        if (ua.Length > 0 && Username(state).Length > 0)
            _detectedAgents.TryGet(AgentKey(state, ua), _ => true);

        SetHeaders(context);
        switch (method)
        {
            case "OPTIONS":
                await WriteEmptyAsync(context, HfsUris.HttpOk).ConfigureAwait(false);
                return true;
            case "PROPFIND":
                return await PropfindAsync(context, state, path).ConfigureAwait(false);
            case "PUT":
                return await PutAsync(context, state, path).ConfigureAwait(false);
            case "MKCOL":
                return await MkcolAsync(context, state, path).ConfigureAwait(false);
            case "DELETE":
                return await DeleteAsync(context, state, path).ConfigureAwait(false);
            case "COPY":
                return await CopyMoveAsync(context, state, path, copy: true).ConfigureAwait(false);
            case "MOVE":
                return await CopyMoveAsync(context, state, path, copy: false).ConfigureAwait(false);
            case "LOCK":
                return await LockAsync(context, state, path).ConfigureAwait(false);
            case "UNLOCK":
                return await UnlockAsync(context, state, path).ConfigureAwait(false);
            case "PROPPATCH":
                return await ProppatchAsync(context, state, path).ConfigureAwait(false);
            case "GET":
            case "HEAD":
                return false;
            default:
                return false;
        }
    }

    private bool IsWebDavRequest(HttpContext context, HfsRequestState state, string ua)
    {
        var method = context.Request.Method;
        if (method == "OPTIONS" || WebDavMethods.Contains(method, StringComparer.OrdinalIgnoreCase)
            || HttpMethods.IsPut(method) || HttpMethods.IsDelete(method))
            return true;
        foreach (var header in HintHeaders)
        {
            if (!string.IsNullOrEmpty(context.Request.Headers[header].ToString()))
                return true;
        }
        return state.GetOrHead && ua.Length > 0
            && (WebDavAgent.IsMatch(ua) || _detectedAgents.TryGetValue(AgentKey(state, ua), out _));
    }

    private bool ShouldChallengeWebdav(HttpContext context, HfsRequestState state, string ua)
    {
        if (Username(state).Length > 0)
            return false;

        var cfg = _config.Current;
        if (MatchesAgent(cfg.ForceWebdavLogin, ua))
            return true;
        if (!MatchesAgent(cfg.WebdavInitialAuth, ua))
            return false;
        if (!string.IsNullOrEmpty(context.Request.Headers.Authorization.ToString()))
            return true;

        var key = state.ClientIp + "|" + state.Host + "|" + ua;
        if (_webdavPrompted.TryGetValue(key, out _))
            return false;
        _webdavPrompted.TryGet(key, _ => true);
        return true;
    }

    private bool MatchesAgent(JsonElement value, string ua)
    {
        if (value.ValueKind is JsonValueKind.False or JsonValueKind.Null or JsonValueKind.Undefined)
            return false;
        if (value.ValueKind == JsonValueKind.True)
            return true;

        var raw = value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : value.GetRawText();
        if (string.IsNullOrWhiteSpace(raw))
            return false;
        var regex = _agentPatterns.GetOrAdd(raw, static pattern =>
        {
            try
            {
                return new Regex(pattern.Trim(), AgentRegexOptions, TimeSpan.FromMilliseconds(100));
            }
            catch (ArgumentException)
            {
                return NoAgents;
            }
        });
        try
        {
            return regex.IsMatch(ua);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    private static string AgentKey(HfsRequestState state, string ua) => state.ClientIp + "|" + ua;

    private sealed record RequestData(HfsConfig Config, VfsTree Tree, VfsAccess Access);

    private RequestData CreateContext(HfsRequestState state)
    {
        var cfg = _config.Current;
        return new RequestData(cfg, new VfsTree(cfg.Vfs, _accounts, cfg), VfsAccess.FromState(state, _accounts, cfg));
    }

    /// <summary>
    /// UrlToNode can synthesize a disk-derived node for a missing path. Only a real
    /// file/folder, virtual node or stored child is an existing WebDAV resource.
    /// </summary>
    private static bool ResourceExists(VfsTree tree, VfsNode node) =>
        node.IsVirtual || node.Children is { Count: > 0 } || tree.SetIsFolder(node) is not null;

    private async Task<bool> PropfindAsync(HttpContext context, HfsRequestState state, string path)
    {
        var depth = ParseDepth(context.Request.Headers["Depth"].ToString());
        if (depth < 0)
        {
            await WriteEmptyAsync(context, HfsUris.HttpBadRequest).ConfigureAwait(false);
            return true;
        }
        var data = CreateContext(state);
        var node = data.Tree.UrlToNode(path, data.Access);
        if (node is null || !ResourceExists(data.Tree, node))
            return false;
        var isFolder = data.Tree.NodeIsFolder(node) == true;
        var permission = isFolder && depth != 0 ? PermissionKeys.CanList : PermissionKeys.CanSee;
        var check = data.Tree.CheckPermission(node, permission, data.Access);
        if (!check.IsAllowed)
        {
            if (check.Code == HfsUris.HttpUnauthorized)
                context.Response.Headers.WWWAuthenticate = HfsUris.BasicAuthenticateHeader;
            await WriteEmptyAsync(context, check.Code).ConfigureAwait(false);
            return true;
        }

        var href = BuildHref(path, isFolder);
        var ns = XNamespace.Get(DavNamespace);
        var root = new XElement(ns + "multistatus");
        root.Add(BuildResponse(ns, href, node.Name, isFolder, StatOf(data.Tree, node)));
        if (isFolder && depth != 0)
        {
            var originalPath = state.Path;
            try
            {
                await AppendChildrenAsync(root, ns, data, context, state, path, href, depth, 0,
                    context.RequestAborted).ConfigureAwait(false);
            }
            finally
            {
                state.Path = originalPath;
            }
        }
        await WriteXmlAsync(context, root, HfsUris.HttpMultiStatus).ConfigureAwait(false);
        return true;
    }

    private async Task AppendChildrenAsync(
        XElement parent,
        XNamespace ns,
        RequestData data,
        HttpContext context,
        HfsRequestState state,
        string path,
        string href,
        int remainingDepth,
        int guard,
        CancellationToken cancellationToken)
    {
        if (remainingDepth <= 0 || guard >= MaxRecursionDepth)
            return;
        var listing = await _browser.GetBasicListingAsync(context, state, cancellationToken).ConfigureAwait(false);
        if (!listing.Status.IsAllowed)
            return;
        foreach (var entry in listing.Entries)
        {
            if (!string.IsNullOrEmpty(entry.Url))
                continue;
            var encoded = Uri.EscapeDataString(entry.Name);
            var childHref = href + encoded + (entry.IsFolder ? "/" : "");
            parent.Add(BuildResponse(ns, childHref, entry.Name, entry.IsFolder,
                new DavStat(entry.Size, entry.Modified, entry.Created)));
            if (entry.IsFolder && remainingDepth > 1)
            {
                var original = state.Path;
                try
                {
                    state.Path = path == "/" ? "/" + encoded : path + "/" + encoded;
                    await AppendChildrenAsync(parent, ns, data, context, state, state.Path, childHref,
                        remainingDepth - 1, guard + 1, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    state.Path = original;
                }
            }
        }
    }

    private readonly record struct DavStat(long? Size, DateTimeOffset? Modified, DateTimeOffset? Created);

    private static DavStat StatOf(VfsTree tree, VfsNode node)
    {
        var source = node.Source;
        if (string.IsNullOrEmpty(source))
            return default;
        try
        {
            if (File.Exists(source))
            {
                var file = new FileInfo(source);
                return new DavStat(file.Length, new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero),
                    new DateTimeOffset(file.CreationTimeUtc, TimeSpan.Zero));
            }
            if (Directory.Exists(source))
            {
                var dir = new DirectoryInfo(source);
                return new DavStat(null, new DateTimeOffset(dir.LastWriteTimeUtc, TimeSpan.Zero),
                    new DateTimeOffset(dir.CreationTimeUtc, TimeSpan.Zero));
            }
        }
        catch
        {
            // Best-effort live properties: absent metadata is rendered as an empty property.
        }
        return default;
    }

    private static XElement BuildResponse(
        XNamespace ns, string href, string? name, bool isFolder, DavStat stat)
    {
        var props = new XElement(ns + "prop");
        if (!string.IsNullOrEmpty(name))
            props.Add(new XElement(ns + "displayname", name));
        if (stat.Modified is { } modified)
            props.Add(new XElement(ns + "getlastmodified",
                modified.UtcDateTime.ToString("R", CultureInfo.InvariantCulture)));
        if (stat.Created is { } created)
            props.Add(new XElement(ns + "creationdate",
                created.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)));
        var resourceType = new XElement(ns + "resourcetype");
        if (isFolder)
            resourceType.Add(new XElement(ns + "collection"));
        props.Add(resourceType);
        if (!isFolder && stat.Size is { } size)
            props.Add(new XElement(ns + "getcontentlength", size.ToString(CultureInfo.InvariantCulture)));

        return new XElement(ns + "response",
            new XElement(ns + "href", href),
            new XElement(ns + "propstat",
                props,
                new XElement(ns + "status", "HTTP/1.1 200 OK")));
    }

    private async Task<bool> PutAsync(HttpContext context, HfsRequestState state, string path)
    {
        if (IsLocked(context, state, path, descendants: false))
        {
            await WriteEmptyAsync(context, HfsUris.HttpLocked).ConfigureAwait(false);
            return true;
        }
        var data = CreateContext(state);
        var resolved = data.Tree.UrlToNode(path, data.Access);
        var existing = resolved is not null && ResourceExists(data.Tree, resolved) ? resolved : null;
        if (existing is not null && data.Tree.NodeIsFolder(existing) == true)
        {
            await WriteEmptyAsync(context, HfsUris.HttpMethodNotAllowed).ConfigureAwait(false);
            return true;
        }
        if (existing is not null)
        {
            var overwrite = data.Tree.CheckPermission(existing, PermissionKeys.CanDelete, data.Access);
            if (!overwrite.IsAllowed)
            {
                await DenyAsync(context, overwrite.Code).ConfigureAwait(false);
                return true;
            }
        }
        var (parent, name) = ResolveParent(data, path);
        if (parent is null)
        {
            await WriteEmptyAsync(context, HfsUris.HttpConflict).ConfigureAwait(false);
            return true;
        }
        var upload = data.Tree.CheckPermission(parent, PermissionKeys.CanUpload, data.Access);
        if (!upload.IsAllowed)
        {
            await DenyAsync(context, upload.Code).ConfigureAwait(false);
            return true;
        }

        if (_uploads is not null)
        {
            // WebDAV overwrites the addressed resource; it never uses HFS auto-numbering.
            var query = state.Query ??= new JsonObject();
            query.TryGetPropertyValue("existing", out var previous);
            query["existing"] = "overwrite";
            try
            {
                var result = await _uploads.HandlePutCoreAsync(context, state, path).ConfigureAwait(false);
                var status = result.Status == HfsUris.HttpOk
                    ? existing is null ? HfsUris.HttpCreated : HfsUris.HttpNoContent
                    : result.Status;
                await WriteEmptyAsync(context, status).ConfigureAwait(false);
                return true;
            }
            finally
            {
                if (previous is null)
                    query.Remove("existing");
                else
                    query["existing"] = previous.DeepClone();
            }
        }

        var target = Path.Combine(parent.Source!, name);
        try
        {
            await using var stream = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None,
                81920, FileOptions.Asynchronous);
            await context.Request.Body.CopyToAsync(stream, context.RequestAborted).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            await WriteEmptyAsync(context, HfsUris.HttpServerError).ConfigureAwait(false);
            return true;
        }
        await WriteEmptyAsync(context, existing is null ? HfsUris.HttpCreated : HfsUris.HttpNoContent).ConfigureAwait(false);
        return true;
    }

    private async Task<bool> MkcolAsync(HttpContext context, HfsRequestState state, string path)
    {
        if (IsLocked(context, state, path, descendants: false))
        {
            await WriteEmptyAsync(context, HfsUris.HttpLocked).ConfigureAwait(false);
            return true;
        }
        var data = CreateContext(state);
        var existing = data.Tree.UrlToNode(path, data.Access);
        if (existing is not null && ResourceExists(data.Tree, existing))
        {
            await WriteEmptyAsync(context, HfsUris.HttpMethodNotAllowed).ConfigureAwait(false);
            return true;
        }
        var (parent, name) = ResolveParent(data, path);
        if (parent is null)
        {
            await WriteEmptyAsync(context, HfsUris.HttpNotFound).ConfigureAwait(false);
            return true;
        }
        var upload = data.Tree.CheckPermission(parent, PermissionKeys.CanUpload, data.Access);
        if (!upload.IsAllowed)
        {
            await DenyAsync(context, upload.Code).ConfigureAwait(false);
            return true;
        }
        try
        {
            Directory.CreateDirectory(Path.Combine(parent.Source!, name));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            await WriteEmptyAsync(context, HfsUris.HttpServerError).ConfigureAwait(false);
            return true;
        }
        await WriteEmptyAsync(context, HfsUris.HttpCreated).ConfigureAwait(false);
        return true;
    }

    private async Task<bool> DeleteAsync(HttpContext context, HfsRequestState state, string path)
    {
        if (IsLocked(context, state, path, descendants: true))
        {
            await WriteEmptyAsync(context, HfsUris.HttpLocked).ConfigureAwait(false);
            return true;
        }
        var data = CreateContext(state);
        var node = data.Tree.UrlToNode(path, data.Access);
        if (node is null || !ResourceExists(data.Tree, node))
            return false;
        if (node.IsRoot || string.IsNullOrEmpty(node.Source))
        {
            await WriteEmptyAsync(context, HfsUris.HttpForbidden).ConfigureAwait(false);
            return true;
        }
        var check = data.Tree.CheckPermission(node, PermissionKeys.CanDelete, data.Access);
        if (!check.IsAllowed)
        {
            await DenyAsync(context, check.Code).ConfigureAwait(false);
            return true;
        }
        if (_fileOps is not null)
        {
            var status = await _fileOps.DeleteSharedAsync(context, state, path).ConfigureAwait(false);
            if (status == HfsUris.HttpOk)
                _locks.Release(path, descendants: true);
            await WriteEmptyAsync(context, status == HfsUris.HttpOk ? HfsUris.HttpNoContent : status).ConfigureAwait(false);
            return true;
        }
        try
        {
            if (Directory.Exists(node.Source))
                Directory.Delete(node.Source, recursive: true);
            else if (File.Exists(node.Source))
                File.Delete(node.Source);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            await WriteEmptyAsync(context, HfsUris.HttpServerError).ConfigureAwait(false);
            return true;
        }
        _locks.Release(path, descendants: true);
        await WriteEmptyAsync(context, HfsUris.HttpNoContent).ConfigureAwait(false);
        return true;
    }

    private async Task<bool> CopyMoveAsync(HttpContext context, HfsRequestState state, string path, bool copy)
    {
        var data = CreateContext(state);
        var source = data.Tree.UrlToNode(path, data.Access);
        if (source is null || !ResourceExists(data.Tree, source))
        {
            await WriteEmptyAsync(context, HfsUris.HttpNotFound).ConfigureAwait(false);
            return true;
        }
        if (source.IsVfsNode || source.IsLink || string.IsNullOrEmpty(source.Source))
        {
            await WriteEmptyAsync(context, HfsUris.HttpForbidden).ConfigureAwait(false);
            return true;
        }

        var destinationHeader = context.Request.Headers["Destination"].ToString();
        if (string.IsNullOrWhiteSpace(destinationHeader))
        {
            await WriteEmptyAsync(context, HfsUris.HttpBadRequest).ConfigureAwait(false);
            return true;
        }
        var destination = NormalizeDestination(destinationHeader, state.RevProxyPath ?? "");
        if (IsLocked(context, state, path, descendants: !copy)
            || IsLocked(context, state, destination, descendants: true))
        {
            await WriteEmptyAsync(context, HfsUris.HttpLocked).ConfigureAwait(false);
            return true;
        }
        var (destParent, destName) = ResolveParent(data, destination);
        if (destParent is null)
        {
            await WriteEmptyAsync(context, HfsUris.HttpConflict).ConfigureAwait(false);
            return true;
        }
        var destTarget = Path.Combine(destParent.Source!, destName);
        var sourceTarget = Path.GetFullPath(source.Source);
        var destFull = Path.GetFullPath(destTarget);
        if (SamePhysicalPath(sourceTarget, destFull))
        {
            await WriteEmptyAsync(context, HfsUris.HttpNoContent).ConfigureAwait(false);
            return true;
        }
        var sourceIsFolder = Directory.Exists(sourceTarget);
        if (sourceIsFolder && IsSameOrUnder(sourceTarget, destFull))
        {
            await WriteEmptyAsync(context, HfsUris.HttpConflict).ConfigureAwait(false);
            return true;
        }

        var existingNode = data.Tree.UrlToNode(destination, data.Access);
        var destinationExists = existingNode is not null && ResourceExists(data.Tree, existingNode);
        var precondition = CheckPreconditions(context, destinationExists);
        if (precondition is not null)
        {
            await WriteEmptyAsync(context, precondition.Value).ConfigureAwait(false);
            return true;
        }

        var sourcePerm = CheckPermissionTree(data.Tree, source,
            copy ? PermissionKeys.CanRead : PermissionKeys.CanDelete, data.Access);
        if (!sourcePerm.IsAllowed)
        {
            await DenyAsync(context, sourcePerm.Code).ConfigureAwait(false);
            return true;
        }
        var destPerm = data.Tree.CheckPermission(destParent, PermissionKeys.CanUpload, data.Access);
        if (!destPerm.IsAllowed)
        {
            await DenyAsync(context, destPerm.Code).ConfigureAwait(false);
            return true;
        }
        if (destinationExists && existingNode is not null)
        {
            var overwritePerm = data.Tree.CheckPermission(existingNode, PermissionKeys.CanDelete, data.Access);
            if (!overwritePerm.IsAllowed)
            {
                await DenyAsync(context, overwritePerm.Code).ConfigureAwait(false);
                return true;
            }
        }

        try
        {
            if (copy)
                CopyPhysical(sourceTarget, destFull, sourceIsFolder);
            else
                MovePhysical(sourceTarget, destFull, sourceIsFolder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            await WriteEmptyAsync(context, HfsUris.HttpServerError).ConfigureAwait(false);
            return true;
        }
        if (!copy)
        {
            _locks.Release(path, descendants: true);
            _locks.Release(destination, descendants: true);
        }
        await WriteEmptyAsync(context, destinationExists ? HfsUris.HttpNoContent : HfsUris.HttpCreated).ConfigureAwait(false);
        return true;
    }

    private async Task<bool> LockAsync(HttpContext context, HfsRequestState state, string path)
    {
        var depth = context.Request.Headers["Depth"].ToString().Trim();
        if (!string.IsNullOrEmpty(depth) && depth != "0")
        {
            await WriteEmptyAsync(context, HfsUris.HttpConflict).ConfigureAwait(false);
            return true;
        }
        var body = await ReadBodyAsync(context).ConfigureAwait(false);
        if (body is null)
        {
            await WriteEmptyAsync(context, HfsUris.HttpPayloadTooLarge).ConfigureAwait(false);
            return true;
        }
        var key = LockKey(path);
        var token = GetProvidedLockToken(context);
        var username = Username(state);
        if (string.IsNullOrWhiteSpace(body))
        {
            if (token.Length == 0)
            {
                await WriteEmptyAsync(context, HfsUris.HttpBadRequest).ConfigureAwait(false);
                return true;
            }
            var existing = _locks.Find(key);
            if (existing is null || existing.Token != token || existing.Username != username)
            {
                await WriteEmptyAsync(context, HfsUris.HttpPreconditionFailed).ConfigureAwait(false);
                return true;
            }
            var refreshSeconds = ParseTimeout(context);
            _locks.Refresh(key, refreshSeconds);
            context.Response.Headers["Lock-Token"] = existing.Token;
            await WriteXmlAsync(context, BuildLockResponse(path, existing.Token, refreshSeconds), HfsUris.HttpOk)
                .ConfigureAwait(false);
            return true;
        }

        XDocument document;
        try
        {
            document = XDocument.Parse(body);
        }
        catch (XmlException)
        {
            await WriteEmptyAsync(context, HfsUris.HttpBadRequest).ConfigureAwait(false);
            return true;
        }
        var scope = FirstChildName(document, "lockscope");
        var type = FirstChildName(document, "locktype");
        if (!string.Equals(scope, "exclusive", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(type, "write", StringComparison.OrdinalIgnoreCase))
        {
            await WriteEmptyAsync(context, HfsUris.HttpConflict).ConfigureAwait(false);
            return true;
        }

        var data = CreateContext(state);
        var node = data.Tree.UrlToNode(path, data.Access);
        var exists = node is not null && ResourceExists(data.Tree, node);
        var permissionNode = exists ? node : data.Tree.UrlToNode(ParentPath(path), data.Access);
        if (permissionNode is null)
        {
            await WriteEmptyAsync(context, HfsUris.HttpConflict).ConfigureAwait(false);
            return true;
        }
        var permission = CheckPermissionTree(data.Tree, permissionNode,
            exists ? PermissionKeys.CanDelete : PermissionKeys.CanUpload, data.Access);
        if (!permission.IsAllowed)
        {
            await DenyAsync(context, permission.Code).ConfigureAwait(false);
            return true;
        }
        var seconds = ParseTimeout(context);
        var newToken = "urn:uuid:" + Guid.NewGuid().ToString("D");
        if (!_locks.TryAdd(key, newToken, username, seconds))
        {
            await WriteEmptyAsync(context, HfsUris.HttpLocked).ConfigureAwait(false);
            return true;
        }
        context.Response.Headers["Lock-Token"] = newToken;
        await WriteXmlAsync(context, BuildLockResponse(path, newToken, seconds), HfsUris.HttpOk).ConfigureAwait(false);
        return true;
    }

    private async Task<bool> UnlockAsync(HttpContext context, HfsRequestState state, string path)
    {
        var key = LockKey(path);
        var token = GetProvidedLockToken(context);
        var existing = _locks.Find(key);
        if (existing is null || token != existing.Token)
        {
            await WriteEmptyAsync(context, HfsUris.HttpBadRequest).ConfigureAwait(false);
            return true;
        }
        if (existing.Username != Username(state))
        {
            await WriteEmptyAsync(context, HfsUris.HttpPreconditionFailed).ConfigureAwait(false);
            return true;
        }
        _locks.Remove(key);
        context.Response.Headers["Lock-Token"] = existing.Token;
        await WriteEmptyAsync(context, HfsUris.HttpNoContent).ConfigureAwait(false);
        return true;
    }

    private async Task<bool> ProppatchAsync(HttpContext context, HfsRequestState state, string path)
    {
        if (IsLocked(context, state, path, descendants: false))
        {
            await WriteEmptyAsync(context, HfsUris.HttpLocked).ConfigureAwait(false);
            return true;
        }
        var data = CreateContext(state);
        var node = data.Tree.UrlToNode(path, data.Access);
        if (node is null || !ResourceExists(data.Tree, node))
            return false;
        var body = await ReadBodyAsync(context).ConfigureAwait(false);
        if (body is null)
        {
            await WriteEmptyAsync(context, HfsUris.HttpPayloadTooLarge).ConfigureAwait(false);
            return true;
        }
        if (string.IsNullOrWhiteSpace(body))
        {
            await WriteEmptyAsync(context, HfsUris.HttpBadRequest).ConfigureAwait(false);
            return true;
        }
        XDocument document;
        try
        {
            document = XDocument.Parse(body);
        }
        catch (XmlException)
        {
            await WriteEmptyAsync(context, HfsUris.HttpBadRequest).ConfigureAwait(false);
            return true;
        }
        var props = ParsePatchProps(document);
        if (props.Count == 0)
        {
            await WriteEmptyAsync(context, HfsUris.HttpBadRequest).ConfigureAwait(false);
            return true;
        }
        var check = CheckPermissionTree(data.Tree, node, PermissionKeys.CanDelete, data.Access);
        if (!check.IsAllowed)
        {
            await DenyAsync(context, check.Code).ConfigureAwait(false);
            return true;
        }

        var results = new List<(string Name, int Status)>();
        foreach (var (name, value) in props)
            results.Add((name, ApplyPatchProp(name, value, node)));
        var ns = XNamespace.Get(DavNamespace);
        var root = BuildPatchResponse(ns, BuildHref(path, data.Tree.NodeIsFolder(node) == true), results);
        await WriteXmlAsync(context, root, HfsUris.HttpMultiStatus).ConfigureAwait(false);
        return true;
    }

    private bool IsLocked(HttpContext context, HfsRequestState state, string path, bool descendants)
    {
        var username = Username(state);
        foreach (var held in _locks.Matching(LockKey(path), descendants))
        {
            if (held.Username != username || !HasLockToken(context, held.Token))
                return true;
        }
        return false;
    }

    private static string Username(HfsRequestState state) => state.Account?.Username ?? state.Username ?? "";

    private static string LockKey(string path)
    {
        var value = NormalizePath(path);
        return value == "/" ? "/" : value.TrimEnd('/');
    }

    private static string ParentPath(string path)
    {
        var value = NormalizePath(path);
        var slash = value.LastIndexOf('/');
        return slash <= 0 ? "/" : value[..slash];
    }

    private static string GetProvidedLockToken(HttpContext context)
    {
        var direct = context.Request.Headers["Lock-Token"].ToString().Trim().Trim('<', '>');
        if (direct.Length > 0)
            return direct;
        var match = Regex.Match(context.Request.Headers["If"].ToString(), "<([^>]+)>");
        return match.Success ? match.Groups[1].Value : "";
    }

    private static bool HasLockToken(HttpContext context, string token)
    {
        var headers = context.Request.Headers["Lock-Token"].ToString() + " " + context.Request.Headers["If"].ToString();
        if (headers.Contains("<" + token + ">", StringComparison.Ordinal))
            return true;
        return headers.Split([',', ';', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries)
            .Any(part => part.Trim('<', '>').Equals(token, StringComparison.Ordinal));
    }

    private static int ParseTimeout(HttpContext context)
    {
        var header = context.Request.Headers["Timeout"].ToString();
        var match = Regex.Match(header, @"Second-(\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!match.Success || !int.TryParse(match.Groups[1].Value, out var seconds) || seconds <= 0)
            return LockDefaultSeconds;
        return Math.Clamp(seconds, 1, LockMaxSeconds);
    }

    private static string FirstChildName(XDocument document, string elementName)
    {
        var element = document.Descendants().FirstOrDefault(x => x.Name.LocalName == elementName);
        return element?.Elements().FirstOrDefault()?.Name.LocalName ?? "";
    }

    private static XElement BuildLockResponse(string path, string token, int seconds)
    {
        var ns = XNamespace.Get(DavNamespace);
        return new XElement(ns + "prop",
            new XElement(ns + "lockdiscovery",
                new XElement(ns + "activelock",
                    new XElement(ns + "locktype", new XElement(ns + "write")),
                    new XElement(ns + "lockscope", new XElement(ns + "exclusive")),
                    new XElement(ns + "locktoken", new XElement(ns + "href", token)),
                    new XElement(ns + "lockroot", new XElement(ns + "href", path)),
                    new XElement(ns + "depth", "0"),
                    new XElement(ns + "timeout", "Second-" + seconds.ToString(CultureInfo.InvariantCulture)))));
    }

    private static async Task<string?> ReadBodyAsync(HttpContext context)
    {
        using var reader = new StreamReader(context.Request.Body, Encoding.UTF8,
            detectEncodingFromByteOrderMarks: true, bufferSize: 1024, leaveOpen: true);
        var text = await reader.ReadToEndAsync(context.RequestAborted).ConfigureAwait(false);
        return text.Length > MaxPropPatchBytes ? null : text;
    }

    private static List<(string Name, string Value)> ParsePatchProps(XDocument document)
    {
        var result = new List<(string Name, string Value)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var op in document.Descendants()
                     .Where(x => x.Name.LocalName is "set" or "remove"))
        {
            foreach (var prop in op.Elements().Where(x => x.Name.LocalName == "prop"))
            {
                foreach (var child in prop.Elements())
                {
                    var name = child.Name.LocalName;
                    if (seen.Add(name))
                        result.Add((name, child.Value));
                }
            }
        }
        return result;
    }

    private static bool IsLiveWriteProp(string name) =>
        name.Equals("win32lastmodifiedtime", StringComparison.OrdinalIgnoreCase)
        || name.Equals("win32lastaccesstime", StringComparison.OrdinalIgnoreCase)
        || name.Equals("win32fileattributes", StringComparison.OrdinalIgnoreCase);

    private static int ApplyPatchProp(string name, string value, VfsNode node)
    {
        if (ProtectedLiveProps.Contains(name))
            return HfsUris.HttpForbidden;
        if (!IsLiveWriteProp(name))
            return HfsUris.HttpOk;
        var source = node.Source;
        if (string.IsNullOrEmpty(source) || (!File.Exists(source) && !Directory.Exists(source)))
            return HfsUris.HttpForbidden;

        try
        {
            if (name.Equals("win32fileattributes", StringComparison.OrdinalIgnoreCase))
            {
                var names = ParseWindowsAttributes(value);
                if (names is null)
                    return HfsUris.HttpBadRequest;
                Win32FileAttributes.Set(source, names);
                return HfsUris.HttpOk;
            }
            if (!DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
                    DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out var date))
                return HfsUris.HttpBadRequest;
            var isFolder = Directory.Exists(source);
            var utc = date.UtcDateTime;
            if (name.Equals("win32lastaccesstime", StringComparison.OrdinalIgnoreCase))
            {
                if (isFolder) Directory.SetLastAccessTimeUtc(source, utc);
                else File.SetLastAccessTimeUtc(source, utc);
            }
            else
            {
                if (isFolder) Directory.SetLastWriteTimeUtc(source, utc);
                else File.SetLastWriteTimeUtc(source, utc);
            }
            return HfsUris.HttpOk;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                      or System.ComponentModel.Win32Exception or FormatException or OverflowException)
        {
            return HfsUris.HttpServerError;
        }
    }

    private static IReadOnlyList<string>? ParseWindowsAttributes(string value)
    {
        var text = value.Trim();
        if (text.Length == 0)
            return null;
        var prefixed = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
        var hex = prefixed || Regex.IsMatch(text, "^[0-9a-fA-F]{8}$");
        var numberText = prefixed ? text[2..] : text;
        if (!int.TryParse(numberText, hex ? NumberStyles.HexNumber : NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var flags) || flags < 0)
            return null;
        var names = new List<string>();
        if ((flags & 0x1) != 0) names.Add("ReadOnly");
        if ((flags & 0x2) != 0) names.Add("Hidden");
        if ((flags & 0x4) != 0) names.Add("System");
        if ((flags & 0x20) != 0) names.Add("Archive");
        if ((flags & 0x100) != 0) names.Add("Temporary");
        if ((flags & 0x2000) != 0) names.Add("NotContentIndexed");
        return names.Count == 0 ? ["Normal"] : names;
    }

    private static XElement BuildPatchResponse(
        XNamespace ns, string href, IReadOnlyList<(string Name, int Status)> results)
    {
        var groups = results.GroupBy(x => x.Status);
        return new XElement(ns + "multistatus",
            new XElement(ns + "response",
                new XElement(ns + "href", href),
                groups.Select(group => new XElement(ns + "propstat",
                    new XElement(ns + "prop", group.Select(x => new XElement(ns + x.Name))),
                    new XElement(ns + "status", "HTTP/1.1 " + group.Key + " " + StatusText(group.Key))))));
    }

    private static string StatusText(int status) => status switch
    {
        HfsUris.HttpOk => "OK",
        HfsUris.HttpBadRequest => "Bad Request",
        HfsUris.HttpForbidden => "Forbidden",
        HfsUris.HttpServerError => "Internal Server Error",
        _ => "",
    };

    private static PermissionResult CheckPermissionTree(
        VfsTree tree, VfsNode node, string permission, VfsAccess access)
    {
        var check = tree.CheckPermission(node, permission, access);
        if (!check.IsAllowed || tree.NodeIsFolder(node) != true)
            return check;
        foreach (var child in tree.WalkNode(node, access, new VfsWalkOptions(Depth: int.MaxValue)))
        {
            check = tree.CheckPermission(child, permission, access);
            if (!check.IsAllowed)
                return check;
        }
        return check;
    }

    private static int? CheckPreconditions(HttpContext context, bool destinationExists)
    {
        if (!destinationExists)
            return null;
        var ifNoneMatch = context.Request.Headers["If-None-Match"].ToString().Trim();
        if (ifNoneMatch == "*")
            return HfsUris.HttpPreconditionFailed;
        var overwrite = context.Request.Headers["Overwrite"].ToString().Trim();
        if (overwrite.Equals("F", StringComparison.OrdinalIgnoreCase))
            return HfsUris.HttpPreconditionFailed;
        // If / Lock-Token already participate through IsLocked(); no extra token check here.
        return null;
    }

    private static string NormalizeDestination(string raw, string revProxyPath)
    {
        var value = raw.Trim();
        if (Uri.TryCreate(value, UriKind.Absolute, out var uri))
            value = uri.AbsolutePath;
        else
        {
            var scheme = value.IndexOf("://", StringComparison.Ordinal);
            if (scheme >= 0)
            {
                var slash = value.IndexOf('/', scheme + 3);
                value = slash >= 0 ? value[slash..] : "/";
            }
        }
        if (!string.IsNullOrEmpty(revProxyPath)
            && value.StartsWith(revProxyPath, StringComparison.OrdinalIgnoreCase))
            value = value[revProxyPath.Length..];
        return NormalizePath(value);
    }

    private static bool SamePhysicalPath(string left, string right)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(left.TrimEnd(Path.DirectorySeparatorChar),
            right.TrimEnd(Path.DirectorySeparatorChar), comparison);
    }

    private static bool IsSameOrUnder(string parent, string child)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var root = parent.TrimEnd(Path.DirectorySeparatorChar);
        return child.Equals(root, comparison)
            || child.StartsWith(root + Path.DirectorySeparatorChar, comparison);
    }

    private static void CopyPhysical(string source, string destination, bool isFolder)
    {
        if (!isFolder)
        {
            File.Copy(source, destination, overwrite: true);
            return;
        }
        Directory.CreateDirectory(destination);
        foreach (var entry in Directory.EnumerateFileSystemEntries(source))
        {
            var name = Path.GetFileName(entry.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            var target = Path.Combine(destination, name);
            if (Directory.Exists(entry))
                CopyPhysical(entry, target, isFolder: true);
            else
                File.Copy(entry, target, overwrite: true);
        }
    }

    private static void MovePhysical(string source, string destination, bool isFolder)
    {
        if (isFolder)
        {
            if (Directory.Exists(destination))
                Directory.Delete(destination, recursive: true);
            Directory.Move(source, destination);
            return;
        }
        File.Move(source, destination, overwrite: true);
    }

    private static (VfsNode? Parent, string Name) ResolveParent(RequestData data, string path)
    {
        var lastSlash = path.LastIndexOf('/');
        var parentPath = lastSlash <= 0 ? "/" : path[..lastSlash];
        var encodedName = path[(lastSlash + 1)..];
        var name = PathUtil.SafeDecodeUriComponent(encodedName, "");
        if (string.IsNullOrEmpty(name) || !VfsNode.IsValidFileName(name) || name is "." or "..")
            return (null, "");
        var parent = data.Tree.UrlToNode(parentPath, data.Access);
        if (parent is null || parent.IsVirtual || string.IsNullOrEmpty(parent.Source)
            || data.Tree.NodeIsFolder(parent) != true)
            return (null, "");
        return (parent, name);
    }

    private static Task DenyAsync(HttpContext context, int status)
    {
        if (status == HfsUris.HttpUnauthorized)
            context.Response.Headers.WWWAuthenticate = HfsUris.BasicAuthenticateHeader;
        return WriteEmptyAsync(context, status);
    }

    private static void SetHeaders(HttpContext context, bool authenticate = false)
    {
        context.Response.Headers["DAV"] = "1,2";
        context.Response.Headers["MS-Author-Via"] = "DAV";
        context.Response.Headers.Allow = "OPTIONS,PROPFIND,PROPPATCH,DELETE,MOVE,COPY,LOCK,UNLOCK,MKCOL,PUT";
        if (authenticate)
            context.Response.Headers.WWWAuthenticate = HfsUris.BasicAuthenticateHeader;
    }

    private static async Task WriteEmptyAsync(HttpContext context, int status)
    {
        context.Response.StatusCode = status;
        context.Response.ContentLength = 0;
        await context.Response.Body.WriteAsync(Array.Empty<byte>(), context.RequestAborted).ConfigureAwait(false);
    }

    private static async Task WriteXmlAsync(HttpContext context, XElement root, int status)
    {
        var xml = "<?xml version=\"1.0\" encoding=\"utf-8\"?>" + root.ToString(SaveOptions.DisableFormatting);
        var bytes = Encoding.UTF8.GetBytes(xml);
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/xml; charset=utf-8";
        context.Response.ContentLength = bytes.Length;
        await context.Response.Body.WriteAsync(bytes, context.RequestAborted).ConfigureAwait(false);
    }

    private static int ParseDepth(string raw)
    {
        var value = raw.Trim();
        if (value.Length == 0 || value.Equals("infinity", StringComparison.OrdinalIgnoreCase))
            return int.MaxValue;
        if (value == "0")
            return 0;
        if (value == "1")
            return 1;
        return -1;
    }

    private static string NormalizePath(string path)
    {
        var value = path.Replace('\\', '/');
        while (value.StartsWith("//", StringComparison.Ordinal))
            value = value[1..];
        if (value.Length > 1)
            value = value.TrimEnd('/');
        return value.StartsWith('/') ? value : "/" + value;
    }

    private static string BuildHref(string path, bool isFolder)
    {
        var href = NormalizePath(path);
        return isFolder && !href.EndsWith('/') ? href + "/" : href.TrimEnd('/');
    }
}

internal sealed record WebDavLockEntry(string Key, string Token, string Username, DateTimeOffset Expires);

/// <summary>
/// Thread-safe in-process WebDAV lock table. Expired entries are purged lazily on
/// every operation so an abandoned client cannot block a resource indefinitely.
/// </summary>
internal sealed class WebDavLockStore
{
    private readonly object _sync = new();
    private readonly Dictionary<string, WebDavLockEntry> _locks = new(StringComparer.OrdinalIgnoreCase);

    public WebDavLockEntry? Find(string key)
    {
        var normalized = Normalize(key);
        lock (_sync)
        {
            if (!_locks.TryGetValue(normalized, out var entry))
                return null;
            if (entry.Expires <= DateTimeOffset.UtcNow)
            {
                _locks.Remove(normalized);
                return null;
            }
            return entry;
        }
    }

    public bool TryAdd(string key, string token, string username, int seconds)
    {
        var normalized = Normalize(key);
        lock (_sync)
        {
            PurgeExpiredLocked();
            if (_locks.ContainsKey(normalized))
                return false;
            _locks[normalized] = new WebDavLockEntry(
                normalized, token, username, DateTimeOffset.UtcNow.AddSeconds(seconds));
            return true;
        }
    }

    public void Refresh(string key, int seconds)
    {
        var normalized = Normalize(key);
        lock (_sync)
        {
            if (!_locks.TryGetValue(normalized, out var entry) || entry.Expires <= DateTimeOffset.UtcNow)
                return;
            _locks[normalized] = entry with { Expires = DateTimeOffset.UtcNow.AddSeconds(seconds) };
        }
    }

    public void Remove(string key)
    {
        lock (_sync)
        {
            _locks.Remove(Normalize(key));
        }
    }

    public IReadOnlyList<WebDavLockEntry> Matching(string key, bool descendants)
    {
        var normalized = Normalize(key);
        lock (_sync)
        {
            PurgeExpiredLocked();
            if (!descendants)
                return _locks.TryGetValue(normalized, out var exact) ? [exact] : [];
            var prefix = normalized == "/" ? "/" : normalized + "/";
            return _locks.Values
                .Where(x => x.Key.Equals(normalized, StringComparison.OrdinalIgnoreCase)
                            || x.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }
    }

    public void Release(string path, bool descendants)
    {
        var normalized = Normalize(path);
        lock (_sync)
        {
            _locks.Remove(normalized);
            if (!descendants)
                return;
            var prefix = normalized == "/" ? "/" : normalized + "/";
            foreach (var key in _locks.Keys
                         .Where(x => x.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                         .ToList())
                _locks.Remove(key);
        }
    }

    private void PurgeExpiredLocked()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var key in _locks.Where(x => x.Value.Expires <= now).Select(x => x.Key).ToList())
            _locks.Remove(key);
    }

    private static string Normalize(string key)
    {
        var value = key.Replace('\\', '/');
        if (value.Length > 1)
            value = value.TrimEnd('/');
        return value.StartsWith('/') ? value : "/" + value;
    }
}
