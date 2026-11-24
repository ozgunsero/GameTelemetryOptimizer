using System.Text;

namespace GameOptimizer.Infrastructure.Discovery;

/// <summary>Valve KeyValues (VDF/ACF) metin biçimi için küçük, bağımlılıksız ayrıştırıcı.</summary>
internal sealed class KvNode
{
    public Dictionary<string, KvNode> Children { get; } = new(StringComparer.OrdinalIgnoreCase);
    public string? Value { get; init; }

    public KvNode? this[string key] => Children.TryGetValue(key, out var n) ? n : null;
    public string? GetString(string key) => this[key]?.Value;
}

internal static class KeyValuesParser
{
    public static KvNode Parse(string text)
    {
        var pos = 0;
        var root = new KvNode();
        ParseObject(text, ref pos, root, topLevel: true);
        return root;
    }

    private static void ParseObject(string s, ref int pos, KvNode target, bool topLevel)
    {
        while (true)
        {
            var key = NextToken(s, ref pos);
            if (key is null) return;                 // dosya sonu
            if (key == "}") { if (topLevel) continue; return; }
            if (key == "{") continue;                // beklenmeyen; yoksay

            var value = NextToken(s, ref pos);
            if (value is null) return;
            if (value == "{")
            {
                var child = new KvNode();
                ParseObject(s, ref pos, child, topLevel: false);
                target.Children[key] = child;
            }
            else if (value == "}")
            {
                return;
            }
            else
            {
                target.Children[key] = new KvNode { Value = value };
            }
        }
    }

    /// <returns>Token, "{" / "}" ya da dosya sonunda null.</returns>
    private static string? NextToken(string s, ref int pos)
    {
        while (pos < s.Length)
        {
            var c = s[pos];
            if (char.IsWhiteSpace(c)) { pos++; continue; }
            if (c == '/' && pos + 1 < s.Length && s[pos + 1] == '/')
            {
                while (pos < s.Length && s[pos] != '\n') pos++;
                continue;
            }
            break;
        }
        if (pos >= s.Length) return null;

        var ch = s[pos];
        if (ch is '{' or '}') { pos++; return ch.ToString(); }

        var sb = new StringBuilder();
        if (ch == '"')
        {
            pos++;
            while (pos < s.Length && s[pos] != '"')
            {
                if (s[pos] == '\\' && pos + 1 < s.Length)
                {
                    pos++;
                    sb.Append(s[pos] switch { 'n' => '\n', 't' => '\t', _ => s[pos] });
                }
                else
                {
                    sb.Append(s[pos]);
                }
                pos++;
            }
            pos++; // kapanış tırnağı
            return sb.ToString();
        }

        while (pos < s.Length && !char.IsWhiteSpace(s[pos]) && s[pos] is not ('{' or '}' or '"')) sb.Append(s[pos++]);
        return sb.ToString();
    }
}
