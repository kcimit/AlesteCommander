using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace AlesteCommander.Core.Markdown;

partial class MarkdownParser
{
    /// <summary>
    /// Reads the text of one paragraph. Files that were not made by hand can be one paragraph of a megabyte,
    /// so nothing here searches the rest of the text again and again.
    /// </summary>
    private sealed class InlineReader
    {
        /// <summary>A finished element, or a run of * _ ~ of which nobody knows yet whether it means anything.</summary>
        private sealed class Piece
        {
            public MdInline? Element;
            public int Index, Count, Length, Depth;
            public char Mark;
            public bool Opens, Closes;
        }

        private const int MaxNested = 8, LongestTag = 2000, LongestAddress = 2000, LongestName = 200;

        private readonly MarkdownParser _parser;
        private readonly string _text;
        private readonly int _depth;
        /// <summary>A link cannot stand in another one.</summary>
        private readonly bool _inLink;
        private readonly LinkedList<Piece> _pieces = [];
        private readonly StringBuilder _plain = new();
        /// <summary>Code spans by their beginning.</summary>
        private readonly Dictionary<int, (int From, int To, int End)> _code = [];
        /// <summary>Closing brackets by the opening ones.</summary>
        private readonly Dictionary<int, int> _brackets = [];
        /// <summary>Tags without an end in the rest of the text.</summary>
        private readonly HashSet<string> _neverClosed = [];

        public InlineReader(MarkdownParser parser, string text, int depth, bool inLink)
        {
            (_parser, _text, _depth, _inLink) = (parser, text, depth, inLink);
            FindCode();
            FindBrackets();
        }

        private bool IsEscaped(int at)
        {
            int slashes = 0;
            while (at - slashes > 0 && _text[at - slashes - 1] == '\\') slashes++;
            return slashes % 2 == 1;
        }

        private void FindCode()
        {
            var runs = new List<(int At, int Length)>();
            for (int i = _text.IndexOf('`'); i >= 0 && i < _text.Length; i = _text.IndexOf('`', i))
            {
                int start = i;
                while (i < _text.Length && _text[i] == '`') i++;
                runs.Add((start, i - start));
            }
            // For each run the next one of the same length.
            int[] next = new int[runs.Count];
            var last = new Dictionary<int, int>();
            for (int r = runs.Count - 1; r >= 0; r--)
            {
                next[r] = last.GetValueOrDefault(runs[r].Length, -1);
                last[runs[r].Length] = r;
            }
            for (int r = 0; r < runs.Count; r++)
            {
                if (next[r] < 0 || IsEscaped(runs[r].At)) continue;
                var (at, length) = runs[r];
                r = next[r];
                _code[at] = (at + length, runs[r].At, runs[r].At + length);
            }
        }

        private void FindBrackets()
        {
            var open = new Stack<int>();
            for (int i = 0; i < _text.Length; i++)
                switch (_text[i])
                {
                    case '\\': i++; break;
                    case '`' when _code.TryGetValue(i, out var code): i = code.End - 1; break;
                    case '[': open.Push(i); break;
                    case ']' when open.Count > 0: _brackets[open.Pop()] = i; break;
                }
        }

        private void Add(MdInline element)
        {
            Flush();
            _pieces.AddLast(new Piece { Element = element });
        }

        private void Flush()
        {
            if (_plain.Length == 0) return;
            _pieces.AddLast(new Piece { Element = new MdText(_plain.ToString()) });
            _plain.Clear();
        }

        private IReadOnlyList<MdInline> Inner(string text, bool link = false) => new InlineReader(_parser, text, _depth + 1, link || _inLink).Read();

        public IReadOnlyList<MdInline> Read()
        {
            for (int i = 0; i < _text.Length;)
            {
                if ((i & 0xFFF) == 0) _parser._ct.ThrowIfCancellationRequested();
                char c = _text[i];
                int end = c switch
                {
                    '\\' => Backslash(i),
                    '\n' => LineEnd(i),
                    '`' => Code(i),
                    '[' when !_inLink => Link(i, i, image: false),
                    '!' when i + 1 < _text.Length && _text[i + 1] == '[' => Link(i, i + 1, image: true),
                    '<' => Html(i),
                    '&' => Character(i),
                    '*' or '_' or '~' => Marks(i),
                    'h' or 'H' or 'w' or 'W' when !_inLink => Address(i),
                    _ => i,
                };
                if (end == i) { _plain.Append(c); i++; } else i = end;
            }
            Flush();
            ApplyStyles();
            return Result();
        }

