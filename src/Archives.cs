using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace TiBackUp
{
    internal static class ArchiveNames
    {
        internal const string DefaultMask = "{name}_{date}_{time}";

        internal static string FileName(Job job, DateTime local)
        {
            string mask = String.IsNullOrWhiteSpace(job.ArchiveMask) ? DefaultMask : job.ArchiveMask.Trim();
            string stem = Regex.Replace(mask, @"\{([^{}]+)\}", token =>
            {
                switch (token.Groups[1].Value)
                {
                    case "name":
                        char[] invalid = Path.GetInvalidFileNameChars();
                        string name = new string(job.Name.Select(c => invalid.Contains(c) || c == '{' || c == '}' ? '_' : c)
                            .Take(24).ToArray()).Trim(' ', '.');
                        return name.Length == 0 ? "backup" : name;
                    case "date": return local.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
                    case "time": return local.ToString("HHmmss", CultureInfo.InvariantCulture);
                    default: throw new ArgumentException("Неизвестный параметр в маске: " + token.Value);
                }
            });
            if (stem.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) stem = stem.Substring(0, stem.Length - 4);
            if (stem.Length > 96 || stem.IndexOfAny(new[] { '{', '}' }) >= 0 || !Backup.SafePart(stem))
                throw new ArgumentException("Маска должна давать допустимое имя файла длиной до 96 символов без расширения.");
            return stem + ".zip";
        }
    }

    internal sealed class BackupCopy
    {
        internal readonly string Path;
        internal readonly DateTime Created;
        internal readonly string Record;

        internal BackupCopy(string path, DateTime created, string record = null)
        {
            Path = path;
            Created = created;
            Record = record;
        }

        public override string ToString()
        {
            return Created.ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss") + "   " +
                (Record != null ? System.IO.Path.GetFileName(Path) :
                    Path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? "ZIP (прежний формат имени)" : "Папка");
        }
    }

    internal static class ArchiveCatalog
    {
        private static string DirectoryFor(Job job)
        {
            return Path.Combine(Store.Root, "Archives", job.Id.ToString("N"));
        }

        internal static string Publish(Job job, string folder, string pending, DateTime created)
        {
            string filename = ArchiveNames.FileName(job, created.ToLocalTime());
            string stem = Path.GetFileNameWithoutExtension(filename);
            string catalog = DirectoryFor(job);
            Directory.CreateDirectory(catalog);
            string stamp = Stamp(pending);
            if (stamp == null) throw new IOException("Временный архив исчез: " + pending);
            for (int version = 1; version <= 9999; version++)
            {
                string name = version == 1 ? filename : stem + "_" +
                    version.ToString(CultureInfo.InvariantCulture) + ".zip";
                string final = Path.Combine(folder, name);
                if (File.Exists(final) || Directory.Exists(final)) continue;
                string record = Path.Combine(catalog, Guid.NewGuid().ToString("N") + ".txt");
                Write(record, final, created, stamp);
                try
                {
                    File.Move(pending, final);
                }
                catch (IOException)
                {
                    File.Delete(record);
                    if (File.Exists(final) || Directory.Exists(final)) continue;
                    throw;
                }
                catch
                {
                    File.Delete(record);
                    throw;
                }
                // FAT and some SMB servers can change file metadata on a rename.
                string finalStamp = Stamp(final);
                if (finalStamp == null) throw new IOException("Готовый архив недоступен: " + final);
                if (finalStamp != stamp) Write(record, final, created, finalStamp);
                return final;
            }
            throw new IOException("Не удалось подобрать свободное имя архива: " + filename);
        }

        private static void Write(string record, string path, DateTime created, string stamp)
        {
            Store.Write(record, stream =>
            {
                using (var writer = new StreamWriter(stream, new UTF8Encoding(false), 1024, true))
                {
                    writer.WriteLine(path);
                    writer.WriteLine(created.ToString("o", CultureInfo.InvariantCulture));
                    writer.WriteLine(stamp);
                }
            });
        }

        internal static IEnumerable<BackupCopy> Read(Job job, string folder)
        {
            string catalog = DirectoryFor(job);
            if (!Directory.Exists(catalog)) yield break;
            foreach (string record in Directory.EnumerateFiles(catalog, "*.txt"))
            {
                string[] fields;
                try { fields = Store.Lines(Store.ReadMarker(record)).ToArray(); }
                catch (FileNotFoundException) { continue; }
                DateTime created;
                if (fields.Length != 3 || !fields[0].EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
                    !String.Equals((Path.GetDirectoryName(fields[0]) ?? "").TrimEnd('\\'), folder.TrimEnd('\\'),
                        StringComparison.OrdinalIgnoreCase) ||
                    !DateTime.TryParseExact(fields[1], "o", CultureInfo.InvariantCulture,
                        DateTimeStyles.RoundtripKind, out created) || Stamp(fields[0]) != fields[2])
                    continue;
                yield return new BackupCopy(fields[0], created, record);
            }
        }

        internal static void Delete(BackupCopy copy)
        {
            string[] fields = Store.Lines(Store.ReadMarker(copy.Record)).ToArray();
            if (fields.Length != 3 || fields[0] != copy.Path || Stamp(copy.Path) != fields[2]) return;
            File.Delete(copy.Path);
            File.Delete(copy.Record);
        }

        private static string Stamp(string path)
        {
            try
            {
                var info = new FileInfo(path);
                if ((info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) return null;
                long length = info.Length;
                return String.Format(CultureInfo.InvariantCulture, "{0}:{1}:{2}:{3}", info.CreationTimeUtc.Ticks,
                    info.LastWriteTimeUtc.Ticks, length, NativePath.ArchiveIdentity(path));
            }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }
    }
}
