using System.Text.RegularExpressions;

namespace ShmViewer.Core.Impact;

public enum HeaderSymbolKind { Define, Const, Enum, Record, Typedef }

/// <summary>enum 안의 멤버 하나. 위치는 모두 원문 기준 문자 인덱스다.</summary>
public sealed class EnumeratorDeclaration
{
    public string Name { get; init; } = string.Empty;
    public int NameStart { get; init; }
    public int NameEnd { get; init; }
    /// <summary>명시 값이 없으면 null</summary>
    public string? ValueExpression { get; init; }
    public int ValueStart { get; init; }
    /// <summary>멤버 텍스트의 끝 (값이 있으면 값의 끝, 없으면 이름의 끝)</summary>
    public int End { get; init; }
    /// <summary>뒤따르는 쉼표 다음 위치. 쉼표가 없으면 End와 같다.</summary>
    public int RemovalEnd { get; init; }
    public int Line { get; init; }
}

/// <summary>헤더 원문에서 찾은 선언 하나</summary>
public sealed class HeaderDeclaration
{
    public HeaderSymbolKind Kind { get; init; }
    /// <summary>Define/Const/Typedef는 이름 하나, Enum/Record는 태그와 typedef 별칭</summary>
    public IReadOnlyList<string> Names { get; init; } = Array.Empty<string>();
    /// <summary>typedef 별칭이 있으면 첫 별칭, 없으면 태그</summary>
    public string PrimaryName { get; init; } = string.Empty;
    /// <summary>"struct", "union", "enum" (Record/Enum일 때)</summary>
    public string Keyword { get; init; } = string.Empty;
    public int Start { get; init; }
    public int End { get; init; }
    public int Line { get; init; }
    /// <summary>Define/Const의 값 식 위치</summary>
    public int ValueStart { get; init; }
    public int ValueEnd { get; init; }
    public string ValueExpression { get; init; } = string.Empty;
    /// <summary>Enum/Record의 '{' 다음 위치</summary>
    public int BodyStart { get; init; }
    public IReadOnlyList<EnumeratorDeclaration> Enumerators { get; init; } = Array.Empty<EnumeratorDeclaration>();
    public string Text { get; init; } = string.Empty;

    public bool HasName(string name) => Names.Contains(name, StringComparer.Ordinal);

    /// <summary>이름 없는 enum은 첫 멤버 이름으로 구분한다.</summary>
    public string Key => PrimaryName.Length > 0 ? PrimaryName
        : Kind == HeaderSymbolKind.Enum && Enumerators.Count > 0 ? $"(이름 없는 enum: {Enumerators[0].Name})"
        : string.Empty;
}

/// <summary>
/// 헤더 원문을 직접 읽어 선언 위치를 찾는다. clang은 합쳐진 헤더 기준 위치만 알려주므로
/// 원래 파일의 어느 부분을 바꿔야 하는지는 여기서 계산한다. 주석은 같은 길이의 공백으로 바꿔 위치를 보존한다.
/// </summary>
public static class HeaderSourceScanner
{
    private static readonly Regex DefinePattern = new(@"^[ \t]*#[ \t]*define[ \t]+(?<name>[A-Za-z_]\w*)(?![\w(])", RegexOptions.Compiled);
    private static readonly Regex RecordHeadPattern = new(
        @"^(?<typedef>typedef\s+)?(?<kw>struct|union|enum)(?:\s+(?:class|struct))?(?:\s+(?<tag>[A-Za-z_]\w*))?\s*(?::\s*[\w\s:]+)?$",
        RegexOptions.Compiled);
    private static readonly Regex ConstKeyword = new(@"\b(?:const|constexpr)\b", RegexOptions.Compiled);
    private static readonly Regex Identifier = new(@"[A-Za-z_]\w*", RegexOptions.Compiled);

