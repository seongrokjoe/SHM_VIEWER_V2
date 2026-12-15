using ShmViewer.Core.Snapshot;
using System.IO;

namespace ShmViewer.ViewModels;

public partial class ShmTabViewModel
{
    public bool IsSnapshot => Source == ShmTabSource.Snapshot;

    /// <summary>스냅샷 탭이 표시하는 원본 바이트. 스냅샷 탭이 아니면 null.</summary>
    public byte[]? SnapshotData { get; private set; }
    public DateTimeOffset? SnapshotCapturedAt { get; private set; }

    internal void InitializeFromSnapshot(ShmSnapshot snapshot, string path)
    {
        Source = ShmTabSource.Snapshot;
        StructureFilePath = Path.GetFullPath(path);
        SnapshotData = snapshot.Data;
        SnapshotCapturedAt = snapshot.Meta.CapturedAt;
        ShmName = snapshot.Schema.ShmName;
        StructName = snapshot.Schema.StructName;
        RefreshMode = Enum.Parse<RefreshMode>(snapshot.Schema.RefreshMode);
        Initialize(snapshot.Schema.Database, snapshot.Schema.RootType);
        OnPropertyChanged(nameof(Source)); OnPropertyChanged(nameof(IsSnapshot));
        OnPropertyChanged(nameof(StructureFilePath)); OnPropertyChanged(nameof(CanRun));
    }

    /// <summary>트리 생성 후 스냅샷 값을 채운다. 이후 펼치는 노드도 같은 스냅샷 값으로 만들어진다.</summary>
    internal void ShowSnapshotValues()
    {
        if (SnapshotData == null || !IsTreeBuilt) return;
        ApplySnapshot(SnapshotData);
        LastRefreshTime = SnapshotCapturedAt?.ToString("yyyy-MM-dd HH:mm:ss.fff") ?? "-";
        IsStatusError = false;
        StatusText = $"스냅샷 (읽기 전용) · 저장 시각 {SnapshotCapturedAt:yyyy-MM-dd HH:mm:ss} · Total Size: {SnapshotData.Length:N0} bytes";
    }

    /// <summary>Run 중인 탭의 스냅샷 저장 요청. Run 중이 아니면 null.</summary>
    internal ShmSnapshotRequest? CreateSnapshotRequest(IReadOnlyList<string> headerFiles)
    {
        if (_disposed || !IsRunning || IsSnapshot || _db == null || _rootType == null) return null;
        IReadOnlyList<string> sources = Source == ShmTabSource.StructureFile && StructureFilePath != null
            ? new[] { StructureFilePath }
            : headerFiles;
        return new(ShmName, StructName, RefreshMode.ToString(), _db, _rootType, sources);
    }
}
