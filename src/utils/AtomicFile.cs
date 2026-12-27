using System.IO;
using System.Text;

namespace LiveCaptionsTranslator.utils
{
    // Writes the whole file aside, then replaces the destination, so a crash or a full disk mid-write cannot
    // leave a half-written transcript or notes draft in place of the previous file.
    public static class AtomicFile
    {
        public static async Task WriteAllTextAsync(string path, string contents, Encoding encoding)
        {
            string? folder = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(folder))
                Directory.CreateDirectory(folder);

            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await File.WriteAllTextAsync(temp, contents, encoding);
                File.Move(temp, path, overwrite: true);
            }
            catch
            {
                try
                {
                    if (File.Exists(temp))
                        File.Delete(temp);
                }
                catch (Exception)
                {
                    // The destination is left as it was; the leftover temp file is best-effort cleanup.
                }
                throw;
            }
        }
    }
}
