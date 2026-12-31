using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ModMender.Core;

/// <summary> The file redirections of one installed Penumbra mod, over all its options. </summary>
public sealed class ModFiles
{
    public sealed record Redirect(string GamePath, string RelativePath, JsonObject Container, Document Document);

    public sealed class Document(string path, JsonNode root, bool bom, bool crlf)
    {
        public readonly string   Path = path;
        public readonly JsonNode Root = root;
        public bool Changed;

        public byte[] Serialize()
        {
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions
                   {
                       Indented = true, IndentCharacter = '\t', IndentSize = 1, NewLine = crlf ? "\r\n" : "\n",
                       Encoder  = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                   }))
                Root.WriteTo(w);
            var json = ms.ToArray();
            return bom ? [0xEF, 0xBB, 0xBF, .. json] : json;
        }
    }

    public string         Root      { get; }
    public List<Document> Documents { get; } = [];
    public List<Redirect> Redirects { get; } = [];

    public ModFiles(string root)
    {
        Root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var meta = Path.Combine(Root, "meta.json");
        if (!File.Exists(meta))
            throw new FileNotFoundException("The mod has no meta.json.", meta);

        Load(meta);
        // Before file version 4, the options were stored in separate files.
        if ((int?)Documents[0].Root["FileVersion"] < 4)
            foreach (var file in Directory.EnumerateFiles(Root, "*.json")
                         .Where(f => Path.GetFileName(f) is "default_mod.json" || Path.GetFileName(f).StartsWith("group_", StringComparison.Ordinal)))
                Load(file);
    }

    public string FullPath(string relative)
    {
        var full = Path.GetFullPath(Path.Combine(Root, Normalize(relative)));
        if (!full.StartsWith(Root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"The path {relative} leaves the mod directory.");
        return full;
    }

    public static string Normalize(string path)
        => path.Replace('/', '\\');

    private void Load(string file)
    {
        var bytes = File.ReadAllBytes(file);
        var bom   = bytes.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]);
        var root  = JsonNode.Parse(bytes.AsSpan(bom ? 3 : 0)) ?? throw new InvalidDataException($"{file} is empty.");
        var doc   = new Document(file, root, bom, bytes.AsSpan().IndexOf("\r\n"u8) >= 0);
        Documents.Add(doc);
        Collect(root, doc);
    }

    private void Collect(JsonNode? node, Document doc)
    {
        switch (node)
        {
            case JsonArray array:
                foreach (var child in array)
                    Collect(child, doc);
                break;
            case JsonObject obj:
                foreach (var (name, child) in obj)
                    if (name is "Files" && child is JsonObject files)
                    {
                        foreach (var (gamePath, value) in files)
                            if (value is JsonValue v && v.TryGetValue(out string? relative) && relative.Length > 0)
                                Redirects.Add(new Redirect(gamePath, relative, files, doc));
                    }
                    else
                    {
                        Collect(child, doc);
                    }

                break;
        }
    }
}
