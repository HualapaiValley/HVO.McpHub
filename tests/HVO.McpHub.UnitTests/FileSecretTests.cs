using System.Collections;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using HVO.McpHub.Host;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace HVO.McpHub.UnitTests;

public sealed class FileSecretTests : IDisposable
{
    private readonly DirectoryInfo _parent = Directory.CreateTempSubdirectory("mcp-file-tests-");

    [Fact]
    public void MissingDirectoryIsOptional()
    {
        var missing = Path.Combine(_parent.FullName, "missing");
        var configuration = Load(missing);
        Assert.Null(configuration["Diagnostics:ApiKey"]);
    }

    [Fact]
    public void ClassifiesAnEmptyRegularFileByType()
    {
        var path = Path.Combine(_parent.FullName, "secret-é");
        File.WriteAllText(path, "");

        Assert.True(SecretFileType.IsRegular(new FileInfo(path)));
        Assert.False(SecretFileType.IsRegular(new FileInfo(Path.Combine(_parent.FullName, "missing"))));
        Assert.False(SecretFileType.IsRegular(_parent));
    }

    [Fact]
    public void TrimsOnlyTrailingLineEndings()
    {
        var value = " " + Convert.ToHexString(RandomNumberGenerator.GetBytes(32)) + " ";
        File.WriteAllText(Path.Combine(_parent.FullName, "Diagnostics__ApiKey"), value + "\r\n\n");
        var configuration = Load(_parent.FullName);
        Assert.True(configuration["Diagnostics:ApiKey"] == value, "The secret value did not round-trip.");
    }

    [Theory]
    [InlineData("../outside")]
    [InlineData("nested/../outside")]
    [InlineData("nested/outside")]
    [InlineData("unreadable")]
    public void InvalidOrUnreadableSelectionFailsClosed(string path)
    {
        var root = _parent.CreateSubdirectory("secrets");
        var error = Assert.Throws<InvalidOperationException>(() => Load(root.FullName, path));
        Assert.DoesNotContain(_parent.FullName, error.Message);
    }

    [Fact]
    public void AbsoluteOutsideSelectionIsRejected()
    {
        var root = _parent.CreateSubdirectory("secrets");
        var outside = Path.Combine(_parent.FullName, "outside");
        File.WriteAllText(outside, "");
        Assert.Throws<InvalidOperationException>(() => Load(root.FullName, outside));
    }

    [Fact]
    public void SymbolicLinkToAnOutsideFileIsRejected()
    {
        var root = _parent.CreateSubdirectory("secrets");
        var outside = Path.Combine(_parent.FullName, "outside");
        File.WriteAllText(outside, "");
        var link = File.CreateSymbolicLink(Path.Combine(root.FullName, "Diagnostics__ApiKey"), outside);

        Assert.False(SecretFileType.IsRegular(link));
        Assert.Throws<InvalidOperationException>(() => Load(root.FullName));
    }

    [Fact]
    public void SymbolicLinkInTheDirectoryPathIsRejected()
    {
        var root = _parent.CreateSubdirectory("secrets");
        var alias = Path.Combine(_parent.FullName, "alias");
        Directory.CreateSymbolicLink(alias, root.FullName);

        Assert.Throws<InvalidOperationException>(() => Load(alias));
    }

    [Fact]
    public void UnrelatedPlatformFileVariablesAreIgnored()
    {
        var configuration = new ConfigurationManager { ["Secrets:Directory"] = _parent.FullName };
        configuration.AddFileSecrets(new Hashtable
        {
            ["SSL_CERT_FILE"] = "/etc/ssl/certs/ca-certificates.crt",
            ["AWS_WEB_IDENTITY_TOKEN_FILE"] = "/outside",
            ["AWS_SHARED_CREDENTIALS_FILE"] = "/outside",
            ["PIP_CONFIG_FILE"] = "/outside"
        });

        Assert.DoesNotContain(configuration.GetChildren(), section => section.Key != "Secrets");
    }

    [Fact]
    public void ClaimedFileVariableOutsideDirectoryFailsClosed()
    {
        var configuration = new ConfigurationManager { ["Secrets:Directory"] = _parent.FullName };
        Assert.Throws<InvalidOperationException>(() =>
            configuration.AddFileSecrets(new Hashtable { ["Diagnostics__ApiKey_FILE"] = "/etc/passwd" }));
    }

    [Fact]
    public void DirectoriesInSecretMountAreRejected()
    {
        _parent.CreateSubdirectory("Diagnostics__ApiKey");
        Assert.Throws<InvalidOperationException>(() => Load(_parent.FullName));
    }

    [Fact]
    public void UnixSocketsInSecretMountAreRejected()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        var socketPath = Path.Combine(_parent.FullName, "Diagnostics__ApiKey");
        socket.Bind(new UnixDomainSocketEndPoint(socketPath));

        Assert.False(SecretFileType.IsRegular(new FileInfo(socketPath)));
        var error = Assert.Throws<InvalidOperationException>(() => Load(_parent.FullName));
        Assert.Contains("regular file", error.Message);
    }

    [Fact]
    public void UnixFifosAndDeviceFilesAreNotRegularSecretFiles()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return;
        }

        var path = Path.Combine(_parent.FullName, "fifo");
        Assert.Equal(0, MakeFifo(path, (uint)(UnixFileMode.UserRead | UnixFileMode.UserWrite)));
        Assert.False(SecretFileType.IsRegular(new FileInfo(path)));
        Assert.False(SecretFileType.IsRegular(new FileInfo("/dev/null")));
    }

    [DllImport("System.Native", EntryPoint = "SystemNative_MkFifo")]
    private static extern int MakeFifo([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mode);

    private static IConfiguration Load(string root, string? path = null)
    {
        var overrides = new Dictionary<string, string>();
        if (path is not null)
        {
            overrides["Diagnostics__ApiKey"] = path;
        }

        return new ConfigurationBuilder().Add(new FileSecretSource(root, overrides)).Build();
    }

    public void Dispose() => _parent.Delete(recursive: true);
}
