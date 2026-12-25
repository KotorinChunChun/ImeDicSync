using System.IO.Compression;
using System.Text;
using System.Xml.Linq;

namespace ImeDicSync.Extras;

/// <summary>Converts words to files that phone and Mac keyboards can load.</summary>
internal static class PhoneExport
{
    public static (byte[] Contents, int Count, int Skipped) Create(string format, IReadOnlyList<WordRow> words)
    {
        var usable = words.Where(word => word.Reading.Trim().Length > 0 && word.Surface.Trim().Length > 0 &&
                !(word.Reading + word.Surface).Any(char.IsControl) && !(format == "gboard" && word.Reading[0] == '#'))
            .Select(word => (word.Reading, word.Surface)).Distinct().ToArray();
        byte[] contents = format switch
        {
            "gboard" => Gboard(usable),
            "mac" => Mac(usable),
            _ => throw new ArgumentException("形式には gboard または mac を指定してください。")
        };
        // Words that differ only by part of speech become one entry, because neither format has that column.
        return (contents, usable.Length, words.Select(word => (word.Reading, word.Surface)).Distinct().Count() - usable.Length);
    }

    private static byte[] Gboard(IEnumerable<(string Reading, string Surface)> words)
    {
        var text = new StringBuilder("# Gboard Dictionary version:1\n");
        foreach (var (reading, surface) in words) text.Append(reading).Append('\t').Append(surface).Append("\t\n");
        using var output = new MemoryStream();
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        using (var entry = archive.CreateEntry("dictionary.txt").Open())
        {
            entry.Write(Encoding.UTF8.GetBytes(text.ToString()));
        }
        return output.ToArray();
    }

    private static byte[] Mac(IEnumerable<(string Reading, string Surface)> words)
    {
        var document = new XDocument(
            new XDeclaration("1.0", "UTF-8", null),
            new XDocumentType("plist", "-//Apple//DTD PLIST 1.0//EN", "http://www.apple.com/DTDs/PropertyList-1.0.dtd", null),
            new XElement("plist", new XAttribute("version", "1.0"), new XElement("array", words.Select(word =>
                new XElement("dict", new XElement("key", "phrase"), new XElement("string", word.Surface),
                    new XElement("key", "shortcut"), new XElement("string", word.Reading))))));
        using var output = new MemoryStream();
        using (var writer = new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true)) document.Save(writer);
        return output.ToArray();
    }
}
