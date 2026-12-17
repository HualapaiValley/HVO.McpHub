using System.Collections;
using System.Runtime.InteropServices;

namespace HVO.McpHub.Host;

internal static class FileSecrets
{
    public static void AddFileSecrets(this ConfigurationManager configuration, IDictionary? environment = null,
        IReadOnlyDictionary<string, string>? fileSettings = null)
    {
        const string suffix = "_FILE";
        var mappedStems = new HashSet<string>(fileSettings?.Values ?? [], StringComparer.OrdinalIgnoreCase);
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var overrides = (environment ?? Environment.GetEnvironmentVariables()).Cast<DictionaryEntry>()
            .Where(entry => ((string)entry.Key).EndsWith(suffix, StringComparison.Ordinal))
            .Select(entry => (Stem: ((string)entry.Key)[..^suffix.Length], Path: (string)entry.Value!))
            .Where(entry => entry.Stem.Contains("__", StringComparison.Ordinal));

        foreach (var (stem, path) in overrides)
        {
            // Mapped file settings also accept the environment section spelling __FILE.
            var key = stem.EndsWith('_') && mappedStems.Contains(stem[..^1]) ? stem[..^1] : stem;
            if (!files.TryAdd(key, path))
            {
                throw new InvalidOperationException("File secret overrides contain duplicate configuration keys.");
            }
        }

        foreach (var (setting, stem) in fileSettings ?? new Dictionary<string, string>())
        {
            if (configuration[setting] is { } path && !files.TryAdd(stem, path))
            {
                throw new InvalidOperationException("File secret overrides contain duplicate configuration keys.");
            }
        }

        var inlineCameraKeys = new[] { "Providers:Cameras:Username", "Providers:Cameras:Password" }
            .Where(key => !string.IsNullOrEmpty(configuration[key]))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        ((IConfigurationBuilder)configuration).Add(
            new FileSecretSource(configuration["Secrets:Directory"] ?? "/run/secrets", files, inlineCameraKeys));
    }

    internal static string ConfigKey(string name)
    {
        if (name.Contains(':') || name.Split("__").Any(string.IsNullOrWhiteSpace))
        {
            throw new InvalidOperationException("A file secret has an invalid configuration key.");
        }

        return name.Replace("__", ConfigurationPath.KeyDelimiter, StringComparison.Ordinal);
    }
}

internal sealed class FileSecretSource(
    string directory, IReadOnlyDictionary<string, string> files, IReadOnlySet<string>? inlineCameraKeys = null)
    : IConfigurationSource
{
    public IConfigurationProvider Build(IConfigurationBuilder builder) => new Provider(directory, files, inlineCameraKeys);

    private sealed class Provider(
        string directory, IReadOnlyDictionary<string, string> files, IReadOnlySet<string>? inlineCameraKeys) : ConfigurationProvider
    {
        public override void Load()
        {
            try
            {
                var root = new DirectoryInfo(Path.GetFullPath(directory));
                for (var segment = root; segment is not null; segment = segment.Parent)
                {
                    RejectLink(segment);
                }

                var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                if (root.Exists)
                {
                    foreach (var entry in root.EnumerateFileSystemInfos())
                    {
                        var key = FileSecrets.ConfigKey(entry.Name);
                        RejectCameraConflict(key);
                        if (!values.TryAdd(key, ReadFile(entry)))
                        {
                            throw new InvalidOperationException("The secrets directory contains duplicate configuration keys.");
                        }
                    }
                }
                else if (File.Exists(root.FullName))
                {
                    throw new InvalidOperationException("The configured secrets directory is a file.");
                }

                var overrides = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var (name, path) in files)
                {
                    var key = FileSecrets.ConfigKey(name);
                    RejectCameraConflict(key);
                    if (!overrides.Add(key))
                    {
                        throw new InvalidOperationException("File secret overrides contain duplicate configuration keys.");
                    }

                    // Only direct children of the operator-managed directory may be selected.
                    var fileName = Path.GetFileName(path);
                    if (fileName is "" or "." or ".." ||
                        (path != fileName && path != Path.Combine(root.FullName, fileName)) ||
                        fileName.Contains('\\'))
                    {
                        throw new InvalidOperationException("A file secret override must select a direct child of the secrets directory.");
                    }

                    values[key] = ReadFile(new FileInfo(Path.Combine(root.FullName, fileName)));
                }

                Data = values;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                // File exceptions can include filenames and directory layout.
                throw new InvalidOperationException("The file secret configuration could not be read.");
            }
        }

        private void RejectCameraConflict(string key)
        {
            if (inlineCameraKeys?.Contains(key) == true)
            {
                throw new InvalidOperationException("Configure either an inline or a file-backed value for each camera credential.");
            }
        }

        private static string ReadFile(FileSystemInfo file)
        {
            RejectLink(file);
            if (!SecretFileType.IsRegular(file))
            {
                throw new InvalidOperationException("A file secret must be a readable regular file.");
            }

            return File.ReadAllText(file.FullName).TrimEnd('\r', '\n');
        }

        private static void RejectLink(FileSystemInfo entry)
        {
            if (entry.LinkTarget is not null || (entry.Exists && entry.Attributes.HasFlag(FileAttributes.ReparsePoint)))
            {
                throw new InvalidOperationException("Symbolic links are disallowed in the file secret configuration.");
            }
        }
    }
}

internal static class SecretFileType
{
    private const int TypeMask = 0xf000; // S_IFMT
    private const int Regular = 0x8000; // S_IFREG

    public static bool IsRegular(FileSystemInfo file)
    {
        if (OperatingSystem.IsWindows())
        {
            return file.Exists &&
                (file.Attributes & (FileAttributes.Directory | FileAttributes.Device | FileAttributes.ReparsePoint)) == 0;
        }

        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return false;
        }

        try
        {
            return LStat(file.FullName, out var status) == 0 && (status.Mode & TypeMask) == Regular;
        }
        catch (Exception exception) when (exception is EntryPointNotFoundException or DllNotFoundException)
        {
            return false;
        }
    }

    // The .NET 10 runtime shim used by System.IO normalizes lstat across Unix ABIs.
    // Match its FileStatus buffer from System.Native/pal_io.h, including padding.
    [StructLayout(LayoutKind.Explicit, Size = 120)]
    private struct UnixFileStatus
    {
        [FieldOffset(4)] public int Mode;
    }

    [DllImport("System.Native", EntryPoint = "SystemNative_LStat")]
    private static extern int LStat([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out UnixFileStatus status);
}
