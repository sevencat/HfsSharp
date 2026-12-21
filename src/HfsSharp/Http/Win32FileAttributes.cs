using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace HfsSharp.Http;

[SupportedOSPlatform("windows")]
internal static partial class Win32FileAttributesNative
{
    private const string Kernel32 = "kernel32.dll";

    [LibraryImport(Kernel32, EntryPoint = "GetFileAttributesW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    internal static partial uint GetFileAttributes(string path);

    [LibraryImport(Kernel32, EntryPoint = "SetFileAttributesW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool SetFileAttributes(string path, uint attributes);
}

/// <summary>
/// Windows file attributes via source-generated P/Invoke, replacing fswin / fs-x-attributes.
/// Names match the .NET <see cref="FileAttributes"/> enum used by the HFS API contract.
/// </summary>
public static class Win32FileAttributes
{
    private const uint InvalidAttributes = uint.MaxValue;

    private const uint ReadOnly = 0x00000001;
    private const uint Hidden = 0x00000002;
    private const uint System = 0x00000004;
    private const uint Directory = 0x00000010;
    private const uint Archive = 0x00000020;
    private const uint Temporary = 0x00000100;
    private const uint SparseFile = 0x00000200;
    private const uint ReparsePoint = 0x00000400;
    private const uint Compressed = 0x00000800;
    private const uint Offline = 0x00001000;
    private const uint NotContentIndexed = 0x00002000;
    private const uint Encrypted = 0x00004000;

    private const uint SettableMask = ReadOnly | Hidden | System | Archive | Temporary
        | SparseFile | NotContentIndexed | Encrypted;

    private static readonly (string Name, uint Flag)[] Flags =
    [
        ("ReadOnly", ReadOnly),
        ("Hidden", Hidden),
        ("System", System),
        ("Directory", Directory),
        ("Archive", Archive),
        ("Temporary", Temporary),
        ("SparseFile", SparseFile),
        ("ReparsePoint", ReparsePoint),
        ("Compressed", Compressed),
        ("Offline", Offline),
        ("NotContentIndexed", NotContentIndexed),
        ("Encrypted", Encrypted),
    ];

    public static bool IsSettable(string name) =>
        name.Equals("Normal", StringComparison.OrdinalIgnoreCase)
        || Flags.Any(x => x.Flag is not (Directory or ReparsePoint or Compressed or Offline)
            && x.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    public static IReadOnlyList<string> Get(string path)
    {
        if (!OperatingSystem.IsWindows())
            return GetFallback(path);

        var value = Win32FileAttributesNative.GetFileAttributes(path);
        if (value == InvalidAttributes)
            throw new Win32Exception(Marshal.GetLastPInvokeError());

        var result = new List<string>();
        foreach (var (name, flag) in Flags)
            if ((value & flag) == flag)
                result.Add(name);
        return result.Count == 0 ? ["Normal"] : result;
    }

    public static void Set(string path, IReadOnlyList<string> names)
    {
        if (!OperatingSystem.IsWindows())
        {
            SetFallback(path, names);
            return;
        }

        var value = Win32FileAttributesNative.GetFileAttributes(path);
        if (value == InvalidAttributes)
            throw new Win32Exception(Marshal.GetLastPInvokeError());

        value &= ~SettableMask;
        foreach (var name in names)
        {
            if (name.Equals("Normal", StringComparison.OrdinalIgnoreCase))
                continue;
            var flag = Flags.FirstOrDefault(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Flag;
            if (flag == 0 || (flag & SettableMask) == 0)
                throw new ArgumentException("Unsupported file attribute: " + name, nameof(names));
            value |= flag;
        }

        if (!Win32FileAttributesNative.SetFileAttributes(path, value))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
    }

    private static IReadOnlyList<string> GetFallback(string path)
    {
        var flags = File.GetAttributes(path);
        var result = new List<string>();
        foreach (var name in Enum.GetNames<FileAttributes>())
            if (name != "Normal" && flags.HasFlag(Enum.Parse<FileAttributes>(name)))
                result.Add(name);
        return result.Count == 0 ? ["Normal"] : result;
    }

    private static void SetFallback(string path, IReadOnlyList<string> names)
    {
        var flags = (FileAttributes)0;
        foreach (var name in names)
            if (!name.Equals("Normal", StringComparison.OrdinalIgnoreCase))
                flags |= Enum.Parse<FileAttributes>(name, ignoreCase: true);
        File.SetAttributes(path, flags == 0 ? FileAttributes.Normal : flags);
    }
}