        private int Backslash(int i)
        {
            if (i + 1 == _text.Length) return i;
            if (_text[i + 1] == '\n') { Add(new MdBreak()); return i + 2; }
            if (!IsProtected(_text[i + 1])) return i;
            _plain.Append(_text[i + 1]);
            return i + 2;
        }

        private int LineEnd(int i)
        {
            bool isBreak = i >= 2 && _text[i - 1] == ' ' && _text[i - 2] == ' ';
            while (_plain.Length > 0 && _plain[^1] == ' ') _plain.Length--;
            if (isBreak) Add(new MdBreak()); else _plain.Append(' ');
            return i + 1;
        }

        private int Code(int i)
        {
            if (_code.TryGetValue(i, out var code))
            {
                string text = _text[code.From..code.To].Replace('\n', ' ');
                // The spaces of `` ` `` only keep the signs apart.
                if (text.Length > 2 && text[0] == ' ' && text[^1] == ' ' && !IsBlank(text)) text = text[1..^1];
                Add(new MdCodeSpan(text));
                return code.End;
            }
            for (; i < _text.Length && _text[i] == '`'; i++) _plain.Append('`');
            return i;
        }

        private int Character(int i)
        {
            if (Entity(_text, i) is not var (character, end)) return i;
            _plain.Append(character);
            return end;
        }

        // ------------------------------------------------------------ links

        private int Link(int start, int bracket, bool image)
        {
            if (_depth >= MaxNested || !_brackets.TryGetValue(bracket, out int close)) return start;
            string? target = null;
            int end = close + 1;
            if (end < _text.Length && _text[end] == '(' && Target(end) is var (address, after)) (target, end) = (address, after);
            else if (close - bracket <= LongestName)
            {
                string name = _text[(bracket + 1)..close];
                if (end < _text.Length && _text[end] == '[' && _brackets.TryGetValue(end, out int second) && second - end <= LongestName)
                {
                    if (second > end + 1) name = _text[(end + 1)..second];
                    end = second + 1;
                }
                target = _parser._targets.GetValueOrDefault(name.Replace('\n', ' ').Trim());
            }
            if (target is null) return start;
            IReadOnlyList<MdInline> inner = Inner(_text[(bracket + 1)..close], link: true);
            Add(image ? new MdImage(target, MdInline.PlainText(inner), null) : new MdLink(target, inner));
            return end;
        }

        /// <summary>What stands in the round brackets behind a link: a target, and maybe a title that nobody needs here.</summary>
        private (string Target, int End)? Target(int at)
        {
            int i = SkipSpaces(at + 1), start = i;
            string target;
            if (i < _text.Length && _text[i] == '<')
            {
                int close = _text.AsSpan(i, Math.Min(LongestAddress, _text.Length - i)).IndexOf('>');
                if (close < 0) return null;
                target = _text.Substring(i + 1, close - 1);
                i += close + 1;
            }
            else
            {
                for (int open = 0; i < _text.Length && _text[i] is not (' ' or '\n'); i++)
                {
                    if (i - start > LongestAddress) return null; // such as a picture that is written out in the text itself
                    if (_text[i] == '\\' && i + 1 < _text.Length) i++;
                    else if (_text[i] == '(') open++;
                    else if (_text[i] == ')' && open-- == 0) break;
                }
                target = _text[start..i];
            }
            i = SkipSpaces(i);
            if (i < _text.Length && _text[i] is '"' or '\'' or '(')
            {
                char quote = _text[i] == '(' ? ')' : _text[i];
                int close = _text.AsSpan(i + 1, Math.Min(LongestAddress, _text.Length - i - 1)).IndexOf(quote);
                if (close < 0) return null;
                i = SkipSpaces(i + close + 2);
            }
            return i < _text.Length && _text[i] == ')' ? (Unescape(target), i + 1) : null;
        }

        private int SkipSpaces(int i)
        {
            while (i < _text.Length && _text[i] is ' ' or '\n') i++;
            return i;
        }

