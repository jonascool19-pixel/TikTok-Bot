using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

internal static class PatchApplier
{
    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            if (args.Length != 2 || args[0] != "--apply-patch") return 2;
            var processId = int.Parse(args[1]);
            var root = AppDomain.CurrentDomain.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
            var patchFile = Path.Combine(Path.GetTempPath(), "TikTokBot-Patch-" + processId + ".zip");
            try
            {
                using (var process = Process.GetProcessById(processId))
                    if (!process.WaitForExit(120000)) throw new TimeoutException("TikTok-Bot wurde nicht beendet.");
            }
            catch (ArgumentException) { }
            Apply(root, patchFile);
            File.Delete(patchFile);
            Process.Start(new ProcessStartInfo(Path.Combine(root, "TikTok-Bot.exe")) { UseShellExecute = true });
            return 0;
        }
        catch (Exception error)
        {
            MessageBox.Show("Das Teilupdate konnte nicht angewendet werden. Bitte starte den Bot neu und verwende das vollständige Setup.\n\n" + error.Message,
                "TikTok-Bot-Update", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }

    private static void Apply(string root, string patchFile)
    {
        var serializer = new JavaScriptSerializer { MaxJsonLength = 1024 * 1024 };
        using (var archive = ZipFile.OpenRead(patchFile))
        {
            var manifestEntry = archive.GetEntry(".patch-manifest.json");
            if (manifestEntry == null) throw new InvalidDataException("Patch-Manifest fehlt.");
            Patch manifest;
            using (var input = new StreamReader(manifestEntry.Open()))
                manifest = serializer.Deserialize<Patch>(input.ReadToEnd());
            if (manifest == null || manifest.files == null || manifest.files.Length > 2000 || manifest.deleted == null || manifest.deleted.Length > 2000)
                throw new InvalidDataException("Patch-Manifest ist ungültig.");

            var stage = Path.Combine(Path.GetTempPath(), "TikTokBot-Patch-Stage-" + Guid.NewGuid().ToString("N"));
            var backup = Path.Combine(stage, "backup");
            var touched = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Directory.CreateDirectory(stage);
            try
            {
                foreach (var file in manifest.files)
                {
                    var relative = SafeRelative(file.path);
                    var entry = archive.GetEntry(relative);
                    if (entry == null || entry.Length != file.size || !ValidDigest(file.digest)) throw new InvalidDataException("Patch-Datei fehlt oder ist ungültig: " + relative);
                    var target = Path.Combine(stage, "files", relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    using (var source = entry.Open())
                    using (var output = File.Create(target)) source.CopyTo(output);
                    if (!Hash(target).Equals(file.digest, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Prüfsumme stimmt nicht: " + relative);
                }

                foreach (var file in manifest.files)
                {
                    var relative = SafeRelative(file.path);
                    var target = Path.Combine(root, relative);
                    var source = Path.Combine(stage, "files", relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    if (File.Exists(target))
                    {
                        var saved = Path.Combine(backup, relative);
                        Directory.CreateDirectory(Path.GetDirectoryName(saved));
                        File.Copy(target, saved, true);
                    }
                    touched.Add(relative);
                    File.Copy(source, target, true);
                }
                foreach (var relativePath in manifest.deleted)
                {
                    var relative = SafeRelative(relativePath);
                    var target = Path.Combine(root, relative);
                    if (!File.Exists(target)) continue;
                    var saved = Path.Combine(backup, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(saved));
                    File.Copy(target, saved, true);
                    touched.Add(relative);
                    File.Delete(target);
                }
            }
            catch
            {
                foreach (var relative in touched)
                {
                    var saved = Path.Combine(backup, relative);
                    var target = Path.Combine(root, relative);
                    if (File.Exists(saved))
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(target));
                        File.Copy(saved, target, true);
                    }
                    else if (File.Exists(target)) File.Delete(target);
                }
                throw;
            }
            finally { try { Directory.Delete(stage, true); } catch { } }
        }
    }

    private static string SafeRelative(string path)
    {
        if (String.IsNullOrWhiteSpace(path) || path.Contains(":") || path.StartsWith("/") || path.StartsWith("\\") ||
            path.Split('/').Any(part => part == ".." || part == "." || part.Length == 0))
            throw new InvalidDataException("Unsicherer Dateipfad im Update.");
        return path.Replace('/', Path.DirectorySeparatorChar);
    }

    private static bool ValidDigest(string digest)
    {
        return digest != null && System.Text.RegularExpressions.Regex.IsMatch(digest, @"\Asha256:[a-fA-F0-9]{64}\z");
    }

    private static string Hash(string file)
    {
        using (var sha = SHA256.Create())
        using (var input = File.OpenRead(file))
            return "sha256:" + BitConverter.ToString(sha.ComputeHash(input)).Replace("-", "");
    }

    private sealed class Patch
    {
        public FileEntry[] files { get; set; }
        public string[] deleted { get; set; }
    }

    private sealed class FileEntry
    {
        public string path { get; set; }
        public long size { get; set; }
        public string digest { get; set; }
    }
}
