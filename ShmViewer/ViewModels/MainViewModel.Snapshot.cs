using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using ShmViewer.Core.Snapshot;
using ShmViewer.Views.Dialogs;
using System.IO;
using System.Text;

namespace ShmViewer.ViewModels;

public partial class MainViewModel
{
    private const string SnapshotNoticeTitle = "RealTime Viewer · 스냅샷 저장";
    private int _realTimeVersion;

    [ObservableProperty] private bool _isTakingSnapshot;
    [ObservableProperty] private bool _isOpeningSnapshot;

    /// <summary>스냅샷 저장 폴더 (기본: exe 경로\Snapshots)</summary>
    public Func<string> SnapshotDirectory { get; set; } = ShmSnapshotFile.DefaultDirectory;
    public Action<string, string> ShowInfoNotice { get; set; } = UserNotice.ShowInfo;
    /// <summary>테스트에서 SHM 읽기를 바꿀 때 사용. null이면 실제 SHM을 읽는다.</summary>
    internal Func<string, int, byte[]>? SnapshotReader { get; set; }

    public bool CanTakeSnapshot => !_disposed && !IsTakingSnapshot && Tabs.Any(t => t.IsRunning);
    public bool CanOpenSnapshot => !_disposed && !IsOpeningSnapshot;

    partial void OnIsTakingSnapshotChanged(bool value) => NotifySnapshotCommands();
    partial void OnIsOpeningSnapshotChanged(bool value) => NotifySnapshotCommands();

    private void NotifySnapshotCommands()
    {
        OnPropertyChanged(nameof(CanTakeSnapshot));
        TakeSnapshotCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanOpenSnapshot));
        OpenSnapshotCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanTakeSnapshot))]
    private Task TakeSnapshot() => TakeSnapshotAsync();

    /// <summary>Run 중인 모든 SHM 탭을 각각 스냅샷 파일로 저장하고, 끝나면 알림창을 한 번 띄운다.</summary>
    public async Task<IReadOnlyList<ShmSnapshotResult>> TakeSnapshotAsync()
    {
        if (_disposed || IsTakingSnapshot) return Array.Empty<ShmSnapshotResult>();
        var headerFiles = HeaderFiles.Where(f => f.IsAvailable).Select(f => f.Path).ToArray();
        var requests = Tabs.Select(t => t.CreateSnapshotRequest(headerFiles)).OfType<ShmSnapshotRequest>().ToArray();
        if (requests.Length == 0)
        {
            ShowInfoNotice(SnapshotNoticeTitle, "Run 중인 SHM 탭이 없습니다.\n스냅샷을 저장할 탭을 먼저 Run 하세요.");
            return Array.Empty<ShmSnapshotResult>();
        }

        IsTakingSnapshot = true;
        try
        {
            var directory = SnapshotDirectory();
            var capturedAt = DateTimeOffset.Now;
            var reader = SnapshotReader;
            var results = await Task.Run(() => ShmSnapshotService.Capture(requests, directory, capturedAt, reader));
            if (_disposed) return results;

            var message = BuildSnapshotMessage(results, directory, capturedAt);
            if (results.All(r => r.Succeeded)) ShowInfoNotice(SnapshotNoticeTitle, message);
            else ShowErrorNotice(SnapshotNoticeTitle, message);
            return results;
        }
        finally { if (!_disposed) IsTakingSnapshot = false; }
    }

    private static string BuildSnapshotMessage(IReadOnlyList<ShmSnapshotResult> results, string directory, DateTimeOffset capturedAt)
    {
        var saved = results.Where(r => r.Succeeded).ToArray();
        var failed = results.Where(r => !r.Succeeded).ToArray();
        var text = new StringBuilder();
        text.AppendLine(failed.Length == 0
            ? $"스냅샷 {saved.Length}개를 저장했습니다."
            : saved.Length == 0 ? "스냅샷을 저장하지 못했습니다." : $"스냅샷 {saved.Length}개를 저장했고 {failed.Length}개는 실패했습니다.");
        text.AppendLine($"저장 시각: {capturedAt:yyyy-MM-dd HH:mm:ss}");
        if (saved.Length > 0)
        {
            text.AppendLine().AppendLine("저장 위치: " + directory);
            foreach (var result in saved) text.AppendLine("  • " + Path.GetFileName(result.FilePath));
        }
        if (failed.Length > 0)
        {
            text.AppendLine().AppendLine("저장 실패:");
            foreach (var result in failed) text.AppendLine($"  • {result.ShmName}: {result.Error}");
        }
        return text.ToString().TrimEnd();
    }

    [RelayCommand(CanExecute = nameof(CanOpenSnapshot))]
    private async Task OpenSnapshot()
    {
        var directory = SnapshotDirectory();
        var dialog = new OpenFileDialog
        {
            Title = "SHM 스냅샷 열기", Filter = "SHM 스냅샷|*.html;*.htm|모든 파일|*.*", Multiselect = true,
            InitialDirectory = Directory.Exists(directory) ? directory : string.Empty
        };
        if (dialog.ShowDialog() != true) return;
        foreach (var path in dialog.FileNames)
            if (!await OpenSnapshotAsync(path)) break;
    }

    /// <summary>스냅샷 파일을 읽기 전용 SHM 탭으로 연다. 이미 연 파일이면 그 탭을 선택한다.</summary>
    public async Task<bool> OpenSnapshotAsync(string path)
    {
        if (!CanOpenSnapshot) return false;
        var fullPath = Path.GetFullPath(path);
        var opened = Tabs.FirstOrDefault(t => t.IsSnapshot && string.Equals(t.StructureFilePath, fullPath, StringComparison.OrdinalIgnoreCase));
        if (opened != null) { SelectedTab = opened; return true; }

        var version = _realTimeVersion;
        ShmTabViewModel? candidate = null;
        IsOpeningSnapshot = true;
        ParserStatus = "스냅샷 여는 중...";
        try
        {
            var snapshot = await Task.Run(() => ShmSnapshotFile.Load(fullPath));
            if (_disposed || version != _realTimeVersion) return false;
            candidate = new() { ShowErrorNotice = (title, message) => ShowErrorNotice(title, message) };
            candidate.InitializeFromSnapshot(snapshot, fullPath);
            await candidate.BuildTreeAsync();
            if (_disposed || version != _realTimeVersion) return false;
            if (!candidate.IsTreeBuilt || candidate.HasUnresolvedTypes) throw new InvalidDataException(candidate.StatusText);
            candidate.ShowSnapshotValues();
            Tabs.Add(candidate); SelectedTab = candidate; candidate = null;
            ParserStatus = "스냅샷 열기 완료: " + fullPath;
            return true;
        }
        catch (Exception ex)
        {
            if (!_disposed && version == _realTimeVersion)
            {
                ParserStatus = "스냅샷 열기 실패: " + ex.Message;
                ShowErrorNotice("RealTime Viewer · 스냅샷 열기 실패", fullPath + "\n" + ex.Message);
            }
            return false;
        }
        finally { candidate?.Dispose(); if (!_disposed) IsOpeningSnapshot = false; }
    }
}