        /// <summary>An address that is simply written in the text.</summary>
        private int Address(int i)
        {
            if (i > 0 && char.IsLetterOrDigit(_text[i - 1])) return i;
            ReadOnlySpan<char> rest = _text.AsSpan(i, Math.Min(LongestAddress, _text.Length - i));
            bool www = rest.StartsWith("www.", StringComparison.OrdinalIgnoreCase);
            if (!www && !rest.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !rest.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return i;
            int length = rest.IndexOfAny(" \n<>`\"");
            if (length < 0) length = rest.Length;
            // What ends the sentence does not belong to it.
            while (length > 0 && ("?!.,:;*_~'".Contains(rest[length - 1]) || (rest[length - 1] == ')' && rest[..length].Count(')') > rest[..length].Count('(')))) length--;
            if (length <= (www ? "www.".Length : "https://".Length)) return i;
            string address = rest[..length].ToString();
            Add(new MdLink(www ? "http://" + address : address, [new MdText(address)]));
            return i + length;
        }

        // ------------------------------------------------------------ HTML

        private int Html(int i)
        {
            if (_text.AsSpan(i).StartsWith("<!--")) return After("-->", i + 4) is { } close ? close + 3 : i;
            int bracket = _text.AsSpan(i, Math.Min(LongestTag, _text.Length - i)).IndexOf('>');
            if (bracket < 0) return i;
            int end = i + bracket + 1;
            string content = _text[(i + 1)..(end - 1)];
            if (!_inLink && !content.AsSpan().ContainsAny(" \n\"") && IsAddress(content))
            {
                Add(new MdLink(content.Contains(':') ? content : "mailto:" + content, [new MdText(content)]));
                return end;
            }
            Match tag = WholeTag.Match(_text[i..end]);
            if (!tag.Success || !KnownTags.Contains(tag.Groups[2].Value)) return i;
            string name = tag.Groups[2].Value.ToLowerInvariant(), attributes = tag.Groups[3].Value;
            return tag.Groups[1].Length > 0 ? Closing(name, end) : Opening(name, attributes, end);

            static bool IsAddress(string text) =>
                text.Contains("://") || text.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) || (text.IndexOf('@') > 0 && text.LastIndexOf('.') > text.IndexOf('@'));
        }

        private int Opening(string name, string attributes, int end)
        {
            switch (name)
            {
                case "br" or "hr": Add(new MdBreak()); return end;
                case "li": Add(new MdBreak()); _plain.Append("• "); return end;
                case "img" when Value(attributes, "src") is { Length: > 0 } source:
                    double? width = double.TryParse(Value(attributes, "width")?.Replace("px", ""), CultureInfo.InvariantCulture, out double pixels) && pixels > 0 ? pixels : null;
                    Add(new MdImage(source, Value(attributes, "alt") ?? "", width));
                    return end;
                case "b" or "strong" or "i" or "em" or "s" or "strike" or "del" or "code" or "kbd" or "samp" or "tt" or "a" when _depth < MaxNested && After($"</{name}>", end) is { } close:
                    string inner = _text[end..close];
                    string? target = name == "a" && !_inLink ? Value(attributes, "href") : null;
                    if (name == "a" && target is null) return end;
                    Add(name switch
                    {
                        "a" => new MdLink(target!, Inner(inner, link: true)),
                        "code" or "kbd" or "samp" or "tt" => new MdCodeSpan(MdInline.PlainText(Inner(inner))),
                        _ => new MdStyled(name is "b" or "strong" ? MdStyle.Bold : name is "i" or "em" ? MdStyle.Italic : MdStyle.Strike, Inner(inner)),
                    });
                    return close + name.Length + 3;
                default: return end;
            }
        }

        private int Closing(string name, int end)
        {
            if (name is "p" or "div" or "tr" or "summary" or "dt" or "dd" or "h1" or "h2" or "h3" or "h4" or "h5" or "h6") Add(new MdBreak());
            else if (name is "td" or "th") _plain.Append("   ");
            return end;
        }

        private int? After(string tag, int from)
        {
            if (_neverClosed.Contains(tag)) return null;
            int at = _text.IndexOf(tag, from, StringComparison.OrdinalIgnoreCase);
            if (at >= 0) return at;
            _neverClosed.Add(tag);
            return null;
        }

        // ------------------------------------------------------------ bold, italic, struck out

