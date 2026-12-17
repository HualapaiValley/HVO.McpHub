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
        File.CreateSymbolicLink(Path.Combine(root.FullName, "Diagnostics__ApiKey"), outside);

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
