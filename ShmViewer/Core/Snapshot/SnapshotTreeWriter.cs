using System.Text.Json;
using ShmViewer.Core.Mapper;
using ShmViewer.Core.Model;

namespace ShmViewer.Core.Snapshot;

/// <summary>
/// 구조체 전체를 (화면처럼 펼친 상태와 관계없이) 끝까지 훑어 HTML 뷰어용 트리 JSON을 쓴다.
/// 노드 배치와 값 문자열은 RealTime Viewer 트리(DataMapper)와 같은 규칙을 따른다.
///
/// 형식: {"v":1,"r":node,"s":[문자열...]}
///   node = [nameIdx, typeIdx, offset, size, valueIdx, flags(, [child...])]
///   *Idx는 "s" 문자열 표의 인덱스, flags bit0 = spare/reserved/dummy
/// </summary>
internal sealed class SnapshotTreeWriter
{
    private const int SpareFlag = 1;

    private readonly Utf8JsonWriter _writer;
    private readonly DataMapper _mapper;
    private readonly byte[] _data;
    private readonly Dictionary<string, int> _stringIndex = new(StringComparer.Ordinal);
    private readonly List<string> _strings = new();
    private int _nodeCount;

    private SnapshotTreeWriter(Utf8JsonWriter writer, TypeDatabase database, byte[] data)
    {
        _writer = writer;
        _mapper = new DataMapper(database);
        _data = data;
    }

    /// <returns>기록한 노드 수</returns>
    public static int Write(Utf8JsonWriter writer, TypeDatabase database, TypeInfo root, byte[] data)
    {
        var tree = new SnapshotTreeWriter(writer, database, data);
        writer.WriteStartObject();
        writer.WriteNumber("v", 1);
        writer.WritePropertyName("r");
        tree.BeginNode(root.Name, root.Name, 0, root.TotalSize, string.Empty, false);
        tree.BeginChildren();
        tree.WriteMembers(root, 0);
        tree.EndChildren();
        tree.EndNode();
        writer.WriteStartArray("s");
        foreach (var value in tree._strings) writer.WriteStringValue(value);
        writer.WriteEndArray();
        writer.WriteEndObject();
        writer.Flush();
        return tree._nodeCount;
    }

    private void WriteMembers(TypeInfo type, int baseOffset)
    {
        foreach (var member in type.Members)
        {
            if (member.IsPaddingOnly) continue;
            WriteMember(member, baseOffset);
        }
    }

    private void WriteMember(MemberInfo member, int baseOffset)
    {
        if (member.ArrayDims.Length > 1) WriteMultiDimArray(member, baseOffset, 0, 0, member.EffectiveName);
        else if (member.ArrayCount > 1) WriteArray(member, baseOffset);
        else WriteNode(member, baseOffset);
    }

    // DataMapper.BuildMultiDimArrayNode 와 같은 배치
    private void WriteMultiDimArray(MemberInfo member, int baseOffset, int dimIdx, int flatBase, string name)
    {
        var elemSize = member.ResolvedType?.TotalSize ?? TypeDatabase.GetPrimitiveSize(member.Primitive);
        if (elemSize == 0) elemSize = member.ArrayCount > 0 ? member.Size / member.ArrayCount : 1;

        var dimSuffix = string.Concat(member.ArrayDims.Select(d => $"[{d}]"));
        var size = member.ArrayDims.Skip(dimIdx).Aggregate(1, (a, b) => a * b) * elemSize;
        BeginNode(name, member.TypeName + dimSuffix, baseOffset + member.Offset + flatBase * elemSize, size, string.Empty, member.IsSpare);
        BeginChildren();

        var dimSize = member.ArrayDims[dimIdx];
        var stride = member.ArrayDims.Skip(dimIdx + 1).Aggregate(1, (a, b) => a * b);
        var isLastDim = dimIdx == member.ArrayDims.Length - 1;
        for (var i = 0; i < dimSize; i++)
        {
            var childFlatBase = flatBase + i * stride;
            if (isLastDim)
                WriteNode(DataMapper.CreateElementMember(member, i, member.Offset + childFlatBase * elemSize, elemSize), baseOffset);
            else
                WriteMultiDimArray(member, baseOffset, dimIdx + 1, childFlatBase, $"[{i}]");
        }

        EndChildren();
        EndNode();
    }

    // DataMapper.BuildArrayNode 와 같은 배치 (대형 배열도 모두 기록)
    private void WriteArray(MemberInfo member, int baseOffset)
    {
        var elemSize = member.ResolvedType != null
            ? member.ResolvedType.TotalSize
            : (member.ArrayCount > 0 && member.Size > 0 ? member.Size / member.ArrayCount : 0);
        var name = member.EffectiveName;
        var typeName = $"{member.TypeName}[{member.ArrayCount}]";
        var offset = baseOffset + member.Offset;

        if (member.Primitive is PrimitiveKind.Char or PrimitiveKind.UChar)
        {
            BeginNode(name, typeName, offset, member.Size, _mapper.ReadValue(_data, member, offset), member.IsSpare);
            EndNode();
            return;
        }

        BeginNode(name, typeName, offset, member.Size, string.Empty, member.IsSpare);
        BeginChildren();
        for (var i = 0; i < member.ArrayCount; i++)
            WriteNode(DataMapper.CreateElementMember(member, i, member.Offset + i * elemSize, elemSize), baseOffset);
        EndChildren();
        EndNode();
    }

    // DataMapper.BuildNode 와 같은 배치
    private void WriteNode(MemberInfo member, int baseOffset)
    {
        var offset = baseOffset + member.Offset;
        var typeName = DataMapper.FormatTypeName(member);

        if (member.ResolvedType != null && !member.IsPointer)
        {
            var size = member.Size == 0 ? member.ResolvedType.TotalSize * member.ArrayCount : member.Size;
            BeginNode(member.EffectiveName, typeName, offset, size, string.Empty, member.IsSpare);
            BeginChildren();
            WriteMembers(member.ResolvedType, offset);
            EndChildren();
            EndNode();
            return;
        }

        var value = member.Primitive == PrimitiveKind.None && member.ResolvedType == null
            ? $"(미발견: {member.TypeName})"
            : _mapper.ReadValue(_data, member, offset);
        BeginNode(member.EffectiveName, typeName, offset, member.Size, value, member.IsSpare);
        EndNode();
    }

    private void BeginNode(string name, string typeName, int offset, int size, string value, bool isSpare)
    {
        _nodeCount++;
        _writer.WriteStartArray();
        _writer.WriteNumberValue(Intern(name));
        _writer.WriteNumberValue(Intern(typeName));
        _writer.WriteNumberValue(offset);
        _writer.WriteNumberValue(size);
        _writer.WriteNumberValue(Intern(value));
        _writer.WriteNumberValue(isSpare ? SpareFlag : 0);
    }

    private void BeginChildren() => _writer.WriteStartArray();
    private void EndChildren() => _writer.WriteEndArray();
    private void EndNode() => _writer.WriteEndArray();

    private int Intern(string value)
    {
        if (_stringIndex.TryGetValue(value, out var index)) return index;
        index = _strings.Count;
        _strings.Add(value);
        _stringIndex.Add(value, index);
        return index;
    }
}
