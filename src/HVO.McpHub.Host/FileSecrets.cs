using System.Collections;
using System.Runtime.InteropServices;

namespace HVO.McpHub.Host;

internal static class FileSecrets
{
    public static void AddFileSecrets(this ConfigurationManager configuration, IDictionary? environment = null)
    {
        const string suffix = "_FILE";
        var files = (environment ?? Environment.GetEnvironmentVariables()).Cast<DictionaryEntry>()
            .Where(entry => ((string)entry.Key).EndsWith(suffix, StringComparison.Ordinal))
            .Select(entry => (Stem: ((string)entry.Key)[..^suffix.Length], Path: (string)entry.Value!))
            .Where(entry => entry.Stem.Contains("__", StringComparison.Ordinal))
            .ToDictionary(entry => entry.Stem, entry => entry.Path);

        ((IConfigurationBuilder)configuration).Add(
            new FileSecretSource(configuration["Secrets:Directory"] ?? "/run/secrets", files));
    }
}

internal sealed class FileSecretSource(string directory, IReadOnlyDictionary<string, string> files)
    : IConfigurationSource
{
    public IConfigurationProvider Build(IConfigurationBuilder builder) => new Provider(directory, files);

    private sealed class Provider(string directory, IReadOnlyDictionary<string, string> files) : ConfigurationProvider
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
                        if (!values.TryAdd(ConfigKey(entry.Name), ReadFile(entry)))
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
                    var key = ConfigKey(name);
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

        private static string ConfigKey(string name)
        {
            if (name.Contains(':') || name.Split("__").Any(string.IsNullOrWhiteSpace))
            {
                throw new InvalidOperationException("A file secret has an invalid configuration key.");
            }

            return name.Replace("__", ConfigurationPath.KeyDelimiter, StringComparison.Ordinal);
        }

        private static string ReadFile(FileSystemInfo file)
        {
            RejectLink(file);
            var isRegular = OperatingSystem.IsLinux() ? LinuxFileType.IsRegular(file.FullName)
                : OperatingSystem.IsWindows() && file.Exists &&
                    (file.Attributes & (FileAttributes.Directory | FileAttributes.Device | FileAttributes.ReparsePoint)) == 0;
            if (!isRegular)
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

internal static class LinuxFileType
{
    private const int CurrentDirectory = -100; // AT_FDCWD
    private const int NoFollow = 0x100; // AT_SYMLINK_NOFOLLOW
    private const uint FileType = 1; // STATX_TYPE
    private const ushort TypeMask = 0xf000; // S_IFMT
    private const ushort Regular = 0x8000; // S_IFREG

    public static bool IsRegular(string path)
    {
        try
        {
            return Statx(CurrentDirectory, path, NoFollow, FileType, out var result) == 0 &&
                (result.Mask & FileType) != 0 && (result.Mode & TypeMask) == Regular;
        }
        catch (Exception exception) when (exception is EntryPointNotFoundException or DllNotFoundException)
        {
            return false;
        }
    }

    // The Linux statx ABI fixes the size and offsets independently of the architecture.
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct StatxResult
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(28)] public ushort Mode;
    }

    [DllImport("libc", EntryPoint = "statx", CharSet = CharSet.Ansi)]
    private static extern int Statx(int directory, string path, int flags, uint mask, out StatxResult result);
}
