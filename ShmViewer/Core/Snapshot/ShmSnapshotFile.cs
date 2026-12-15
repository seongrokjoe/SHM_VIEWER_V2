using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ShmViewer.Core.Model;
using ShmViewer.Core.Shm;

namespace ShmViewer.Core.Snapshot;

/// <summary>스냅샷을 만들 SHM 탭 하나의 구조 정보.</summary>
public sealed record ShmSnapshotRequest(string ShmName, string StructName, string RefreshMode,
    TypeDatabase Database, TypeInfo RootType, IReadOnlyList<string> SourceFiles);

/// <summary>스냅샷 파일에서 읽어 낸 내용.</summary>
public sealed record ShmSnapshot(ShmSnapshotMeta Meta, ShmSchemaSnapshot Schema, byte[] Data);

public sealed record ShmSnapshotResult(string ShmName, string? FilePath, string? Error)
{
    public bool Succeeded => FilePath != null;
}

public sealed class ShmSnapshotMeta
{
    public string FileKind { get; set; } = string.Empty;
    public int FormatVersion { get; set; }
    public string ShmName { get; set; } = string.Empty;
    public string StructName { get; set; } = string.Empty;
    public DateTimeOffset CapturedAt { get; set; }
    public int DataLength { get; set; }
    public string DataSha256 { get; set; } = string.Empty;
    public int NodeCount { get; set; }
    public List<string> SourceFiles { get; set; } = new();
    public string Generator { get; set; } = string.Empty;
}

/// <summary>
/// SHM 스냅샷 파일(.html). 브라우저로 열면 트리 뷰어가 되고, SHM_VIEWER에서 다시 불러올 수 있다.
/// 한 파일 안에 다음 script 블록을 담는다.
///   shm-snapshot-tree   : 뷰어용 트리 (SnapshotTreeWriter 형식)
///   shm-snapshot-meta   : SHM 이름, 저장 시각, 원본 크기·SHA-256 등
///   shm-snapshot-schema : SHM 구조 파일(ShmSchemaFile)과 같은 JSON
///   shm-snapshot-data   : SHM 원본 바이트 (Base64)
/// JSON은 System.Text.Json 기본 인코더로 '&lt;' 등을 이스케이프하므로 script 블록 밖으로 벗어나지 않는다.
/// </summary>
public static class ShmSnapshotFile
{
    public const string Kind = "ShmViewer.Snapshot";
    public const int Version = 1;
    public const string FolderName = "Snapshots";
    public const string Extension = ".html";

    private const string TreeId = "shm-snapshot-tree";
    private const string MetaId = "shm-snapshot-meta";
    private const string SchemaId = "shm-snapshot-schema";
    private const string DataId = "shm-snapshot-data";
    private const string ScriptEnd = "</script>";

    private static readonly JsonSerializerOptions MetaOptions = new() { WriteIndented = true };

    /// <summary>exe 실행 경로 아래 Snapshots 폴더.</summary>
    public static string DefaultDirectory()
    {
        var exeDirectory = Path.GetDirectoryName(Environment.ProcessPath);
        return Path.Combine(string.IsNullOrEmpty(exeDirectory) ? AppContext.BaseDirectory : exeDirectory, FolderName);
    }

    public static void Write(Stream output, ShmSnapshotRequest request, byte[] data, DateTimeOffset capturedAt)
    {
        if (data.Length != request.RootType.TotalSize)
            throw new InvalidDataException($"읽은 데이터 크기({data.Length})가 구조체 크기({request.RootType.TotalSize})와 다릅니다.");

        var schema = ShmSchemaFile.Serialize(request.ShmName, request.StructName, request.RefreshMode, request.RootType);
        void Text(string text) => output.Write(Encoding.UTF8.GetBytes(text));

        var title = $"SHM Snapshot · {request.ShmName} · {capturedAt:yyyy-MM-dd HH:mm:ss}";
        Text(ShmSnapshotHtml.Head.Replace(ShmSnapshotHtml.TitlePlaceholder, WebUtility.HtmlEncode(title)));

        Text(OpenTag(TreeId, "application/json"));
        int nodeCount;
        using (var writer = new Utf8JsonWriter(output))
            nodeCount = SnapshotTreeWriter.Write(writer, request.Database, request.RootType, data);
        Text(ScriptEnd + "\n");

        var meta = new ShmSnapshotMeta
        {
            FileKind = Kind, FormatVersion = Version, ShmName = request.ShmName, StructName = request.StructName,
            CapturedAt = capturedAt, DataLength = data.Length, DataSha256 = Hash(data), NodeCount = nodeCount,
            SourceFiles = request.SourceFiles.ToList(),
            Generator = "SHM_VIEWER " + typeof(ShmSnapshotFile).Assembly.GetName().Version
        };
        Text(OpenTag(MetaId, "application/json"));
        output.Write(JsonSerializer.SerializeToUtf8Bytes(meta, MetaOptions));
        Text(ScriptEnd + "\n");

        Text(OpenTag(SchemaId, "application/json"));
        output.Write(schema);
        Text(ScriptEnd + "\n");

        Text(OpenTag(DataId, "application/octet-stream"));
        Text("\n" + Convert.ToBase64String(data, Base64FormattingOptions.InsertLineBreaks) + "\n");
        Text(ScriptEnd + "\n");

        Text(ShmSnapshotHtml.Tail);
    }

    public static ShmSnapshot Load(string path) => Read(File.ReadAllText(path, Encoding.UTF8));

