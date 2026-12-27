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

            // Keep the temp name short: Linux caps a file name at 255 bytes, and a lecture name that already
            // fits as `.md` must still save. Same directory, so the replace stays on one filesystem.
            string temp = Path.Combine(
                string.IsNullOrEmpty(folder) ? "." : folder,
                ".lct-" + Guid.NewGuid().ToString("N") + ".tmp");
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
