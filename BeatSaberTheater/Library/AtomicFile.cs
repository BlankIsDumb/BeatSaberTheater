using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace BeatSaberTheater.Library;

internal static class AtomicFile
{
    private static readonly UTF8Encoding Utf8 = new(false);

    internal static int TempPathLength(string directory) =>
        Path.Combine(Path.GetFullPath(directory), ".tmp-12345678").Length;

    public static void WriteAllText(string path, string text)
    {
        path = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory, ".tmp-" + Guid.NewGuid().ToString("N").Substring(0, 8));
        try
        {
            File.WriteAllText(temp, text, Utf8);
            if (File.Exists(path)) File.Replace(temp, path, null);
            else File.Move(temp, path);
        }
        catch
        {
            try { File.Delete(temp); }
            catch (Exception cleanupError) { Plugin._log.Warn(cleanupError); }
            throw;
        }
    }

    public static string Sha256Hex(byte[] bytes)
    {
        using var sha = SHA256.Create();
        return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
    }
}
