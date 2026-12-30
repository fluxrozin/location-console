namespace LocationConsole.Core;

/// <summary>途中で止まっても壊れない、小さなファイルの読み書き。</summary>
internal static class AtomicFile
{
    /// <summary>ウイルス対策ソフトなどが一時的に開いていることがあるので、少し待って読み直す。</summary>
    public static byte[] Read(string path)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return File.ReadAllBytes(path);
            }
            catch (Exception e) when (attempt < 6 && e is (IOException or UnauthorizedAccessException))
            {
                Thread.Sleep(100);
            }
        }
    }

    public static void Write(string path, Action<Stream> write)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".tmp";
        try
        {
            using (var file = File.Create(temporary))
            {
                write(file);
                file.Flush(flushToDisk: true);
            }

            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