        private int Marks(int i)
        {
            char mark = _text[i];
            int end = i;
            while (end < _text.Length && _text[end] == mark) end++;
            char before = i == 0 ? ' ' : _text[i - 1], after = end == _text.Length ? ' ' : _text[end];
            bool left = !char.IsWhiteSpace(after) && (!IsSign(after) || char.IsWhiteSpace(before) || IsSign(before));
            bool right = !char.IsWhiteSpace(before) && (!IsSign(before) || char.IsWhiteSpace(after) || IsSign(after));
            // Within a word, as in some_file_name, the underscore is an ordinary character.
            (bool opens, bool closes) = mark == '_' ? (left && (!right || IsSign(before)), right && (!left || IsSign(after))) : (left, right);
            if (mark == '~' && end - i > 2) (opens, closes) = (false, false);
            Flush();
            _pieces.AddLast(new Piece { Mark = mark, Count = end - i, Length = end - i, Opens = opens, Closes = closes });
            return end;

            static bool IsSign(char c) => char.IsPunctuation(c) || char.IsSymbol(c);
        }

        /// <summary>Joins the runs of signs that belong together, as the specification of CommonMark describes it.</summary>
        private void ApplyStyles()
        {
            int index = 0;
            foreach (Piece piece in _pieces) piece.Index = index++;
            // Up to these pieces, there is no opening sign left for the kind of closing sign, so nobody needs to look there again.
            var bottom = new Dictionary<(char, bool, int), int>();
            for (var closer = _pieces.First; closer is not null;)
            {
                Piece c = closer.Value;
                if (c.Element is not null || !c.Closes || c.Count == 0) { closer = closer.Next; continue; }
                var kind = (c.Mark, c.Opens, c.Length % 3);
                int lowest = bottom.GetValueOrDefault(kind, -1);
                var opener = closer.Previous;
                while (opener is not null && opener.Value.Index > lowest && !Fits(opener.Value, c)) opener = opener.Previous;
                if (opener is null || opener.Value.Index <= lowest)
                {
                    bottom[kind] = closer.Previous?.Value.Index ?? -1;
                    closer = closer.Next;
                    continue;
                }
                Piece o = opener.Value;
                int count = c.Mark == '~' ? c.Count : o.Count >= 2 && c.Count >= 2 ? 2 : 1, depth = 0;
                for (var inner = opener.Next!; inner != closer; inner = inner.Next!) depth = Math.Max(depth, inner.Value.Depth);
                if (depth >= MaxNested) { c.Closes = false; continue; }
                var children = new List<Piece>();
                while (opener.Next != closer) { children.Add(opener.Next!.Value); _pieces.Remove(opener.Next); }
                o.Count -= count;
                c.Count -= count;
                _pieces.AddAfter(opener, new Piece { Element = new MdStyled(c.Mark == '~' ? MdStyle.Strike : count == 2 ? MdStyle.Bold : MdStyle.Italic, Join(children)), Index = o.Index, Depth = depth + 1 });
                if (o.Count == 0) _pieces.Remove(opener);
            }

            static bool Fits(Piece opener, Piece closer) =>
                opener.Element is null && opener.Opens && opener.Count > 0 && opener.Mark == closer.Mark &&
                (closer.Mark == '~' ? opener.Count == closer.Count : !((opener.Closes || closer.Opens) && (opener.Length + closer.Length) % 3 == 0 && (opener.Length % 3 != 0 || closer.Length % 3 != 0)));
        }

        /// <summary>The elements, with everything that stayed plain text in one piece.</summary>
        private static List<MdInline> Join(IEnumerable<Piece> pieces)
        {
            var list = new List<MdInline>();
            var text = new StringBuilder();
            foreach (Piece piece in pieces)
                if (piece.Element is null) text.Append(piece.Mark, piece.Count);
                else if (piece.Element is MdText plain) text.Append(plain.Text);
                else { End(); list.Add(piece.Element); }
            End();
            return list;

            void End()
            {
                if (text.Length > 0) list.Add(new MdText(text.ToString()));
                text.Clear();
            }
        }

        private List<MdInline> Result()
        {
            List<MdInline> all = Join(_pieces);
            if (_depth > 0) return all;
            // Tags leave breaks and spaces behind that separate nothing.
            var list = new List<MdInline>();
            for (int i = 0; i < all.Count; i++)
            {
                bool begins = list.Count == 0 || list[^1] is MdBreak, ends = i == all.Count - 1 || all[i + 1] is MdBreak;
                if (all[i] is MdBreak) { if (!begins) list.Add(all[i]); }
                else if (all[i] is not MdText { Text: var text }) list.Add(all[i]);
                else if ((begins ? text.TrimStart(' ') : text) is var start && (ends ? start.TrimEnd(' ') : start) is { Length: > 0 } trimmed) list.Add(new MdText(trimmed));
            }
            if (list.Count > 0 && list[^1] is MdBreak) list.RemoveAt(list.Count - 1);
            return list;
        }
    }
}
