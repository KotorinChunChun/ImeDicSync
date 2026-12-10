using System.IO;

namespace ImeSync;

/// <summary>Replaces a file only after the complete new contents are flushed to disk.</summary>
internal static class AtomicFile
{
    public static void Write(string target, Action<Stream> write, bool replaceExisting = false, bool overwrite = true)
    {
        string temp = Path.Combine(Path.GetDirectoryName(target)!, "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                write(stream);
                stream.Flush(flushToDisk: true);
            }
            if (replaceExisting)
            {
                File.Replace(temp, target, null);
            }
            else
            {
                File.Move(temp, target, overwrite);
            }
        }
        finally
        {
            File.Delete(temp);
        }
    }

    public static void WriteAllBytes(string target, byte[] data, bool replaceExisting = false, bool overwrite = true) =>
        Write(target, stream => stream.Write(data), replaceExisting, overwrite);
}
