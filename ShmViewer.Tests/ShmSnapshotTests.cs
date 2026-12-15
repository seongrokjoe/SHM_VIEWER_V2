using System.IO;
using System.IO.MemoryMappedFiles;
using System.Text;
using System.Text.Json;
using ShmViewer.Core;
using ShmViewer.Core.Mapper;
using ShmViewer.Core.Model;
using ShmViewer.Core.Parser;
using ShmViewer.Core.Snapshot;
using ShmViewer.ViewModels;
using Xunit;

namespace ShmViewer.Tests;

public sealed class ShmSnapshotTests
{
    private sealed class Workspace : IDisposable
    {
        public string DirectoryPath { get; } = Path.Combine(Path.GetTempPath(), "ShmViewer.Tests", Guid.NewGuid().ToString("N"));
        public string SnapshotDirectory => Path.Combine(DirectoryPath, "Snapshots");
        public string HeaderPath => Path.Combine(DirectoryPath, "sample.h");
        public TypeDatabase Database { get; }

        public Workspace(string header)
        {
            Directory.CreateDirectory(DirectoryPath);
            File.WriteAllText(HeaderPath, header);
            Database = new HeaderParserService().Parse(new[] { HeaderPath }).Database;
        }

        public TypeInfo Type(string name) => Database.ResolveType(name) ?? throw new InvalidOperationException(name);
        public void Dispose() { try { Directory.Delete(DirectoryPath, true); } catch (IOException) { } }
    }

    private static readonly DateTimeOffset CapturedAt = new(2026, 12, 15, 14, 30, 52, 123, TimeSpan.FromHours(9));

    private static ShmSnapshotRequest Request(Workspace ws, string root, string shmName = "SNAP_TEST")
        => new(shmName, root, "Manual", ws.Database, ws.Type(root), new[] { ws.HeaderPath });

