using System.Text.Json;
using LocationConsole.Core.Devices;
using Microsoft.Extensions.Time.Testing;

namespace LocationConsole.Tests.Devices;

public sealed class RecoveryStoreTests : IDisposable
{
    private readonly FakeTimeProvider _time = new();
    private readonly string _directory = Directory.CreateTempSubdirectory("lc-recovery-").FullName;

    private string FilePath => Path.Combine(_directory, "sub", "recovery.json");

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void FirstRun_CreatesStableSalt()
    {
        var first = Load();
        Assert.Equal(64, first.Salt.Length);
        Assert.False(first.WasUnreadable);
        Assert.Equal(first.Salt, Load().Salt);
    }

    [Fact]
    public void Resolve_RemovesOnlyThatDevice_AcrossRestarts()
    {
        var store = Load();
        store.Mark("x");
        store.Mark("y");
        store.Mark("y");
        Assert.Equal(["x", "y"], Load().Unresolved.Order());
        store.Resolve("y");
        store.Resolve("missing");
        Assert.Equal(["x"], store.Unresolved);
        Assert.Equal(["x"], Load().Unresolved);
    }

    [Fact]
    public void File_HasOnlyExpectedItems()
    {
        Load().Mark("x");
        using var json = JsonDocument.Parse(File.ReadAllText(FilePath));
        Assert.Equal(["salt", "unresolved"], json.RootElement.EnumerateObject().Select(p => p.Name).Order());
        var entry = Assert.Single(json.RootElement.GetProperty("unresolved").EnumerateArray().ToList());
        Assert.Equal(["fingerprint", "since"], entry.EnumerateObject().Select(p => p.Name).Order());
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(FilePath)!));
    }

    [Theory]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("""{"salt":"短い","unresolved":[]}""")]
    [InlineData("""{"salt":null,"unresolved":null}""")]
    public void CorruptFile_WarnsAndStartsFresh(string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, content);
        var store = Load();
        Assert.True(store.WasUnreadable);
        Assert.Empty(store.Unresolved);
        Assert.Equal(64, store.Salt.Length);
        Assert.Equal(content, File.ReadAllText(Path.Combine(_directory, "sub", "recovery.broken.json")));
        store.Mark("x");
        Assert.True(Load().WasUnreadable); // 起動し直しただけでは消さない
        Load().AcknowledgeUnreadable();
        Assert.False(Load().WasUnreadable);
        Assert.Equal(["x"], Load().Unresolved);
    }

    [Fact]
    public void LockedFile_IsNeverOverwritten()
    {
        Load().Mark("x");
        RecoveryStore store;
        using (new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.None))
            store = Load();
        Assert.True(store.WasUnreadable);
        Assert.Throws<IOException>(() => store.Mark("y"));
        store.AcknowledgeUnreadable();
        Assert.Equal(["x"], Load().Unresolved);
    }

    [Fact]
    public async Task BrieflyLockedFile_IsRead()
    {
        Load().Mark("x");
        var locked = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.None);
        var release = Task.Run(async () =>
        {
            await Task.Delay(150, TestContext.Current.CancellationToken);
            locked.Dispose();
        }, TestContext.Current.CancellationToken);
        var store = Load();
        await release;
        Assert.False(store.WasUnreadable);
        Assert.Equal(["x"], store.Unresolved);
    }

    [Fact]
    public void UnwritableFile_ThrowsAndIsNotMarked()
    {
        var store = Load();
        using (new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.Throws<IOException>(() => store.Mark("x"));
        Assert.Empty(store.Unresolved);
        store.Mark("x");
        Assert.Equal(["x"], Load().Unresolved);
    }

    private RecoveryStore Load() => RecoveryStore.Load(FilePath, _time);
}
