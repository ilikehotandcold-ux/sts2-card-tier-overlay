using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using StsTierOverlay;

namespace TierModel;

/// <summary>
/// English card descriptions from the game's data pack (SlayTheSpire2.pck, Godot PCK v3, not encrypted),
/// turned into word and word-pair features ("each turn", "whenever", "exhaust").
/// </summary>
internal static class CardText
{
    private static readonly HashSet<string> StopWords = new()
    {
        "a", "an", "the", "of", "to", "and", "or", "your", "you", "is", "it", "its", "in", "on", "for", "this", "that",
        "with", "by", "be", "are", "as", "at", "from", "into", "n", "s", "if", "then", "can", "has", "have",
    };

    /// <summary>"POMMEL_STRIKE" -> "Deal {Damage:diff()} damage. ..." from localization/eng/cards.json.</summary>
    public static Dictionary<string, string> LoadDescriptions(string gameDir)
    {
        string pck = Path.Combine(gameDir, "SlayTheSpire2.pck");
        byte[]? json = File.Exists(pck) ? ReadPackFile(pck, "localization/eng/cards.json") : null;
        var result = new Dictionary<string, string>();
        if (json == null) return result;
        using JsonDocument doc = JsonDocument.Parse(json);
        foreach (JsonProperty p in doc.RootElement.EnumerateObject())
        {
            const string suffix = ".description";
            if (p.Name.EndsWith(suffix) && p.Value.ValueKind == JsonValueKind.String)
                result[p.Name[..^suffix.Length]] = p.Value.GetString() ?? "";
        }
        return result;
    }

    /// <summary>Lowercase words without markup and placeholders; numbers and values become "N".</summary>
    public static List<string> Words(string description)
    {
        var sb = new StringBuilder();
        int depthSquare = 0, depthCurly = 0;
        foreach (char ch in description)
        {
            if (ch == '[') { depthSquare++; continue; }
            if (ch == ']') { depthSquare = Math.Max(0, depthSquare - 1); continue; }
            if (ch == '{') { if (depthCurly++ == 0) sb.Append(" N "); continue; }
            if (ch == '}') { depthCurly = Math.Max(0, depthCurly - 1); continue; }
            if (depthSquare > 0 || depthCurly > 0) continue;
            sb.Append(char.IsLetter(ch) ? char.ToLowerInvariant(ch) : char.IsDigit(ch) ? 'N' : ' ');
        }
        return sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(w => w.All(c => c == 'N') ? "N" : w)
            .Where(w => !StopWords.Contains(w)).ToList();
    }

    public static void AddTokens(CardInfo info, string? description)
    {
        if (string.IsNullOrEmpty(description)) { info.Tokens.Add("text=none"); return; }
        List<string> words = Words(description);
        foreach (string w in words) info.Tokens.Add("w=" + w);
        for (int i = 0; i + 1 < words.Count; i++) info.Tokens.Add("w2=" + words[i] + "_" + words[i + 1]);
        info.Add("textLength", Math.Log(1 + words.Count));
    }

    /// <summary>Reads one file from a Godot 4 PCK (format v2/v3, unencrypted directory).</summary>
    private static byte[]? ReadPackFile(string pckPath, string innerPath)
    {
        using FileStream fs = File.OpenRead(pckPath);
        using var r = new BinaryReader(fs);
        if (r.ReadUInt32() != 0x43504447) return null; // "GDPC"
        uint format = r.ReadUInt32();
        r.ReadUInt32(); r.ReadUInt32(); r.ReadUInt32(); // engine version
        uint flags = r.ReadUInt32();
        ulong fileBase = r.ReadUInt64();
        if ((flags & 1) != 0) return null; // encrypted directory
        if (format >= 3) fs.Position = (long)r.ReadUInt64();
        else fs.Position += 16 * 4;
        uint count = r.ReadUInt32();
        for (uint i = 0; i < count; i++)
        {
            int len = r.ReadInt32();
            string path = Encoding.UTF8.GetString(r.ReadBytes(len)).TrimEnd('\0');
            ulong offset = r.ReadUInt64();
            ulong size = r.ReadUInt64();
            r.ReadBytes(16); // md5
            uint fileFlags = r.ReadUInt32();
            if (path.StartsWith("res://")) path = path[6..];
            if (path != innerPath) continue;
            if ((fileFlags & 1) != 0) return null; // encrypted file
            fs.Position = (long)(offset + ((flags & 2) != 0 ? fileBase : 0));
            return r.ReadBytes((int)size);
        }
        return null;
    }
}
