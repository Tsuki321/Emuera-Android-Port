using System.IO.Compression;
using EraTW.Content;
using Xunit;

namespace Emuera.Tests;

public sealed class GameContentStoreTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "eratw-content-" + Guid.NewGuid());
    private static readonly string First = new('a', 40);
    private static readonly string Second = new('b', 40);

    [Fact]
    public async Task ImportsAndReplacesOnlyThePlayableSnapshot()
    {
        var store = new GameContentStore(root);
        using var initial = Archive(First, ("ERB/older.erb", "old"));
        var previous = await store.InstallAsync(initial, null, null, default);
        Assert.Equal(previous, store.OpenForPlay());

        using var update = Archive(Second, ("resources/synthetic.bin", "opaque"),
            ("Emuera.exe", "desktop"), ("resources/library.dll", "desktop"));
        var current = await store.InstallAsync(update, Second, null, default);

        Assert.Equal(Second, store.Installed!.Revision);
        Assert.Equal("opaque", File.ReadAllText(Path.Combine(current.Directory, "resources", "synthetic.bin")));
        Assert.False(File.Exists(Path.Combine(current.Directory, "Emuera.exe")));
        Assert.False(File.Exists(Path.Combine(current.Directory, "resources", "library.dll")));
        Assert.False(File.Exists(Path.Combine(current.Directory, "ERB", "older.erb")));
        Assert.True(File.Exists(Path.Combine(previous.Directory, "ERB", "older.erb")));
        using var same = new MemoryStream();
        Assert.Equal(current, await store.InstallAsync(same, Second, null, default));
    }

    [Fact]
    public async Task FailedUpdatePreservesTheInstalledGame()
    {
        var store = new GameContentStore(root);
        using var initial = Archive(First);
        await store.InstallAsync(initial, First, null, default);
        using var mismatched = Archive(First);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.InstallAsync(mismatched, Second, null, default));
        using var traversal = Archive(Second, ("ERB/../../escaped", "bad"));
        await Assert.ThrowsAsync<InvalidDataException>(() => store.InstallAsync(traversal, Second, null, default));
        using var good = Archive(Second);
        Assert.Equal(First, store.Installed!.Revision);
        Assert.Equal(Second, (await store.InstallAsync(good, Second, null, default)).Revision);
    }

    private static MemoryStream Archive(string revision, params (string Path, string Value)[] extras)
    {
        var bytes = new MemoryStream();
        using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
        {
            zip.Comment = revision;
            foreach (var (path, value) in new[] { ("CSV/GameBase.csv", "TITLE,Fixture"), ("ERB/main.ERB", "@SYSTEM_TITLE") }.Concat(extras))
            {
                using var writer = new StreamWriter(zip.CreateEntry("anon-tw-fixture/" + path).Open());
                writer.Write(value);
            }
        }
        bytes.Position = 0;
        return bytes;
    }

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }
}
