using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using ShmViewer.Core;
using ShmViewer.Core.Impact;
using ShmViewer.Core.Parser;
using ShmViewer.Views.Dialogs;
using System.Collections.ObjectModel;
using System.IO;
using System.Windows;

namespace ShmViewer.ViewModels;

/// <summary>
/// Change Impact 탭. 헤더를 불러온 뒤 사용자가 입력한 변경점(enum 멤버 삭제, #define/const 값 변경, 선언문 교체)이
/// 분석 대상 구조체의 어느 멤버에 영향을 주는지 보여준다. 헤더 파일은 고치지 않는다.
/// </summary>
public partial class ImpactViewModel : ObservableObject, IDisposable
{
    private readonly IImpactSettingsStore _settings;
    private readonly Func<string, bool> _confirm;
    private readonly ChangeImpactAnalyzer _analyzer;
    private int _version;
    private bool _disposed;
    private bool _changingSettings;
    private IReadOnlyList<HeaderSource> _baselineSources = Array.Empty<HeaderSource>();
    private ParseResult? _baseline;

    public Action ShowSctcNotice { get; set; } = UserNotice.ShowSctcRequirement;
    public Task Initialization { get; private set; } = Task.CompletedTask;
    public ObservableCollection<HeaderFileEntry> HeaderFiles { get; } = new();
    public ObservableCollection<string> TargetStructs { get; } = new();

    [ObservableProperty] private bool _useSctc;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _status = "헤더 파일을 추가하거나 Use SCTC를 켜세요.";
    [ObservableProperty] private string _settingsError = string.Empty;
    [ObservableProperty] private string _newTargetName = string.Empty;

    public bool CanEditInputs => !IsBusy;

