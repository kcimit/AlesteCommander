using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using AlesteCommander.Core.Files;
using AlesteCommander.Core.Search;

namespace AlesteCommander.Core.Scripting;

/// <summary>What a panel contributes to the variables in program parameters.</summary>
/// <param name="Directory">Null when the panel shows a list that is no directory, such as the recycle bin.</param>
/// <param name="Files">Selected files, or the one under the cursor.</param>
public sealed record PanelContext(string? Directory, string? Current, IReadOnlyList<string> Files);

/// <summary>
/// Expands the variables Double Commander uses for toolbar programs. %p full path, %f name, %o name without extension,
/// %e extension, %d and %D directory, %L, %F, %R list files (full, name, relative), %$VAR% and %VAR% environment.
/// A following s, t, l, r or b picks source, target, left, right or both panels; U, W and Q pick the list file format.
/// </summary>
public sealed partial class ParameterExpander(PanelContext source, PanelContext target, bool sourceIsLeft)
{
    /// <summary>
    /// Makes %COMMANDER_PATH% the folder of this program, everywhere and for every program it starts.
    /// The value is always set, because Double Commander hands down its own one when it starts this program.
    /// </summary>
    public static void SetCommanderPath() =>
        System.Environment.SetEnvironmentVariable("COMMANDER_PATH", AppContext.BaseDirectory.TrimEnd('\\'));

    /// <summary>List files written while expanding. The caller deletes them when the program has ended.</summary>
    public List<string> TemporaryFiles { get; } = [];

    [GeneratedRegex(@"%\$?([A-Za-z_][A-Za-z_0-9]+(?:\(x86\))?)%")]
    private static partial Regex Environment();

    public string ExpandPath(string text) => Environment().Replace(text, match =>
        Variable(match.Groups[1].Value) ?? match.Value);

    private static string? Variable(string name) => System.Environment.GetEnvironmentVariable(name)
        ?? (name.Equals("PROGRAM_FILES", StringComparison.OrdinalIgnoreCase)
            ? System.Environment.GetFolderPath(System.Environment.SpecialFolder.ProgramFiles) : null);

    public string Expand(string text)
    {
        text = ExpandPath(text);
        var result = new StringBuilder();
        bool quote = true, slash = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c != '%' || i + 1 >= text.Length) { result.Append(c); continue; }
            char kind = text[++i];
            if (kind == '%') { result.Append('%'); continue; }
            if (kind is '"' or '/')
            {
                // %"0 switches quoting off, %/1 adds a trailing separator to directories.
                bool on = i + 1 >= text.Length || text[i + 1] != '0';
                if (i + 1 < text.Length && text[i + 1] is '0' or '1') i++;
                if (kind == '"') quote = on; else slash = on;
                continue;
            }
            if ("pfoedDLFR".IndexOf(kind) < 0) { result.Append('%').Append(kind); continue; }

            string panel = "s", format = "";
            // "%LU": format letters belong to list files only. "%ds": the panel letter must not swallow a following word.
            while (i + 1 < text.Length)
            {
                char next = text[i + 1];
                if ("LFR".Contains(kind) && "UWQ".Contains(next)) format += next;
                else if ("stlrb".Contains(next) && !(i + 2 < text.Length && char.IsLetterOrDigit(text[i + 2]))) panel = next.ToString();
                else break;
                i++;
                if (format.Length == 0) break;
            }
            // Text that already quotes the variable must not be quoted twice.
            bool surrounded = result.Length > 0 && result[^1] == '"';
            result.Append(Value(kind, panel, format, quote && !surrounded, slash));
        }
        return result.ToString();
    }

    private IEnumerable<PanelContext> Panels(string panel) => panel switch
    {
        "t" => [target],
        "l" => [sourceIsLeft ? source : target],
        "r" => [sourceIsLeft ? target : source],
        "b" => [source, target],
        _ => [source],
    };

    private string Value(char kind, string panel, string format, bool quote, bool slash)
    {
        var contexts = Panels(panel).ToList();
        if (kind is 'd' or 'D')
        {
            // Any other directory in its place could be the one that the program writes to or clears.
            string directory = contexts[0].Directory ?? throw new InvalidOperationException("This needs a directory, but the panel shows a list that is none. Open a directory first.");
            return Quote(slash ? PathUtil.WithSlash(directory) : directory, quote);
        }
        if (kind is 'L' or 'F' or 'R')
        {
            var lines = contexts.SelectMany(c => c.Files.Select(f => kind switch
            {
                'F' => PathUtil.FileName(f),
                'R' => Relative(f, c.Directory),
                _ => f,
            }));
            return Quote(WriteList(lines, format), quote);
        }
        return string.Join(' ', contexts.SelectMany(c => c.Files).Select(f => Quote(kind switch
        {
            'f' => PathUtil.FileName(f),
            'o' => Path.GetFileNameWithoutExtension(PathUtil.FileName(f)),
            'e' => Path.GetExtension(f).TrimStart('.'),
            _ => f,
        }, quote)));
    }

    private static string Relative(string path, string? directory) =>
        directory is not null && path.StartsWith(PathUtil.WithSlash(directory), StringComparison.OrdinalIgnoreCase) ? path[PathUtil.WithSlash(directory).Length..] : path;

    /// <summary>A backslash before the closing quote would escape it, so roots get a second one.</summary>
    private static string Quote(string text, bool quote) =>
        !quote || text.IndexOfAny([' ', '&', '(', ')', ';', ',', '=']) < 0 ? text
            : text.EndsWith('\\') ? $"\"{text}\\\"" : $"\"{text}\"";

    private string WriteList(IEnumerable<string> lines, string format)
    {
        string path = Path.Combine(Path.GetTempPath(), $"aleste-{Guid.NewGuid():N}.lst");
        if (format.Contains('Q')) lines = lines.Select(l => $"\"{l}\"");
        Encoding encoding = format.Contains('W') ? Encoding.Unicode : format.Contains('U') ? TextEncoding.Utf8Bom : TextEncoding.Ansi;
        File.WriteAllText(path, string.Concat(lines.Select(l => l + "\r\n")), encoding);
        TemporaryFiles.Add(path);
        return path;
    }
}