    private static string WriteHtml(ShmSnapshotRequest request, byte[] data)
    {
        using var stream = new MemoryStream();
        ShmSnapshotFile.Write(stream, request, data, CapturedAt);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static string Block(string html, string id)
    {
        var marker = $" id=\"{id}\">";
        var start = html.IndexOf(marker, StringComparison.Ordinal) + marker.Length;
        return html[start..html.IndexOf("</script>", start, StringComparison.Ordinal)];
    }

    private static int CountOf(string text, string value)
    {
        var count = 0;
        for (var i = text.IndexOf(value, StringComparison.Ordinal); i >= 0; i = text.IndexOf(value, i + 1, StringComparison.Ordinal)) count++;
        return count;
    }

    // 스냅샷 HTML의 트리 → "name|type|offset|size|value|spare" (깊이 우선)
    private static List<string> DescribeSnapshot(string html)
    {
        using var json = JsonDocument.Parse(Block(html, "shm-snapshot-tree"));
        var strings = json.RootElement.GetProperty("s").EnumerateArray().Select(e => e.GetString()!).ToArray();
        var lines = new List<string>();
        void Visit(JsonElement node)
        {
            lines.Add($"{strings[node[0].GetInt32()]}|{strings[node[1].GetInt32()]}|{node[2].GetInt32()}|{node[3].GetInt32()}|" +
                      $"{strings[node[4].GetInt32()]}|{(node[5].GetInt32() & 1) == 1}");
            if (node.GetArrayLength() > 6)
                foreach (var child in node[6].EnumerateArray()) Visit(child);
        }
        Visit(json.RootElement.GetProperty("r"));
        return lines;
    }

    // RealTime Viewer 트리(DataMapper)를 끝까지 펼쳐 같은 형식으로
    private static List<string> DescribeViewer(TypeDatabase database, TypeInfo root, byte[] data)
    {
        var lines = new List<string>();
        void Visit(TreeNodeViewModel node)
        {
            if (node.IsLazy) node.ExpandLoad();
            lines.Add($"{node.Name}|{node.TypeName}|{node.Offset}|{node.Size}|{node.Value}|{node.IsSpare}");
            foreach (var child in node.Children) Visit(child);
        }
        Visit(new DataMapper(database).Map(data, root));
        return lines;
    }

    [Theory]
    [InlineData("enum E { Off=0, On=7 }; struct Child { E state; char name[6]; }; typedef Child Alias; struct Root { Alias a; Alias b; short matrix[2][3]; void *ptr; char text[8]; bool flag; double value; float f; long long big; unsigned char raw[4]; int reserved[2]; };")]
    [InlineData("struct Root { union { int x; float y; }; unsigned int a:3; unsigned int :5; unsigned int b:8; int spare[2]; struct { unsigned short lo:4; unsigned short hi:12; } bits; };")]
    [InlineData("#pragma pack(push, 1)\nstruct Child { char c; int n; }; struct Root { Child a[3]; short b; Child grid[2][2]; };\n#pragma pack(pop)")]
    [InlineData("struct Item { int id; char tag[4]; }; struct Root { int count; Item items[150]; };")]
    public void SnapshotTreeMatchesViewerTreeAndFileRoundTrips(string header)
    {
        using var ws = new Workspace(header);
        var request = Request(ws, "Root");
        var data = Enumerable.Range(0, request.RootType.TotalSize).Select(i => (byte)(i * 7 + 3)).ToArray();

        var html = WriteHtml(request, data);
        var expected = DescribeViewer(ws.Database, request.RootType, data);
        Assert.Equal(expected, DescribeSnapshot(html));

        var snapshot = ShmSnapshotFile.Read(html);
        Assert.Equal(data, snapshot.Data);
        Assert.Equal(("SNAP_TEST", "Root", CapturedAt), (snapshot.Meta.ShmName, snapshot.Meta.StructName, snapshot.Meta.CapturedAt));
        Assert.Equal(new[] { ws.HeaderPath }, snapshot.Meta.SourceFiles);
        Assert.Equal(expected.Count, snapshot.Meta.NodeCount);
        Assert.Equal(ShmSchemaFile.Serialize("SNAP_TEST", "Root", "Manual", request.RootType),
            ShmSchemaFile.Serialize(snapshot.Schema.ShmName, snapshot.Schema.StructName, snapshot.Schema.RefreshMode, snapshot.Schema.RootType));
        Assert.Equal(expected, DescribeViewer(snapshot.Schema.Database, snapshot.Schema.RootType, snapshot.Data));
    }

    [Fact]
    public void ScriptBlocksCannotBeBrokenAndDamagedFilesAreRejected()
    {
        using var ws = new Workspace("struct Root { char text[24]; int value; };");
        var request = Request(ws, "Root", "Global\\</script><b>SNAP");
        var data = new byte[request.RootType.TotalSize];
        Encoding.ASCII.GetBytes("</script><img src=x>").CopyTo(data, 0);

        var html = WriteHtml(request, data);
        Assert.Equal(5, CountOf(html, "</script>"));
        Assert.DoesNotContain("<img", html);
        Assert.DoesNotContain("<b>SNAP", html);
        Assert.Contains("|\"</script><img src=x>\"|", DescribeSnapshot(html)[1]);
        Assert.Equal("Global\\</script><b>SNAP", ShmSnapshotFile.Read(html).Meta.ShmName);

        var otherBytes = Convert.ToBase64String(Enumerable.Repeat((byte)1, data.Length).ToArray());
        var tampered = html.Replace(Block(html, "shm-snapshot-data"), otherBytes);
        Assert.Contains("SHA-256", Assert.Throws<InvalidDataException>(() => ShmSnapshotFile.Read(tampered)).Message);
        Assert.Throws<InvalidDataException>(() => ShmSnapshotFile.Read(html.Replace(ShmSnapshotFile.Kind, "Other.Kind")));
        Assert.Throws<InvalidDataException>(() => ShmSnapshotFile.Read(html.Replace(Block(html, "shm-snapshot-data"), "@@@")));
        Assert.Throws<InvalidDataException>(() => ShmSnapshotFile.Read(html[..html.IndexOf("id=\"shm-snapshot-schema\"", StringComparison.Ordinal)]));
        Assert.Throws<InvalidDataException>(() => ShmSnapshotFile.Read("<html><body>hello</body></html>"));
    }

    [Fact]
    public void CaptureReadsEveryShmFirstThenWritesOneFilePerShm()
    {
        using var ws = new Workspace("struct Root { int value; };");
        var requests = new[] { Request(ws, "Root", "Global\\SHM_A"), Request(ws, "Root", "SHM_B"), Request(ws, "Root", "A/B"), Request(ws, "Root", "A_B") };
        var reads = new List<string>();
        var results = ShmSnapshotService.Capture(requests, ws.SnapshotDirectory, CapturedAt, (name, _) =>
        {
            Assert.False(Directory.Exists(ws.SnapshotDirectory));
            reads.Add(name);
            return name == "SHM_B" ? throw new IOException("SHM 없음") : BitConverter.GetBytes(name.Length);
        });

        Assert.Equal(requests.Select(r => r.ShmName), reads);
        Assert.Equal(new[] { "Snapshot_20261215_143052_Global_SHM_A.html", null, "Snapshot_20261215_143052_A_B.html", "Snapshot_20261215_143052_A_B_2.html" },
            results.Select(r => r.FilePath == null ? null : Path.GetFileName(r.FilePath)));
        Assert.Equal("SHM 없음", results[1].Error);
        Assert.Equal(3, Directory.GetFiles(ws.SnapshotDirectory).Length);
        Assert.Equal(BitConverter.GetBytes("A_B".Length), ShmSnapshotFile.Load(results[3].FilePath!).Data);
    }

    [Fact]
    public async Task SnapshotSavesEachRunningTabAndReopensAsReadOnlyTab()
    {
        using var ws = new Workspace("enum Mode { Idle = 0, Running = 5 }; struct Child { int count; Mode mode; }; struct Root { int value; char text[8]; Child items[3]; };");
        var store = new ShmSchemaTests.MemoryStore();
        using var vm = new MainViewModel(store) { SnapshotDirectory = () => ws.SnapshotDirectory };
        var infos = new List<string>(); var errors = new List<string>();
        vm.ShowInfoNotice = (_, message) => infos.Add(message);
        vm.ShowErrorNotice = (_, message) => errors.Add(message);
        vm.AddHeaderFiles(new[] { ws.HeaderPath }); await vm.Initialization;

        var suffix = Guid.NewGuid().ToString("N");
        var names = new[] { "snap_a_" + suffix, "snap_b_" + suffix, "snap_idle_" + suffix };
        foreach (var name in names)
        {
            vm.NewShmName = name; vm.NewStructName = "Root"; vm.NewRefreshMode = RefreshMode.Manual;
            vm.LoadShmTabCommand.Execute(null);
        }
        Assert.Equal(3, vm.Tabs.Count);
        Assert.False(vm.CanTakeSnapshot);
        Assert.Empty(await vm.TakeSnapshotAsync());
        Assert.Contains("Run 중인 SHM 탭이 없습니다", Assert.Single(infos));
        infos.Clear();

        var size = ws.Type("Root").TotalSize;
        byte[] Data(int value)
        {
            var bytes = new byte[size];
            BitConverter.GetBytes(value).CopyTo(bytes, 0);
            Encoding.ASCII.GetBytes("snap").CopyTo(bytes, 4);
            BitConverter.GetBytes(5).CopyTo(bytes, 16); // items[0].mode
            return bytes;
        }
        static void Write(MemoryMappedFile memory, byte[] bytes)
        {
            using var access = memory.CreateViewAccessor();
            access.WriteArray(0, bytes, 0, bytes.Length);
            access.Flush();
        }

        var memories = new List<MemoryMappedFile>();
        try
        {
            for (var i = 0; i < 2; i++)
            {
                var memory = MemoryMappedFile.CreateOrOpen(names[i], size);
                memories.Add(memory);
                Write(memory, Data(100 + i));
                await vm.Tabs[i].Run();
                Assert.True(vm.Tabs[i].IsRunning);
            }
            Assert.True(vm.CanTakeSnapshot);

            var results = await vm.TakeSnapshotAsync();
            Assert.Equal(names.Take(2), results.Select(r => r.ShmName));
            Assert.All(results, r => Assert.Matches(@"^Snapshot_\d{8}_\d{6}_snap_[ab]_\w+\.html$", Path.GetFileName(r.FilePath)));
            Assert.Empty(errors);
            var notice = Assert.Single(infos);
            Assert.Contains("스냅샷 2개를 저장했습니다.", notice);
            Assert.Contains(ws.SnapshotDirectory, notice);
            Assert.Equal(2, Directory.GetFiles(ws.SnapshotDirectory).Length);

            // 저장 후 SHM 값이 바뀌어도 스냅샷은 저장 시점 값을 보여준다.
            Write(memories[0], Data(999));
            vm.Tabs[0].ManualRefreshCommand.Execute(null);
            Assert.Equal("999", vm.Tabs[0].RootNodes[0].Children.Single(n => n.Name == "value").Value);

            var file = results[0].FilePath!;
            Assert.True(await vm.OpenSnapshotAsync(file));
            var snapshotTab = vm.SelectedTab!;
            Assert.True(snapshotTab.IsSnapshot);
            Assert.Equal((names[0], "Root", Path.GetFullPath(file)), (snapshotTab.ShmName, snapshotTab.StructName, snapshotTab.StructureFilePath));
            Assert.StartsWith("[스냅샷] " + names[0], snapshotTab.TabTitle);
            Assert.False(snapshotTab.CanRun); Assert.False(snapshotTab.IsManualMode);
            var root = Assert.Single(snapshotTab.RootNodes);
            Assert.Equal("100", root.Children.Single(n => n.Name == "value").Value);
            Assert.Equal("\"snap\"", root.Children.Single(n => n.Name == "text").Value);
            var item = root.Children.Single(n => n.Name == "items").Children[0];
            item.ExpandLoad();
            Assert.Equal("Running(5)", item.Children.Single(n => n.Name == "mode").Value);
            await snapshotTab.Run();
            Assert.False(snapshotTab.IsRunning);
            Assert.Equal(4, vm.Tabs.Count);
            Assert.Equal(names, store.State.Tabs.Select(t => t.ShmName));

            // 같은 파일은 기존 탭 선택, 같은 SHM 이름의 Load는 실시간 탭 선택
            vm.SelectedTab = vm.Tabs[1];
            Assert.True(await vm.OpenSnapshotAsync(file));
            Assert.Same(snapshotTab, vm.SelectedTab); Assert.Equal(4, vm.Tabs.Count);
            vm.NewShmName = names[0]; vm.LoadShmTabCommand.Execute(null);
            Assert.Same(vm.Tabs[0], vm.SelectedTab);

            // 스냅샷 탭과 Stop한 탭은 저장 대상이 아니다.
            vm.Tabs[1].Stop();
            var again = await vm.TakeSnapshotAsync();
            Assert.Equal(names[0], Assert.Single(again).ShmName);
            Assert.Equal(3, Directory.GetFiles(ws.SnapshotDirectory).Length);
            Assert.Equal(Data(999), ShmSnapshotFile.Load(again[0].FilePath!).Data);

            // 실패하면 오류 알림 한 번
            vm.SnapshotReader = (_, _) => throw new IOException("boom");
            Assert.False(Assert.Single(await vm.TakeSnapshotAsync()).Succeeded);
            Assert.Contains("boom", Assert.Single(errors));
            Assert.Equal(2, infos.Count);
        }
        finally
        {
            foreach (var tab in vm.Tabs) tab.Stop();
            foreach (var memory in memories) memory.Dispose();
        }
    }

    [Fact]
    public async Task InvalidSnapshotFileReportsErrorAndAddsNoTab()
    {
        using var ws = new Workspace("struct Root { int value; };");
        using var vm = new MainViewModel(new ShmSchemaTests.MemoryStore());
        var errors = new List<string>(); vm.ShowErrorNotice = (_, message) => errors.Add(message);
        var path = Path.Combine(ws.DirectoryPath, "not_snapshot.html");
        File.WriteAllText(path, "<html><body>hello</body></html>");

        Assert.False(await vm.OpenSnapshotAsync(path));
        Assert.Empty(vm.Tabs);
        Assert.Contains("스냅샷 파일이 아닙니다", Assert.Single(errors));
        Assert.False(vm.IsOpeningSnapshot);
    }
}