    public static ShmSnapshot Read(string html)
    {
        ShmSnapshotMeta meta;
        try
        {
            meta = JsonSerializer.Deserialize<ShmSnapshotMeta>(Extract(html, MetaId), MetaOptions)
                   ?? throw new InvalidDataException("스냅샷 정보가 비어 있습니다.");
        }
        catch (JsonException ex) { throw new InvalidDataException("스냅샷 정보가 올바르지 않습니다: " + ex.Message, ex); }

        if (meta.FileKind != Kind) throw new InvalidDataException("SHM_VIEWER 스냅샷 파일이 아닙니다.");
        if (meta.FormatVersion != Version) throw new InvalidDataException($"지원하지 않는 스냅샷 버전입니다: {meta.FormatVersion}");

        var schema = ShmSchemaFile.Read(Encoding.UTF8.GetBytes(Extract(html, SchemaId)));

        byte[] data;
        try { data = Convert.FromBase64String(Extract(html, DataId)); }
        catch (FormatException ex) { throw new InvalidDataException("스냅샷의 원본 바이트가 손상되었습니다.", ex); }

        if (data.Length != meta.DataLength || data.Length != schema.RootType.TotalSize)
            throw new InvalidDataException($"스냅샷 원본 크기({data.Length:N0} bytes)가 구조체 크기({schema.RootType.TotalSize:N0} bytes)와 맞지 않습니다.");
        if (!string.Equals(Hash(data), meta.DataSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("스냅샷 원본 바이트의 SHA-256이 일치하지 않습니다. 파일이 수정되었거나 손상되었습니다.");
        if (meta.ShmName != schema.ShmName || meta.StructName != schema.StructName)
            throw new InvalidDataException("스냅샷 정보와 구조 정보의 SHM 이름 또는 Struct가 다릅니다.");

        return new(meta, schema, data);
    }

    internal static string Hash(byte[] data) => Convert.ToHexString(SHA256.HashData(data));

    private static string OpenTag(string id, string type) => $"<script type=\"{type}\" id=\"{id}\">";

    private static string Extract(string html, string id)
    {
        var marker = $" id=\"{id}\">";
        var index = html.IndexOf(marker, StringComparison.Ordinal);
        var tag = index < 0 ? -1 : html.LastIndexOf("<script", index, StringComparison.OrdinalIgnoreCase);
        // 표식이 <script ...> 여는 태그 안에 있어야 한다.
        if (tag < 0 || html.IndexOf('>', tag) < index)
            throw new InvalidDataException($"SHM_VIEWER 스냅샷 파일이 아닙니다. ({id} 블록 없음)");
        var start = index + marker.Length;
        var end = html.IndexOf(ScriptEnd, start, StringComparison.OrdinalIgnoreCase);
        if (end < 0) throw new InvalidDataException($"스냅샷 파일이 잘렸습니다. ({id} 블록 끝 없음)");
        return html[start..end];
    }
}

/// <summary>Run 중인 SHM들을 같은 시점 기준으로 읽어 각각 스냅샷 파일로 저장한다.</summary>
public static class ShmSnapshotService
{
    public static IReadOnlyList<ShmSnapshotResult> Capture(IReadOnlyList<ShmSnapshotRequest> requests, string directory,
        DateTimeOffset capturedAt, Func<string, int, byte[]>? read = null)
    {
        read ??= (name, size) => new ShmReader().ReadSnapshot(name, size);

        // 1) 저장 시점 차이를 줄이기 위해 모든 SHM을 먼저 읽는다.
        var captured = new (byte[]? Data, string? Error)[requests.Count];
        for (var i = 0; i < requests.Count; i++)
        {
            try { captured[i] = ((byte[])read(requests[i].ShmName, requests[i].RootType.TotalSize).Clone(), null); }
            catch (Exception ex) { captured[i] = (null, ex.Message); }
        }

        string? directoryError = null;
        if (captured.Any(c => c.Data != null))
        {
            try { Directory.CreateDirectory(directory); }
            catch (Exception ex) { directoryError = $"{FolderNameOf(directory)} 폴더를 만들 수 없습니다: {ex.Message}"; }
        }

        // 2) SHM별로 파일을 하나씩 쓴다.
        var stamp = capturedAt.ToString("yyyyMMdd_HHmmss");
        var results = new List<ShmSnapshotResult>(requests.Count);
        for (var i = 0; i < requests.Count; i++)
        {
            var request = requests[i];
            var (data, error) = captured[i];
            if (data == null || directoryError != null)
            {
                results.Add(new(request.ShmName, null, error ?? directoryError));
                continue;
            }

            string? temp = null;
            try
            {
                var path = UniquePath(directory, $"Snapshot_{stamp}_{SafeFileName.From(request.ShmName)}");
                temp = path + ".tmp";
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16))
                    ShmSnapshotFile.Write(stream, request, data, capturedAt);
                File.Move(temp, path);
                temp = null;
                results.Add(new(request.ShmName, path, null));
            }
            catch (Exception ex) { results.Add(new(request.ShmName, null, ex.Message)); }
            finally
            {
                if (temp != null)
                {
                    try { File.Delete(temp); } catch { /* 임시 파일 정리 실패는 무시 */ }
                }
            }
        }
        return results;
    }

    private static string FolderNameOf(string directory) => Path.GetFileName(directory.TrimEnd('\\', '/')) is { Length: > 0 } name ? name : directory;

    private static string UniquePath(string directory, string baseName)
    {
        var path = Path.Combine(directory, baseName + ShmSnapshotFile.Extension);
        for (var n = 2; File.Exists(path) || File.Exists(path + ".tmp"); n++)
            path = Path.Combine(directory, $"{baseName}_{n}{ShmSnapshotFile.Extension}");
        return path;
    }
}
