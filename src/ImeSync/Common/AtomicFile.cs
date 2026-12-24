using System.IO;

namespace ImeSync;

/// <summary>Replaces a file only after the complete new contents are flushed to disk.</summary>
internal static class AtomicFile
{
    public static void Write(string target, Action<Stream> write, bool replaceExisting = false, bool overwrite = true,
        Action<Stream>? verify = null)
    {
        string temp = Path.Combine(Path.GetDirectoryName(target)!, "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            var access = verify is null ? FileAccess.Write : FileAccess.ReadWrite;
            using (var stream = new FileStream(temp, FileMode.CreateNew, access, FileShare.None))
            {
                write(stream);
                stream.Flush(flushToDisk: true);
                if (verify is not null)
                {
                    stream.Position = 0;
                    verify(stream);
                }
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
