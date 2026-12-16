using ShmViewer.Core.Model;
using ShmViewer.Core.Parser;
using System.IO;

namespace ShmViewer.Core.Impact;

public sealed record CatalogEnumerator(string Name, string? Expression, long? Value, int Line);

/// <summary>변경점 입력 화면에서 고를 수 있는 심볼 (#define, const, enum)</summary>
public sealed class CatalogSymbol
{
    public HeaderSymbolKind Kind { get; init; }
    public string Name { get; init; } = string.Empty;
    public string Expression { get; init; } = string.Empty;
    public string? Value { get; init; }
    public string File { get; init; } = string.Empty;
    public string FilePath { get; init; } = string.Empty;
    public int Line { get; init; }
    public IReadOnlyList<CatalogEnumerator> Enumerators { get; init; } = Array.Empty<CatalogEnumerator>();

    public string KindLabel => Kind switch
    {
        HeaderSymbolKind.Define => "#define",
        HeaderSymbolKind.Const => "const",
        _ => "enum"
    };
    public string Location => $"{File}:{Line}";
    public string Summary => Kind == HeaderSymbolKind.Enum
        ? $"멤버 {Enumerators.Count}개"
        : Value != null && Value != Expression ? $"{Expression}  (= {Value})" : Expression;

    public bool Matches(string keyword)
        => keyword.Length == 0
        || Name.Contains(keyword, StringComparison.OrdinalIgnoreCase)
        || Enumerators.Any(e => e.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase));
}

public static class HeaderSymbolCatalog
{
    public static List<CatalogSymbol> Build(IReadOnlyList<HeaderSource> sources, TypeDatabase db)
    {
        var symbols = new List<CatalogSymbol>();
        var seen = new HashSet<(HeaderSymbolKind, string)>();
        foreach (var source in sources)
        {
            var file = Path.GetFileName(source.Path);
            foreach (var d in HeaderSourceScanner.Scan(source.Content))
            {
                if (d.Kind is HeaderSymbolKind.Record or HeaderSymbolKind.Typedef) continue;
                if (d.Kind == HeaderSymbolKind.Define && d.ValueExpression.Length == 0) continue; // include guard 등
                var key = d.Key;
                if (key.Length == 0 || !seen.Add((d.Kind, key))) continue;

                symbols.Add(new CatalogSymbol
                {
                    Kind = d.Kind,
                    Name = key,
                    Expression = d.ValueExpression,
                    Value = ValueOf(d, db),
                    File = file,
                    FilePath = source.Path,
                    Line = d.Line,
                    Enumerators = d.Enumerators
                        .Select(e => new CatalogEnumerator(e.Name, e.ValueExpression,
                            db.EnumConstants.TryGetValue(e.Name, out var v) ? v : null, e.Line))
                        .ToList()
                });
            }
        }
        return symbols.OrderBy(s => s.Kind == HeaderSymbolKind.Enum ? 0 : s.Kind == HeaderSymbolKind.Define ? 1 : 2)
            .ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>이름으로 원래 선언문을 찾는다. (선언문 직접 입력에 원문을 불러올 때 사용)</summary>
    public static string? FindDeclarationText(IReadOnlyList<HeaderSource> sources, string name)
    {
        foreach (var source in sources)
        {
            var match = HeaderSourceScanner.Scan(source.Content)
                .Where(d => d.HasName(name) || d.Key == name)
                .OrderBy(d => d.Kind == HeaderSymbolKind.Typedef ? 1 : 0)
                .FirstOrDefault();
            if (match != null) return match.Text.Trim();
        }
        return null;
    }

    private static string? ValueOf(HeaderDeclaration d, TypeDatabase db) => d.Kind switch
    {
        HeaderSymbolKind.Const when db.Constants.TryGetValue(d.PrimaryName, out var c) => c.ToString(),
        HeaderSymbolKind.Define when db.TryResolveConstant(d.ValueExpression, out var v) => v.ToString(),
        _ => null
    };
}
