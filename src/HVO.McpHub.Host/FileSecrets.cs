using System.Collections;

namespace HVO.McpHub.Host;

internal static class FileSecrets
{
    public static void AddFileSecrets(this ConfigurationManager configuration)
    {
        var files = Environment.GetEnvironmentVariables().Cast<DictionaryEntry>()
            .Where(entry => ((string)entry.Key).EndsWith("_FILE", StringComparison.Ordinal))
            .ToDictionary(entry => ((string)entry.Key)[..^"_FILE".Length], entry => (string)entry.Value!);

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
                    foreach (var entry in root.EnumerateFiles())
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

        private static string ReadFile(FileInfo file)
        {
            RejectLink(file);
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
