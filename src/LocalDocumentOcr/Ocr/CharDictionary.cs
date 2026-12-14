using System.Globalization;
using System.Text;

namespace LocalDocumentOcr.Ocr;

/// <summary>
/// Loads a PaddleOCR character dictionary either from a plain .txt (one entry per line) or from the
/// "character_dict:" list inside a PaddleX inference.yml (where the official ONNX exports keep it).
/// A tiny purpose-built reader avoids a YAML dependency.
/// </summary>
internal static class CharDictionary
{
    public static List<string> Load(string path)
    {
        return path.EndsWith(".yml", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase)
            ? FromYaml(File.ReadAllLines(path, Encoding.UTF8))
            : File.ReadAllLines(path, Encoding.UTF8).Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).ToList();
    }

    public static List<string> FromYaml(IReadOnlyList<string> lines)
    {
        int i = 0;
        while (i < lines.Count && !lines[i].TrimStart().StartsWith("character_dict:", StringComparison.Ordinal)) i++;
        if (i == lines.Count) throw new InvalidDataException("No 'character_dict:' list found in the YAML file.");

        var indent = lines[i].Length - lines[i].TrimStart().Length;
        var result = new List<string>();
        for (i++; i < lines.Count; i++)
        {
            var line = lines[i];
            var trimmed = line.TrimStart();
            int ind = line.Length - trimmed.Length;
            if (!trimmed.StartsWith("- ", StringComparison.Ordinal) && trimmed != "-")
            {
                if (ind <= indent && trimmed.Length > 0) break;
                continue;
            }
            result.Add(ParseScalar(trimmed.Length > 2 ? trimmed[2..] : ""));
        }
        return result;
    }

    internal static string ParseScalar(string v)
    {
        if (v.Length >= 2 && v[0] == '\'' && v[^1] == '\'') return v[1..^1].Replace("''", "'");
        if (v.Length >= 2 && v[0] == '"' && v[^1] == '"') return Unescape(v[1..^1]);
        return v;
    }

    private static string Unescape(string s)
    {
        var sb = new StringBuilder(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] != '\\' || i == s.Length - 1) { sb.Append(s[i]); continue; }
            char c = s[++i];
            switch (c)
            {
                case 'n': sb.Append('\n'); break;
                case 't': sb.Append('\t'); break;
                case '\\': sb.Append('\\'); break;
                case '"': sb.Append('"'); break;
                case '/': sb.Append('/'); break;
                case '0': sb.Append('\0'); break;
                case ' ': sb.Append(' '); break;
                case '_': sb.Append(' '); break;
                case 'x' when i + 2 < s.Length:
                    sb.Append((char)int.Parse(s.AsSpan(i + 1, 2), NumberStyles.HexNumber)); i += 2; break;
                case 'u' when i + 4 < s.Length:
                    sb.Append((char)int.Parse(s.AsSpan(i + 1, 4), NumberStyles.HexNumber)); i += 4; break;
                case 'U' when i + 8 < s.Length:
                    sb.Append(char.ConvertFromUtf32(int.Parse(s.AsSpan(i + 1, 8), NumberStyles.HexNumber))); i += 8; break;
                default: sb.Append(c); break;
            }
        }
        return sb.ToString();
    }
}