    public static List<HeaderDeclaration> Scan(string text)
    {
        var stripped = StripComments(text);
        var code = BlankPreprocessorLines(stripped, out var preprocessorLines);
        var lineStarts = LineStarts(text);
        var declarations = new List<HeaderDeclaration>();

        ScanDefines(text, stripped, preprocessorLines, lineStarts, declarations);
        var bodies = ScanBlocks(text, code, lineStarts, declarations);
        ScanStatements(text, code, lineStarts, bodies, declarations);

        declarations.Sort((a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : a.ValueStart.CompareTo(b.ValueStart));
        return declarations;
    }

    /// <summary>주석을 같은 길이의 공백으로 바꾼다. 줄바꿈과 문자열 리터럴은 그대로 둔다.</summary>
    public static string StripComments(string text)
    {
        var chars = text.ToCharArray();
        var i = 0;
        while (i < chars.Length)
        {
            var c = chars[i];
            var next = i + 1 < chars.Length ? chars[i + 1] : '\0';
            if (c == '/' && next == '/')
            {
                while (i < chars.Length && chars[i] != '\n' && chars[i] != '\r') chars[i++] = ' ';
            }
            else if (c == '/' && next == '*')
            {
                chars[i++] = ' '; chars[i++] = ' ';
                while (i < chars.Length && !(chars[i] == '*' && i + 1 < chars.Length && chars[i + 1] == '/'))
                {
                    if (chars[i] is not ('\n' or '\r')) chars[i] = ' ';
                    i++;
                }
                if (i < chars.Length) { chars[i++] = ' '; if (i < chars.Length) chars[i++] = ' '; }
            }
            else if (c is '"' or '\'')
            {
                i++;
                while (i < chars.Length && chars[i] != c && chars[i] is not ('\n' or '\r'))
                    i += chars[i] == '\\' ? 2 : 1;
                i++;
            }
            else i++;
        }
        return new string(chars);
    }

    /// <summary>식별자가 단어 단위로 쓰인 위치 (주석 제외)</summary>
    public static IEnumerable<int> FindWord(string stripped, string word)
    {
        foreach (Match match in Regex.Matches(stripped, $@"(?<![\w]){Regex.Escape(word)}(?![\w])"))
            yield return match.Index;
    }

    public static int LineOf(string text, int index)
    {
        var line = 1;
        for (var i = 0; i < index && i < text.Length; i++) if (text[i] == '\n') line++;
        return line;
    }

    public static string LineTextAt(string text, int index)
    {
        var start = index <= 0 ? 0 : text.LastIndexOf('\n', Math.Min(index, text.Length) - 1) + 1;
        var end = text.IndexOf('\n', Math.Min(index, text.Length));
        if (end < 0) end = text.Length;
        return text[start..end].Trim();
    }

    // ─── #define ───

    private static void ScanDefines(string text, string stripped, List<(int Start, int End)> preprocessorLines,
        int[] lineStarts, List<HeaderDeclaration> declarations)
    {
        foreach (var (start, end) in preprocessorLines)
        {
            var line = stripped[start..end];
            var match = DefinePattern.Match(line);
            if (!match.Success) continue;

            var valueStart = start + match.Index + match.Length;
            var valueEnd = end;
            while (valueStart < valueEnd && IsSpaceOrContinuation(stripped, valueStart, valueEnd)) valueStart++;
            while (valueEnd > valueStart && IsSpaceOrContinuation(stripped, valueEnd - 1, valueEnd)) valueEnd--;
            var value = NormalizeExpression(stripped[valueStart..valueEnd]);

            declarations.Add(new HeaderDeclaration
            {
                Kind = HeaderSymbolKind.Define,
                Names = new[] { match.Groups["name"].Value },
                PrimaryName = match.Groups["name"].Value,
                Start = start,
                End = end,
                Line = LineNumber(lineStarts, start),
                ValueStart = valueStart,
                ValueEnd = valueEnd,
                ValueExpression = value,
                Text = text[start..end].TrimEnd()
            });
        }
    }

    private static bool IsSpaceOrContinuation(string s, int i, int end)
        => char.IsWhiteSpace(s[i]) || s[i] == '\\' && (i + 1 >= end || s[i + 1] is '\r' or '\n');

    private static string NormalizeExpression(string expression)
        => Regex.Replace(Regex.Replace(expression, @"\\[ \t]*\r?\n", " "), @"\s+", " ").Trim();

    // ─── struct / union / enum 블록 ───

    private static List<(int Start, int End)> ScanBlocks(string text, string code, int[] lineStarts, List<HeaderDeclaration> declarations)
    {
        var bodies = new List<(int Start, int End)>();
        for (var open = code.IndexOf('{'); open >= 0; open = code.IndexOf('{', open + 1))
        {
            var headStart = StatementStart(code, open);
            var head = code[headStart..open].Trim();
            var match = RecordHeadPattern.Match(head);
            if (!match.Success)
            {
                // 함수 본문이나 초기화 목록 안의 문장은 상수 선언으로 보지 않는다. namespace / extern "C"는 투명하게 둔다.
                if (!Regex.IsMatch(head, @"^(?:namespace\b.*|extern\s*""C(?:\+\+)?"")$") && MatchingBrace(code, open) is var opaqueEnd && opaqueEnd > open)
                    bodies.Add((open + 1, opaqueEnd));
                continue;
            }

            var close = MatchingBrace(code, open);
            if (close < 0) continue;
            var keyword = match.Groups["kw"].Value;
            var isTypedef = match.Groups["typedef"].Success;
            var names = new List<string>();
            if (match.Groups["tag"].Success) names.Add(match.Groups["tag"].Value);
            string? primary = null;

            // 닫는 중괄호 뒤의 별칭 목록:  } ALIAS, *PALIAS;
            var end = close + 1;
            var semicolon = IndexOfStatementEnd(code, close + 1);
            if (semicolon >= 0)
            {
                var declarators = code[(close + 1)..semicolon];
                if (isTypedef)
                    foreach (Match alias in Identifier.Matches(declarators))
                    {
                        if (!names.Contains(alias.Value)) names.Add(alias.Value);
                        var isPointer = declarators[..alias.Index].TrimEnd().EndsWith('*');
                        if (primary == null && !isPointer) primary = alias.Value;
                    }
                end = semicolon + 1;
            }

            var declarationStart = headStart + (code[headStart..open].Length - code[headStart..open].TrimStart().Length);
            bodies.Add((open + 1, close));
            declarations.Add(new HeaderDeclaration
            {
                Kind = keyword == "enum" ? HeaderSymbolKind.Enum : HeaderSymbolKind.Record,
                Keyword = keyword,
                Names = names,
                PrimaryName = primary ?? (match.Groups["tag"].Success ? match.Groups["tag"].Value : string.Empty),
                Start = declarationStart,
                End = end,
                BodyStart = open + 1,
                Line = LineNumber(lineStarts, declarationStart),
                Enumerators = keyword == "enum" ? ScanEnumerators(code, open + 1, close, lineStarts) : Array.Empty<EnumeratorDeclaration>(),
                Text = text[declarationStart..end]
            });
        }
        return bodies;
    }

    private static int IndexOfStatementEnd(string code, int from)
    {
        for (var i = from; i < code.Length; i++)
        {
            if (code[i] == ';') return i;
            if (code[i] is '{' or '}' or '#') return -1;
        }
        return -1;
    }

    private static IReadOnlyList<EnumeratorDeclaration> ScanEnumerators(string code, int bodyStart, int bodyEnd, int[] lineStarts)
    {
        var result = new List<EnumeratorDeclaration>();
        var partStart = bodyStart;
        var depth = 0;
        for (var i = bodyStart; i <= bodyEnd; i++)
        {
            var c = i < bodyEnd ? code[i] : ',';
            if (c is '(' or '[') depth++;
            else if (c is ')' or ']') depth--;
            if (c != ',' || depth > 0) continue;

            var hasComma = i < bodyEnd;
            AddEnumerator(code, partStart, i, hasComma ? i + 1 : i, lineStarts, result);
            partStart = i + 1;
        }
        return result;
    }

    private static void AddEnumerator(string code, int start, int end, int removalEnd, int[] lineStarts, List<EnumeratorDeclaration> result)
    {
        while (start < end && char.IsWhiteSpace(code[start])) start++;
        var trimmedEnd = end;
        while (trimmedEnd > start && char.IsWhiteSpace(code[trimmedEnd - 1])) trimmedEnd--;
        if (start >= trimmedEnd) return;

        var nameMatch = Identifier.Match(code, start, trimmedEnd - start);
        if (!nameMatch.Success || nameMatch.Index != start) return;

        var nameEnd = start + nameMatch.Length;
        var equals = code.IndexOf('=', nameEnd, trimmedEnd - nameEnd);
        string? value = null;
        var valueStart = nameEnd;
        if (equals >= 0)
        {
            valueStart = equals + 1;
            while (valueStart < trimmedEnd && char.IsWhiteSpace(code[valueStart])) valueStart++;
            value = NormalizeExpression(code[valueStart..trimmedEnd]);
        }

        result.Add(new EnumeratorDeclaration
        {
            Name = nameMatch.Value,
            NameStart = start,
            NameEnd = nameEnd,
            ValueExpression = value,
            ValueStart = valueStart,
            End = trimmedEnd,
            RemovalEnd = removalEnd,
            Line = LineNumber(lineStarts, start)
        });
    }

    // ─── const / typedef 문장 ───

    private static void ScanStatements(string text, string code, int[] lineStarts, List<(int Start, int End)> bodies,
        List<HeaderDeclaration> declarations)
    {
        // 본문 범위 안인지 위치마다 바로 알 수 있게 누적 합으로 표시한다. (헤더가 커도 선형 시간)
        var nesting = new int[code.Length + 1];
        foreach (var (bodyStart, bodyEnd) in bodies) { nesting[bodyStart]++; nesting[bodyEnd]--; }
        for (var i = 1; i < nesting.Length; i++) nesting[i] += nesting[i - 1];

        var statementStart = 0;
        var depth = 0;
        for (var i = 0; i < code.Length; i++)
        {
            var c = code[i];
            if (c is '{' or '}')
            {
                statementStart = i + 1;
                continue;
            }
            if (c is '(' or '[') depth++;
            else if (c is ')' or ']') depth = Math.Max(0, depth - 1);
            if (c != ';' || depth > 0) continue;

            var start = statementStart;
            statementStart = i + 1;
            if (nesting[start] > 0) continue; // struct 멤버 선언, 함수 본문 등은 제외

            while (start < i && char.IsWhiteSpace(code[start])) start++;
            var statement = code[start..i];
            if (statement.StartsWith("typedef", StringComparison.Ordinal) && Regex.IsMatch(statement, @"^typedef\b"))
                AddTypedef(text, statement, start, i + 1, lineStarts, declarations);
            else if (ConstKeyword.IsMatch(statement))
                AddConstants(text, code, statement, start, i + 1, lineStarts, declarations);
        }
    }

    private static void AddTypedef(string text, string statement, int start, int end, int[] lineStarts, List<HeaderDeclaration> declarations)
    {
        var function = Regex.Match(statement, @"\(\s*\*\s*(?<name>[A-Za-z_]\w*)\s*\)");
        string? name = null;
        if (function.Success) name = function.Groups["name"].Value;
        else
        {
            var withoutDims = Regex.Replace(statement, @"(\s*\[[^\]]*\])+\s*$", string.Empty);
            var last = Regex.Match(withoutDims, @"([A-Za-z_]\w*)\s*$");
            if (last.Success) name = last.Groups[1].Value;
        }
        if (string.IsNullOrEmpty(name) || name == "typedef") return;

        declarations.Add(new HeaderDeclaration
        {
            Kind = HeaderSymbolKind.Typedef,
            Names = new[] { name },
            PrimaryName = name,
            Start = start,
            End = end,
            Line = LineNumber(lineStarts, start),
            Text = text[start..end]
        });
    }

    private static void AddConstants(string text, string code, string statement, int start, int end, int[] lineStarts,
        List<HeaderDeclaration> declarations)
    {
        // 함수 선언/정의는 제외: 첫 '=' 앞에 '('가 있으면 상수 선언으로 보지 않는다.
        var firstEquals = statement.IndexOf('=');
        if (firstEquals < 0 || statement.IndexOf('(') is var paren && paren >= 0 && paren < firstEquals) return;
        if (Regex.IsMatch(statement, @"^\s*(?:typedef|using|enum|struct|union|class|template)\b")) return;

        // const int A = 1, B = 2;  →  선언자를 쉼표로 나눈다.
        var depth = 0;
        var partStart = 0;
        var parts = new List<(int Start, int End)>();
        for (var i = 0; i <= statement.Length; i++)
        {
            var c = i < statement.Length ? statement[i] : ',';
            if (c is '(' or '[' or '{') depth++;
            else if (c is ')' or ']' or '}') depth--;
            if (c != ',' || depth > 0) continue;
            parts.Add((partStart, i));
            partStart = i + 1;
        }

        foreach (var (partStart2, partEnd) in parts)
        {
            var part = statement[partStart2..partEnd];
            var equals = part.IndexOf('=');
            if (equals < 0) continue;
            var nameMatch = Regex.Match(part[..equals], @"([A-Za-z_]\w*)\s*$");
            if (!nameMatch.Success) continue;

            var valueStart = start + partStart2 + equals + 1;
            var valueEnd = start + partEnd;
            while (valueStart < valueEnd && char.IsWhiteSpace(code[valueStart])) valueStart++;
            while (valueEnd > valueStart && char.IsWhiteSpace(code[valueEnd - 1])) valueEnd--;

            declarations.Add(new HeaderDeclaration
            {
                Kind = HeaderSymbolKind.Const,
                Names = new[] { nameMatch.Groups[1].Value },
                PrimaryName = nameMatch.Groups[1].Value,
                Start = start,
                End = end,
                Line = LineNumber(lineStarts, start + partStart2),
                ValueStart = valueStart,
                ValueEnd = valueEnd,
                ValueExpression = NormalizeExpression(code[valueStart..valueEnd]),
                Text = text[start..end]
            });
        }
    }

    // ─── 공통 ───

    /// <summary>전처리 지시문 줄(연결 줄 포함)을 공백으로 지운 사본과 그 줄들의 범위를 돌려준다.</summary>
    private static string BlankPreprocessorLines(string stripped, out List<(int Start, int End)> lines)
    {
        lines = new List<(int Start, int End)>();
        var chars = stripped.ToCharArray();
        var lineStart = 0;
        while (lineStart < chars.Length)
        {
            var first = lineStart;
            while (first < chars.Length && chars[first] is ' ' or '\t') first++;
            var lineEnd = EndOfLine(stripped, lineStart);
            if (first < chars.Length && chars[first] == '#')
            {
                // 줄 끝이 '\'이면 다음 줄까지 이어진다.
                while (lineEnd < chars.Length && TrimmedEndsWithBackslash(stripped, lineStart, lineEnd))
                    lineEnd = EndOfLine(stripped, NextLineStart(stripped, lineEnd));
                lines.Add((first, lineEnd));
                for (var i = first; i < lineEnd; i++) if (chars[i] is not ('\n' or '\r')) chars[i] = ' ';
            }
            lineStart = NextLineStart(stripped, lineEnd);
        }
        return new string(chars);
    }

    private static bool TrimmedEndsWithBackslash(string s, int start, int end)
    {
        var i = end - 1;
        while (i >= start && s[i] is ' ' or '\t') i--;
        return i >= start && s[i] == '\\';
    }

    private static int EndOfLine(string s, int from)
    {
        var i = from;
        while (i < s.Length && s[i] is not ('\n' or '\r')) i++;
        return i;
    }

    private static int NextLineStart(string s, int lineEnd)
    {
        var i = lineEnd;
        if (i < s.Length && s[i] == '\r') i++;
        if (i < s.Length && s[i] == '\n') i++;
        return i == lineEnd ? lineEnd + 1 : i;
    }

    private static int StatementStart(string code, int position)
    {
        for (var i = position - 1; i >= 0; i--)
            if (code[i] is ';' or '{' or '}') return i + 1;
        return 0;
    }

    private static int MatchingBrace(string code, int open)
    {
        var depth = 0;
        for (var i = open; i < code.Length; i++)
        {
            if (code[i] == '{') depth++;
            else if (code[i] == '}' && --depth == 0) return i;
        }
        return -1;
    }

    internal static int[] LineStarts(string text)
    {
        var starts = new List<int> { 0 };
        for (var i = 0; i < text.Length; i++) if (text[i] == '\n') starts.Add(i + 1);
        return starts.ToArray();
    }

    internal static int LineNumber(int[] lineStarts, int position)
    {
        var index = Array.BinarySearch(lineStarts, position);
        return (index >= 0 ? index : ~index - 1) + 1;
    }
}
