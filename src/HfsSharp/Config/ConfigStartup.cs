using System.Text.Json;
using System.Text.Json.Nodes;

namespace HfsSharp.Config;

/// <summary>Result of parsing CLI arguments and HFS_* environment variables.</summary>
public sealed class StartupOptions
{
    public required string WorkingDirectory { get; init; }
    public string? ConfigFile { get; init; }
    public bool ShowVersion { get; init; }
    public bool ShowHelp { get; init; }
    public bool EnvBootstrap { get; init; }
    public required IReadOnlyDictionary<string, JsonElement> CliValues { get; init; }
    public required IReadOnlyDictionary<string, JsonElement> EnvValues { get; init; }
}

/// <summary>
/// Command line and environment configuration bootstrap, mirroring the HFS rules:
/// <list type="bullet">
/// <item><c>--NAME VALUE</c> (or <c>--NAME=VALUE</c>) overrides configuration values; values use JSON syntax with a plain-string fallback.</item>
/// <item><c>HFS_&lt;NAME&gt;</c> environment variables (upper case, hyphens become underscores) apply at startup.</item>
/// <item>When <c>HFS_ENV_BOOTSTRAP</c> is set, environment values apply only if the stored configuration is empty.</item>
/// <item><c>--cwd DIR</c> chooses the working directory; otherwise the executable directory is used when writable, else <c>%USERPROFILE%\.hfs</c>.</item>
/// </list>
/// </summary>
public static class ConfigStartup
{
    private static readonly Lazy<Dictionary<string, string>> EnvNameToKey = new(() =>
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in HfsConfigService.AllKeys)
            map[ToEnvName(key)] = key;
        return map;
    });

    public static string ToEnvName(string key) => "HFS_" + key.ToUpperInvariant().Replace('-', '_');

    public static StartupOptions Parse(
        string[] args,
        IDictionary<string, string?>? env = null,
        string? currentDirectory = null,
        string? exeDirectory = null,
        string? homeDirectory = null,
        Func<string, bool>? isWritable = null)
    {
        env ??= ReadProcessEnvironment();
        currentDirectory ??= Directory.GetCurrentDirectory();
        exeDirectory ??= AppContext.BaseDirectory;
        homeDirectory ??= Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        var cliValues = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        string? cwd = null;
        string? configFile = null;
        var showVersion = false;
        var showHelp = false;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg == "--")
                break;
            if (arg is "-h" or "--help")
            {
                showHelp = true;
                continue;
            }
            if (arg == "-v" || arg == "--version")
            {
                showVersion = true;
                continue;
            }
            if (!arg.StartsWith("--", StringComparison.Ordinal) || arg.Length <= 2)
                continue;

            string name;
            string? inlineValue = null;
            var eq = arg.IndexOf('=');
            if (eq > 2)
            {
                name = arg[2..eq];
                inlineValue = arg[(eq + 1)..];
            }
            else
            {
                name = arg[2..];
            }

            string? value = inlineValue;
            if (value is null && i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                value = args[++i];
            }

            if (name == "cwd")
            {
                if (!string.IsNullOrEmpty(value))
                    cwd = value;
                continue;
            }
            if (name == "config")
            {
                if (!string.IsNullOrEmpty(value))
                    configFile = value;
                continue;
            }
            if (name == "version")
            {
                showVersion = true;
                continue;
            }
            if (name == "help")
            {
                showHelp = true;
                continue;
            }
            if (!HfsConfigService.IsKnownKey(name))
                continue;

            // A bare --flag on a boolean key means true; other bare flags are ignored (no value).
            if (value is null)
            {
                var defaultNode = JsonSerializer.SerializeToNode(new HfsConfig(), HfsJsonContext.Default.HfsConfig) as JsonObject;
                if (defaultNode?[name] is JsonValue valueNode && valueNode.TryGetValue<bool>(out _))
                    cliValues[name] = ConfigJson.True;
                continue;
            }

            cliValues[name] = ParseConfigValue(value);
        }

        var envValues = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (envName, raw) in env)
        {
            if (raw is null || !envName.StartsWith("HFS_", StringComparison.OrdinalIgnoreCase))
                continue;
            if (!EnvNameToKey.Value.TryGetValue(envName, out var key))
                continue;
            envValues[key] = ParseConfigValue(raw);
        }

        var workingDirectory = cwd is not null
            ? Path.GetFullPath(cwd, currentDirectory)
            : ResolveDefaultWorkingDirectory(exeDirectory, homeDirectory, isWritable);

        var configPath = configFile is not null ? Path.GetFullPath(configFile, currentDirectory) : null;

        var envBootstrap = env.TryGetValue("HFS_ENV_BOOTSTRAP", out var envBootstrapRaw)
            && !string.IsNullOrEmpty(envBootstrapRaw);

        return new StartupOptions
        {
            WorkingDirectory = workingDirectory,
            ConfigFile = configPath,
            ShowVersion = showVersion,
            ShowHelp = showHelp,
            EnvBootstrap = envBootstrap,
            CliValues = cliValues,
            EnvValues = envValues,
        };
    }

    /// <summary>
    /// On Windows the executable directory is preferred when writable (so a portable
    /// hfs.exe keeps its files nearby), otherwise the user's ~/.hfs folder is used.
    /// </summary>
    public static string ResolveDefaultWorkingDirectory(
        string exeDirectory,
        string homeDirectory,
        Func<string, bool>? isWritable = null)
    {
        if (!OperatingSystem.IsWindows())
            return Path.Combine(homeDirectory, ".hfs");

        isWritable ??= IsDirectoryWritable;
        return isWritable(exeDirectory) ? exeDirectory : Path.Combine(homeDirectory, ".hfs");
    }

    private static bool IsDirectoryWritable(string directory)
    {
        try
        {
            if (!Directory.Exists(directory))
                return false;
            var probe = Path.Combine(directory, ".hfs-write-test-" + Guid.NewGuid().ToString("N"));
            using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
            {
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Applies CLI and environment values to the configuration service.
    /// CLI values win over environment values; environment values are skipped when
    /// <c>HFS_ENV_BOOTSTRAP</c> is enabled and a stored configuration already exists.
    /// </summary>
    public static IReadOnlyList<ConfigChanged> ApplyTo(HfsConfigService service, StartupOptions options)
    {
        ArgumentNullException.ThrowIfNull(service);
        ArgumentNullException.ThrowIfNull(options);

        var merged = new Dictionary<string, JsonElement?>(StringComparer.Ordinal);
        var applyEnv = !options.EnvBootstrap || !service.HasPersistedConfig;
        if (applyEnv)
        {
            foreach (var (key, value) in options.EnvValues)
                merged[key] = value;
        }
        foreach (var (key, value) in options.CliValues)
            merged[key] = value;

        return merged.Count == 0 ? [] : service.SetValues(merged);
    }

    public static JsonElement ParseConfigValue(string raw)
    {
        if (string.IsNullOrEmpty(raw))
            return ConfigJson.String("");

        try
        {
            using var doc = JsonDocument.Parse(raw);
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return ConfigJson.String(raw);
        }
    }

    private static Dictionary<string, string?> ReadProcessEnvironment()
    {
        var result = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string key)
                result[key] = entry.Value as string;
        }
        return result;
    }
}
