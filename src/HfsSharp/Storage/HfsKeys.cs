namespace HfsSharp.Storage;

/// <summary>Key spaces used in the BLite store (values are UTF-8 JSON).</summary>
public static class HfsKeys
{
    public const string ConfigPrefix = "config:";
    public const string AccountPrefix = "account:";
    public const string VfsPrefix = "vfs:";
    public const string PluginPrefix = "plugin:";
    public const string StatPrefix = "stat:";
    public const string IpsPrefix = "ips:";
    public const string FileAttrPrefix = "attr:";
    public const string UploadOwnerPrefix = "upload-owner:";
    public const string SessionStampPrefix = "sessionStamp:";
    public const string CustomHtmlKey = "custom-html:value";
    public const string LangPrefix = "lang:";

    public static string Config(string name) => ConfigPrefix + name;
    public static string Account(string userName) => AccountPrefix + userName;
    public static string Vfs(string name) => VfsPrefix + name;
    public static string Plugin(string name) => PluginPrefix + name;
    public static string Stat(string name) => StatPrefix + name;
    public static string Ips(string ip) => IpsPrefix + ip;
    public static string FileAttr(string key) => FileAttrPrefix + key;
    public static string UploadOwner(string key) => UploadOwnerPrefix + key;
    public static string SessionStamp(string userName) => SessionStampPrefix + userName;
}