    public ImpactViewModel(IImpactSettingsStore? settings = null, Func<string, bool>? confirm = null, ChangeImpactAnalyzer? analyzer = null)
    {
        _settings = settings ?? new ImpactSettingsStorage();
        _confirm = confirm ?? (message => MessageBox.Show(message, "Change Impact", MessageBoxButton.YesNo,
            MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes);
        _analyzer = analyzer ?? new ChangeImpactAnalyzer();
        Changes.CollectionChanged += (_, _) => OnChangesChanged();
        HeaderFiles.CollectionChanged += (_, _) => AnalyzeCommand.NotifyCanExecuteChanged();
        TargetStructs.CollectionChanged += (_, _) => AnalyzeCommand.NotifyCanExecuteChanged();
        try
        {
            var saved = _settings.Load();
            // RealTime Viewer와 같이 SCTC 기본 설정은 다음 실행 때 이어가지 않는다.
            if (saved.UseSctc) { saved = new(false, new(), new()); _settings.Save(saved); }
            foreach (var path in saved.Headers.Distinct(StringComparer.OrdinalIgnoreCase)) HeaderFiles.Add(new(path));
            foreach (var target in saved.Targets.Distinct(StringComparer.Ordinal)) TargetStructs.Add(target);
            if (HeaderFiles.Count > 0) Initialization = LoadBaselineAsync();
        }
        catch (Exception ex) { SettingsError = "설정 복원 실패: " + ex.Message; }
    }

    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanEditInputs));
        AnalyzeCommand.NotifyCanExecuteChanged();
        RefreshHeadersCommand.NotifyCanExecuteChanged();
        AddHeaderFilesCommand.NotifyCanExecuteChanged();
    }

    // ─── Use SCTC ───

    public bool SetUseSctc(bool enabled)
    {
        if (enabled == UseSctc) return true;
        if (IsBusy) return false;
        var hasWork = HeaderFiles.Count > 0 || TargetStructs.Count > 0 || Changes.Count > 0 || Result != null;
        if ((!enabled || hasWork) && !_confirm(enabled
                ? "Change Impact의 헤더, 분석 대상 구조체, 변경점, 결과를 초기화하고 SCTC 기본 설정으로 교체합니다. 계속하시겠습니까?"
                : "Change Impact의 헤더, 분석 대상 구조체, 변경점, 결과를 모두 초기화합니다. 계속하시겠습니까?"))
            return false;

        _changingSettings = true;
        try
        {
            Reset();
            UseSctc = enabled;
            if (enabled)
            {
                ShowSctcNotice();
                var preset = SctcPreset.Load();
                foreach (var group in preset.HeaderGroups)
                    foreach (var file in group.Files) HeaderFiles.Add(new(Path.Combine(group.Directory, file)));
                foreach (var tab in preset.Tabs)
                    if (!TargetStructs.Contains(tab.StructName)) TargetStructs.Add(tab.StructName);
            }
        }
        finally { _changingSettings = false; }
        SaveSettings();
        Initialization = enabled ? LoadBaselineAsync() : Task.CompletedTask;
        return true;
    }

    private void Reset()
    {
        ++_version;
        IsBusy = false;
        HeaderFiles.Clear();
        TargetStructs.Clear();
        Changes.Clear();
        ClearBaseline();
        ClearResult();
        DeclarationText = DeclarationMessage = NewTargetName = string.Empty;
        Status = "헤더 파일을 추가하거나 Use SCTC를 켜세요.";
    }

    // ─── 헤더 파일 ───

    [RelayCommand(CanExecute = nameof(CanEditInputs))]
    private void AddHeaderFiles()
    {
        var dlg = new OpenFileDialog { Filter = "C/C++ Headers|*.h;*.hpp|All Files|*.*", Multiselect = true };
        if (dlg.ShowDialog() == true) AddHeaderFiles(dlg.FileNames);
    }

    public void AddHeaderFiles(IEnumerable<string> paths)
    {
        if (IsBusy) return;
        var added = false;
        foreach (var path in paths)
            if (!HeaderFiles.Any(f => string.Equals(f.Path, path, StringComparison.OrdinalIgnoreCase))) { HeaderFiles.Add(new(path)); added = true; }
        if (!added) return;
        SaveSettings();
        Initialization = LoadBaselineAsync();
    }

    [RelayCommand]
    private void RemoveHeaderFile(HeaderFileEntry file) => RemoveHeaderFiles(new[] { file });

    public void RemoveHeaderFiles(IEnumerable<HeaderFileEntry> files)
    {
        if (IsBusy) return;
        var selected = files.Where(HeaderFiles.Contains).Distinct().ToArray();
        if (selected.Length == 0) return;
        foreach (var file in selected) HeaderFiles.Remove(file);
        SaveSettings();
        Initialization = LoadBaselineAsync();
    }

    [RelayCommand]
    private void ClearHeaderFiles()
    {
        if (IsBusy || HeaderFiles.Count == 0) return;
        HeaderFiles.Clear();
        SaveSettings();
        Initialization = LoadBaselineAsync();
    }

    [RelayCommand(CanExecute = nameof(CanEditInputs))]
    private Task RefreshHeaders() => Initialization = LoadBaselineAsync();

    // ─── 분석 대상 구조체 ───

    [RelayCommand]
    private void AddTarget()
    {
        var name = NewTargetName.Trim();
        if (name.Length == 0) return;
        if (!TargetStructs.Contains(name)) TargetStructs.Add(name);
        NewTargetName = string.Empty;
        SaveSettings();
        UpdateReadyStatus();
    }

    [RelayCommand]
    private void RemoveTarget(string name)
    {
        if (!TargetStructs.Remove(name)) return;
        SaveSettings();
        UpdateReadyStatus();
    }

    // ─── 원본 파싱 (심볼 목록) ───

    private async Task LoadBaselineAsync()
    {
        var version = ++_version;
        foreach (var file in HeaderFiles) file.Check();
        var paths = HeaderFiles.Where(f => f.IsAvailable).Select(f => f.Path).ToArray();
        ClearBaseline();
        if (paths.Length == 0)
        {
            Status = HeaderFiles.Count == 0 ? "헤더 파일을 추가하거나 Use SCTC를 켜세요." : "읽을 수 있는 헤더가 없습니다. 빨간색 항목을 확인하세요.";
            return;
        }

        IsBusy = true;
        Status = "헤더 분석 중...";
        try
        {
            var (sources, parse, catalog) = await Task.Run(() =>
            {
                var s = ReadSources(paths);
                var p = _analyzer.ParseBaseline(s);
                return (s, p, HeaderSymbolCatalog.Build(s, p.Database));
            });
            if (_disposed || version != _version) return;
            SetBaseline(sources, parse, catalog);
            IsBusy = false;
            UpdateReadyStatus();
        }
        catch (Exception ex)
        {
            if (!_disposed && version == _version) Status = "헤더 분석 실패: " + ex.Message;
        }
        finally { if (!_disposed && version == _version) IsBusy = false; }
    }

    private void SetBaseline(IReadOnlyList<HeaderSource> sources, ParseResult parse, List<CatalogSymbol> catalog)
    {
        _baselineSources = sources;
        _baseline = parse;
        _catalog = catalog;
        ApplySymbolFilter();
        ScheduleReferenceCheck();
    }

    private void ClearBaseline()
    {
        _baselineSources = Array.Empty<HeaderSource>();
        _baseline = null;
        _catalog = new();
        ApplySymbolFilter();
        ScheduleReferenceCheck();
    }

    private void UpdateReadyStatus()
    {
        if (_baseline == null || IsBusy) return;
        var db = _baseline.Database;
        var missing = TargetStructs.Where(t => db.ResolveType(t) == null).ToList();
        var counts = $"enum {_catalog.Count(s => s.Kind == HeaderSymbolKind.Enum)}개 · #define {_catalog.Count(s => s.Kind == HeaderSymbolKind.Define)}개 · const {_catalog.Count(s => s.Kind == HeaderSymbolKind.Const)}개";
        var targets = TargetStructs.Count == 0 ? "분석 대상 구조체를 추가하세요."
            : missing.Count == 0 ? $"분석 대상 구조체 {TargetStructs.Count}개 확인"
            : $"분석 대상 중 찾지 못한 구조체: {string.Join(", ", missing)}";
        var unavailable = HeaderFiles.Count(f => !f.IsAvailable);
        Status = $"헤더 분석 완료 — {counts} · {targets}" + (unavailable > 0 ? $" · 읽지 못한 헤더 {unavailable}개" : string.Empty);
    }

    internal static List<HeaderSource> ReadSources(IEnumerable<string> paths)
    {
        var sources = new List<HeaderSource>();
        foreach (var path in paths)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            sources.Add(new HeaderSource(path, reader.ReadToEnd()));
        }
        return sources;
    }

    private void SaveSettings()
    {
        if (_changingSettings || _disposed) return;
        try
        {
            _settings.Save(new(UseSctc, HeaderFiles.Select(f => f.Path).ToList(), TargetStructs.ToList()));
            SettingsError = string.Empty;
        }
        catch (Exception ex) { SettingsError = "설정 저장 실패: " + ex.Message; }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ++_version;
    }
}
