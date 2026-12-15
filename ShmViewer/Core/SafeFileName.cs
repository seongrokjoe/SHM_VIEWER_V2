using System.IO;

namespace ShmViewer.Core;

public static class SafeFileName
{
    private static readonly string[] ReservedNames =
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    /// <summary>SHM 이름 등을 파일 이름으로 쓸 수 있게 바꾼다. (예: Global\NAME → Global_NAME)</summary>
    public static string From(string value, string fallback = "SHM")
    {
        var invalid = Path.GetInvalidFileNameChars();
        var name = new string(value.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim(' ', '.');
        if (string.IsNullOrWhiteSpace(name)) name = fallback;
        if (ReservedNames.Contains(name.Split('.')[0], StringComparer.OrdinalIgnoreCase)) name = fallback + "_" + name;
        return name;
    }
}
