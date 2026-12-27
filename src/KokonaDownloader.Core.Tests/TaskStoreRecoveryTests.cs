using KokonaDownloader.Core.Engine;

namespace KokonaDownloader.Core.Tests;

public class TaskStoreRecoveryTests : IDisposable
{
    private readonly string _work = TestEnv.NewWorkDir();
    private string StorePath => Path.Combine(_work, "tasks.json");
    private EngineConfig Config => new()
    {
        Aria2Path = "unused",
        WorkDir = _work,
        DefaultDownloadDir = _work,
        SegmentedPartsDir = Path.Combine(_work, "parts"),
        UseSegmentedProtocol = true,
    };

    private string OldPart()
    {
        Directory.CreateDirectory(Config.SegmentedPartsDir!);
        var part = Path.Combine(Config.SegmentedPartsDir!, "seg-2.kdpart");
        foreach (var file in new[] { part, part + ".state.json" })
        {
            File.WriteAllText(file, "preserve");
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddHours(-25));
        }
        return part;
    }

    [Fact]
    public async Task DamagedRowPreservesOriginalAndUnmatchedPartsAcrossRestarts()
    {
        const string original = """[{"Gid":"valid"},{"Gid":"seg-2","TaskNumber":"oops"}]""";
        File.WriteAllText(StorePath, original);
        var part = OldPart();
        var store = new TaskStore(StorePath);
        Assert.NotNull(store.GetMeta("valid"));
        await using (var engine = new DownloadEngine(Config, store))
        {
            Assert.Equal(0, engine.SweepOrphanParts());
            store.AddMeta("new", new TaskMeta { Gid = "new" });
        }
        Assert.Equal(original, File.ReadAllText(StorePath));
        Assert.Equal("preserve", File.ReadAllText(part));
        Assert.Equal("preserve", File.ReadAllText(part + ".state.json"));

        var reopened = new TaskStore(StorePath);
        Assert.NotNull(reopened.GetMeta("new"));
        Assert.True(reopened.LoadIncomplete);
        File.WriteAllText(StorePath, """[{"Gid":"valid"},{"Gid":"seg-2","TaskNumber":2}]""");
        var repaired = new TaskStore(StorePath);
        repaired.SaveNow();
        Assert.False(File.Exists(StorePath + ".recovery"));
        Assert.Equal(3, new TaskStore(StorePath).All().Count);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("[]", true)]
    [InlineData("[", false)]
    public async Task CleanupRequiresAnIntactTaskList(string? content, bool sweep)
    {
        if (content != null) File.WriteAllText(StorePath, content);
        var part = OldPart();
        var store = new TaskStore(StorePath);
        await using var engine = new DownloadEngine(Config, store);
        Assert.Equal(sweep ? 1 : 0, engine.SweepOrphanParts());
        Assert.Equal(!sweep, File.Exists(part));
        Assert.Equal(!sweep, File.Exists(part + ".state.json"));
        store.SaveNow();
        if (content == "[") Assert.Equal(content, File.ReadAllText(StorePath));
    }

    public void Dispose()
    {
        try { Directory.Delete(_work, true); } catch { }
    }
}
