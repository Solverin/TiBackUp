using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Xml.Serialization;

namespace TiBackUp
{
    public enum RepeatUnit { Legacy, Days, Weeks, Months }
    internal enum JobRunState { None, Running, Success, Error }

    public sealed class Job
    {
        public Guid Id = Guid.NewGuid();
        public string Name = "";
        public string Sources = "";
        public string Destination = "";
        public string Exclude = "";
        public string ArchiveMask = ArchiveNames.DefaultMask;
        public bool Recursive = true;
        public bool Zip = true;
        public bool Verify = true;
        public bool CopyOpenFiles = true;
        public CompressionLevel Compression = CompressionLevel.Optimal;
        public bool DeleteSources;
        public Guid NetworkKey;
        public int Keep = 7;
        public bool Enabled;
        // Retained for reading jobs saved by older versions.
        public int Days = 127;
        public RepeatUnit Repeat = RepeatUnit.Legacy;
        public int Every = 1;
        public DateTime StartDate = DateTime.Today;
        public string At = "02:00";
        public DateTime ScheduleSince = DateTime.UtcNow;

        public override string ToString() { return Name; }

        internal void Validate()
        {
            if (Id == Guid.Empty || String.IsNullOrWhiteSpace(Name))
                throw new ArgumentException("Укажите название задания.");
            if (!Store.SourceLines(Sources).Any())
                throw new ArgumentException("Укажите хотя бы один источник.");
            foreach (string source in Store.SourceLines(Sources)) Source.Parse(source);
            Store.Absolute(Destination);
            ArchiveNames.FileName(this, DateTime.Now);
            if (!Enum.IsDefined(typeof(CompressionLevel), Compression))
                throw new ArgumentException("Недопустимый уровень сжатия.");
            if (DeleteSources && !Verify)
                throw new ArgumentException("Удаление исходников требует проверки копии.");
            if (Keep < 0 || Keep > 9999 || !ValidSchedule())
                throw new ArgumentException("Проверьте периодичность и количество копий.");
            TimeSpan time;
            if (!TryTime(out time))
                throw new ArgumentException("Время запуска вводится в формате ЧЧ:ММ.");
        }

        internal bool TryTime(out TimeSpan value)
        {
            value = TimeSpan.Zero;
            if (At == null || At.Length != 5 || At[2] != ':' ||
                At[0] < '0' || At[0] > '9' || At[1] < '0' || At[1] > '9' ||
                At[3] < '0' || At[3] > '9' || At[4] < '0' || At[4] > '9') return false;
            int hours = (At[0] - '0') * 10 + At[1] - '0';
            int minutes = (At[3] - '0') * 10 + At[4] - '0';
            if (hours > 23 || minutes > 59) return false;
            value = new TimeSpan(hours, minutes, 0);
            return true;
        }

        private bool ValidSchedule()
        {
            return Repeat == RepeatUnit.Legacy ? Days >= 1 && Days <= 127 :
                Enum.IsDefined(typeof(RepeatUnit), Repeat) && Every >= 1 && Every <= 999 && StartDate.Year >= 1753;
        }

        internal bool IsScheduledDate(DateTime date)
        {
            date = date.Date;
            if (!ValidSchedule()) return false;
            if (Repeat == RepeatUnit.Legacy)
                return (Days & (1 << (((int)date.DayOfWeek + 6) % 7))) != 0;
            DateTime anchor = StartDate.Date;
            if (date < anchor) return false;
            int elapsed = (date - anchor).Days;
            if (Repeat == RepeatUnit.Days) return elapsed % Every == 0;
            if (Repeat == RepeatUnit.Weeks) return elapsed % (7 * Every) == 0;
            int months = (date.Year - anchor.Year) * 12 + date.Month - anchor.Month;
            return months % Every == 0 && date.Day == Math.Min(anchor.Day, DateTime.DaysInMonth(date.Year, date.Month));
        }

        internal DateTime? Due(DateTime now, DateTime last)
        {
            TimeSpan at;
            if (!Enabled || !TryTime(out at) || !IsScheduledDate(now))
                return null;
            DateTime slot = now.Date.Add(at);
            if (now < slot || now >= slot.AddMinutes(1)) return null;
            // Subtract elapsed seconds from the actual UTC clock, including at a DST transition.
            DateTime utc = now.ToUniversalTime().Subtract(now - slot);
            return utc >= ScheduleSince && utc > last && (last < ScheduleSince || last == DateTime.MinValue ||
                last.ToLocalTime().Date != slot.Date) ? (DateTime?)utc : null;
        }
    }

    internal static class Store
    {
        internal const string ServiceName = "TiBackUp";
        internal static readonly string Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "TiBackUp");
        internal static readonly string Jobs = Path.Combine(Root, "Jobs");
        internal static readonly string Runs = Path.Combine(Root, "Runs");
        internal static readonly string Queue = Path.Combine(Root, "Queue");
        internal static readonly string LogPath = Path.Combine(Root, "backup.log");
        private static readonly XmlSerializer Serializer = new XmlSerializer(typeof(Job));
        private static readonly object LogLock = new object();

        internal static IEnumerable<string> Lines(string value)
        {
            return (value ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim()).Where(s => s.Length != 0);
        }

        internal static IEnumerable<string> SourceLines(string value)
        {
            // Older editors could save adjacent DOS paths with their separator missing.
            return Lines(value).SelectMany(line => System.Text.RegularExpressions.Regex.Split(
                line, @"(?<=.)(?=[A-Za-z]:\\)")).Select(path => path.Trim());
        }

        internal static string Absolute(string path)
        {
            if (String.IsNullOrWhiteSpace(path) ||
                !(path.StartsWith(@"\\", StringComparison.Ordinal) ||
                (path.Length >= 3 && Char.IsLetter(path[0]) && path[1] == ':' && path[2] == '\\')) ||
                path.StartsWith(@"\\?\", StringComparison.Ordinal) ||
                path.StartsWith(@"\\.\", StringComparison.Ordinal) || path.IndexOf(':', 2) >= 0)
                throw new ArgumentException("Требуется полный путь к файлу или папке: " + path);
            string full = Path.GetFullPath(path);
            string root = Path.GetPathRoot(full);
            return full.Length > root.Length ? full.TrimEnd('\\') : full;
        }

        internal static bool Within(string folder, string path)
        {
            string prefix = folder.TrimEnd('\\') + "\\";
            return (path.TrimEnd('\\') + "\\").StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }

        internal static string JobFile(Guid id) { return Path.Combine(Jobs, id.ToString("N") + ".xml"); }
        internal static string Marker(string directory, Guid id) { return Path.Combine(directory, id.ToString("N")); }

        internal static string JobStateFile(Guid id) { return Marker(Runs, id) + ".status"; }

        internal static JobRunState ReadJobState(string path)
        {
            switch (ReadMarker(path))
            {
                case "Running": return JobRunState.Running;
                case "Success": return JobRunState.Success;
                case "Error": return JobRunState.Error;
                default: return JobRunState.None;
            }
        }

        internal static void WriteJobState(string path, JobRunState state)
        {
            Write(path, stream =>
            {
                byte[] bytes = System.Text.Encoding.UTF8.GetBytes(state.ToString());
                stream.Write(bytes, 0, bytes.Length);
            });
        }

        internal static Job Load(string path)
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            using (var reader = System.Xml.XmlReader.Create(stream, new System.Xml.XmlReaderSettings
                { DtdProcessing = System.Xml.DtdProcessing.Prohibit, XmlResolver = null }))
                return (Job)Serializer.Deserialize(reader);
        }

        internal static void Save(Job job)
        {
            job.Sources = String.Join(Environment.NewLine, SourceLines(job.Sources));
            job.Validate();
            Write(JobFile(job.Id), stream =>
            {
                using (var writer = System.Xml.XmlWriter.Create(stream, new System.Xml.XmlWriterSettings
                    { Indent = true, NewLineHandling = System.Xml.NewLineHandling.Entitize }))
                    Serializer.Serialize(writer, job);
            });
        }

        internal static void Write(string path, Action<Stream> write)
        {
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew))
                {
                    write(stream);
                    stream.Flush(true);
                }
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
            }
            finally { File.Delete(temporary); }
        }

        internal static string ReadMarker(string path)
        {
            try
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                using (var reader = new StreamReader(stream)) return reader.ReadToEnd();
            }
            catch (FileNotFoundException) { return ""; }
        }

        private static FileStream OpenLog()
        {
            for (int attempt = 0; ; attempt++)
                try { return new FileStream(LogPath, FileMode.Append, FileAccess.Write, FileShare.Read); }
                catch (IOException) { if (attempt >= 20) throw; Thread.Sleep(25); }
        }

        internal static void Log(Job job, string message)
        {
            Log("[job:" + job.Id.ToString("N") + "] " + job.Name + message);
        }

        internal static string FilterLog(string contents, Guid? id)
        {
            var output = new System.Text.StringBuilder();
            foreach (string line in contents.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
            {
                int position = line.IndexOf("  [job:", StringComparison.Ordinal);
                Guid logged;
                if (position >= 0 && position + 40 < line.Length && line[position + 39] == ']' &&
                    Guid.TryParseExact(line.Substring(position + 7, 32), "N", out logged))
                {
                    if (!id.HasValue || logged == id.Value)
                        output.AppendLine(line.Remove(position + 2, 39));
                }
                else if (!id.HasValue) output.AppendLine(line);
            }
            return output.ToString();
        }

        internal static void Log(string message)
        {
            try
            {
                lock (LogLock)
                using (var stream = OpenLog())
                using (var writer = new StreamWriter(stream))
                    writer.WriteLine("{0:yyyy-MM-dd HH:mm:ss zzz}  {1}", DateTimeOffset.Now,
                        message.Replace('\r', ' ').Replace('\n', ' '));
            }
            catch (IOException error) { System.Diagnostics.Trace.WriteLine(error); }
            catch (UnauthorizedAccessException error) { System.Diagnostics.Trace.WriteLine(error); }
        }
    }

    internal sealed class Source
    {
        internal string Base, Mask;
        internal static Source Parse(string value)
        {
            int split = value.LastIndexOf('\\');
            if (split >= 0 && value.Substring(split + 1).IndexOfAny(new[] { '*', '?' }) >= 0)
                return new Source { Base = Store.Absolute(value.Substring(0, split + 1)), Mask = value.Substring(split + 1) };
            return new Source { Base = Store.Absolute(value) };
        }
    }

    internal static class Backup
    {
        private static readonly System.Text.RegularExpressions.Regex SnapshotName =
            new System.Text.RegularExpressions.Regex(@"^\d{8}T\d{13}Z_[a-f0-9]{32}(\.zip)?$",
                System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        internal static void PlainPath(string path)
        {
            for (string current = path; !String.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
            {
                try { NoLink(current, Attributes(current)); }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
            }
        }

        private static FileAttributes Attributes(string path)
        {
            if (path.StartsWith(@"\\", StringComparison.Ordinal) &&
                String.Equals(path.TrimEnd('\\'), Path.GetPathRoot(path).TrimEnd('\\'),
                    StringComparison.OrdinalIgnoreCase))
                return NativePath.ShareAttributes(path);
            return File.GetAttributes(path);
        }

        private static void NoLink(string path, FileAttributes attributes)
        {
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Путь содержит точку повторной обработки: " + path);
        }

        internal static string JobFolder(Job job)
        {
            return Path.Combine(Store.Absolute(job.Destination), "TiBackUp-" + job.Id.ToString("N"));
        }

        internal static IEnumerable<BackupCopy> Copies(Job job)
        {
            string destination = Store.Absolute(job.Destination);
            PlainPath(destination);
            return ArchiveCatalog.Read(job, destination).Concat(LegacyCopies(JobFolder(job)))
                .Concat(LegacyCopies(Path.Combine(destination, "TihiyBackup-" + job.Id.ToString("N"))))
                .OrderByDescending(copy => copy.Created).ThenBy(copy => copy.Path, StringComparer.OrdinalIgnoreCase);
        }

        private static IEnumerable<BackupCopy> LegacyCopies(string folder)
        {
            PlainPath(folder);
            if (!Directory.Exists(folder)) yield break;
            foreach (string path in Directory.EnumerateFileSystemEntries(folder))
            {
                string leaf = Path.GetFileName(path);
                DateTime created;
                if (SnapshotName.IsMatch(leaf) && DateTime.TryParseExact(leaf.Substring(0, 23),
                    "yyyyMMdd'T'HHmmssfffffff'Z'", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out created) &&
                    (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0)
                    yield return new BackupCopy(path, created);
            }
        }

        internal static string Run(Job job, CancellationToken token)
        {
            job.Validate();
            using (var access = NetworkAccess.Open(job))
            using (access.Use(job.Destination, NetworkRole.Destination))
                return RunConnected(job, token, access);
        }

        private static string RunConnected(Job job, CancellationToken token, NetworkAccess access)
        {
            string folder = Store.Absolute(job.Destination);
            string resolvedFolder = NativePath.ResolveExistingAncestor(folder);
            var sources = Store.SourceLines(job.Sources).Select(Source.Parse).ToList();
            foreach (Source source in sources)
            using (access.Use(source.Base, NetworkRole.Source))
            {
                PlainPath(source.Base);
                string resolvedSource = NativePath.ResolveExistingAncestor(source.Base);
                if (Store.Within(source.Base, folder) || Store.Within(resolvedSource, resolvedFolder) ||
                    (!job.Zip && (Store.Within(folder, source.Base) || Store.Within(resolvedFolder, resolvedSource))))
                    throw new IOException("Папка копий пересекается с источником: " + source.Base);
            }
            PlainPath(folder);
            Directory.CreateDirectory(folder);
            DateTime created = DateTime.UtcNow;
            string id = Guid.NewGuid().ToString("N");
            string final = null;
            string pending = Path.Combine(folder, ".tb-" + id + (job.Zip ? ".tmp" : ".partial"));
            bool ownsPending = false;
            string[] exclusions = Store.Lines(job.Exclude.Replace(';', '\n')).ToArray();
            var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var captured = job.DeleteSources ? new List<CapturedFile>() : null;
            try
            {
                if (job.Zip)
                {
                    using (var file = new FileStream(pending, FileMode.CreateNew))
                    {
                        ownsPending = true;
                        using (var archive = new ZipArchive(file, ZipArchiveMode.Create, true))
                        using (var shadows = job.CopyOpenFiles ? new ShadowCopies() : null)
                            Fill(job, sources, exclusions, token, pending, archive, hashes, shadows, captured, access);
                        file.Flush(true);
                    }
                    if (job.Verify) VerifyZip(pending, new Dictionary<string, string>(hashes, StringComparer.OrdinalIgnoreCase), token);
                    token.ThrowIfCancellationRequested();
                    final = ArchiveCatalog.Publish(job, folder, pending, created);
                }
                else
                {
                    Directory.CreateDirectory(pending);
                    ownsPending = true;
                    using (var shadows = job.CopyOpenFiles ? new ShadowCopies() : null)
                        Fill(job, sources, exclusions, token, pending, null, hashes, shadows, captured, access);
                    token.ThrowIfCancellationRequested();
                    final = ArchiveCatalog.Publish(job, folder, pending, created);
                }
            }
            finally
            {
                if (ownsPending && (File.Exists(pending) || Directory.Exists(pending))) RemoveTree(pending);
            }
            if (captured != null)
                DeleteArchivedSources(job, final, captured, hashes, token, access);
            if (job.Keep > 0)
            {
                try
                {
                    // Always keep the copy just created, even if the system clock moved backwards.
                    foreach (BackupCopy old in Copies(job).Where(x =>
                        !String.Equals(x.Path, final, StringComparison.OrdinalIgnoreCase)).Skip(job.Keep - 1).ToArray())
                    {
                        if (old.Record == null) RemoveTree(old.Path);
                        else if (!ArchiveCatalog.Delete(old)) continue;
                        Store.Log(job, " — удалена старая копия: " + old.Path);
                    }
                }
                catch (Exception error) { Store.Log(job, " — очистка старых копий: " + error.Message); }
            }
            return final;
        }

        private sealed class CapturedFile
        {
            internal string Path, Relative;
            internal DateTime Modified;
        }

        // Hold the final archive open against modification/deletion during cleanup.
        // Delete only the exact live file handle whose content matches the verified archive.
        private static void DeleteArchivedSources(Job job, string final, List<CapturedFile> captured,
            Dictionary<string, string> hashes, CancellationToken token, NetworkAccess access)
        {
            using (var file = job.Zip ? new FileStream(final, FileMode.Open, FileAccess.Read, FileShare.Read) : null)
            {
                if (job.Zip) VerifyZip(file, new Dictionary<string, string>(hashes, StringComparer.OrdinalIgnoreCase), token);
                else
                    foreach (var item in captured)
                        using (var copy = OpenVerifiedCopy(final, item.Relative, hashes[item.Relative], token)) { }
                var unique = captured.GroupBy(x => x.Path, StringComparer.OrdinalIgnoreCase).ToArray();
                foreach (var group in unique)
                {
                    CapturedFile first = group.First();
                    if (group.Any(x => x.Modified != first.Modified || hashes[x.Relative] != hashes[first.Relative]))
                        throw new IOException("Исходник изменился между копированиями: " + first.Path);
                }
                var failures = new List<string>();
                foreach (var group in unique)
                {
                    token.ThrowIfCancellationRequested();
                    CapturedFile source = group.First();
                    try
                    {
                        using (var copy = job.Zip ? null : OpenVerifiedCopy(final, source.Relative, hashes[source.Relative], token))
                        using (access.Use(source.Path, NetworkRole.Source))
                        {
                            PlainPath(source.Path);
                            NativePath.DeleteVerifiedFile(source.Path, source.Modified, stream =>
                                Hash(stream, token) == hashes[source.Relative], token);
                        }
                        Store.Log(job, " — удалён исходник: " + source.Path);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception error)
                    {
                        failures.Add(source.Path + ": " + error.Message);
                        Store.Log(job, " — исходник сохранён: " + failures[failures.Count - 1]);
                    }
                }
                if (failures.Count != 0)
                    throw new IOException("Копия сохранена: " + final + ". Не удалено файлов: " + failures.Count + ". Подробности в журнале.");
            }
        }

        private static FileStream OpenVerifiedCopy(string folder, string relative, string expected, CancellationToken token)
        {
            string target = Path.Combine(folder, relative.Replace('/', '\\'));
            PlainPath(target);
            var input = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read);
            try
            {
                if (Hash(input, token) != expected) throw new IOException("Ошибка проверки копии: " + target);
                return input;
            }
            catch { input.Dispose(); throw; }
        }

        private static void Fill(Job job, IList<Source> sources, string[] exclusions, CancellationToken token,
            string pending, ZipArchive archive, Dictionary<string, string> hashes, ShadowCopies shadows,
            List<CapturedFile> captured, NetworkAccess access)
        {
            for (int i = 0; i < sources.Count; i++)
            {
                Source source = sources[i];
                token.ThrowIfCancellationRequested();
                using (access.Use(source.Base, NetworkRole.Source))
                {
                    string shadow = shadows == null ? null : shadows.Map(source.Base);
                    FileAttributes attr = shadow == null ? Attributes(source.Base) : ShadowFile.Attributes(shadow);
                    string leaf = Path.GetFileName(source.Base.TrimEnd('\\'));
                    string label = (i + 1).ToString("D2", CultureInfo.InvariantCulture) + "-" +
                        (String.IsNullOrEmpty(leaf) || leaf.EndsWith(":") ? "disk" : leaf);
                    bool directory = (attr & FileAttributes.Directory) != 0;
                    int matched = Add(source.Base, shadow, directory ? label : label + "/" + leaf, attr, source.Mask, job,
                        exclusions, token, pending, archive, hashes, true, captured, access);
                    if (source.Mask != null && matched == 0)
                        throw new IOException("Не найдено файлов по маске: " + source.Base + source.Mask);
                }
            }
        }

        private static int Add(string path, string shadow, string relative, FileAttributes attr, string mask, Job job,
            string[] exclusions, CancellationToken token, string pending, ZipArchive archive,
            Dictionary<string, string> hashes, bool root, List<CapturedFile> captured, NetworkAccess access)
        {
            token.ThrowIfCancellationRequested();
            string leaf = Path.GetFileName(path.TrimEnd('\\'));
            if (exclusions.Any(m => Match(m, leaf) || Match(m, path))) return 0;
            NoLink(path, attr);
            if ((attr & FileAttributes.Directory) != 0)
            {
                if (!root && !job.Recursive) return 0;
                if (archive != null) archive.CreateEntry(relative + "/");
                else
                    using (access.Use(pending, NetworkRole.Destination))
                        Directory.CreateDirectory(Path.Combine(pending, relative.Replace('/', '\\')));
                int matched = 0;
                var children = shadow == null ? Directory.EnumerateFileSystemEntries(path).Select(Path.GetFileName)
                    : ShadowFile.Names(shadow);
                foreach (string name in children)
                {
                    string child = Path.Combine(path, name);
                    string shadowChild = shadow == null ? null : shadow.TrimEnd('\\') + "\\" + name;
                    FileAttributes childAttributes = shadowChild == null ? File.GetAttributes(child) :
                        ShadowFile.Attributes(shadowChild);
                    matched += Add(child, shadowChild, relative + "/" + name, childAttributes,
                        mask, job, exclusions, token, pending, archive, hashes, false, captured, access);
                }
                return matched;
            }
            if (mask != null && !Match(mask, leaf)) return 0;
            DateTime modified = shadow == null ? File.GetLastWriteTimeUtc(path) : ShadowFile.Modified(shadow);
            string target = Path.Combine(pending, relative.Replace('/', '\\'));
            if (archive != null)
            {
                var entry = archive.CreateEntry(relative, job.Compression);
                DateTime local = modified.ToLocalTime();
                if (local.Year >= 1980 && local.Year <= 2107) entry.LastWriteTime = new DateTimeOffset(local);
                using (Stream output = entry.Open())
                    hashes.Add(relative, CopyFile(path, shadow, output, job, token));
            }
            else
            {
                string expected;
                using (var destination = OpenOutput(target, access, NetworkRole.Destination))
                {
                    expected = CopyFile(path, shadow, destination, job, token);
                    destination.Flush(true);
                }
                using (access.Use(target, NetworkRole.Destination))
                {
                    if (job.Verify)
                        using (var input = File.OpenRead(target))
                            if (Hash(input, token) != expected) throw new IOException("Ошибка проверки: " + target);
                    File.SetLastWriteTimeUtc(target, modified);
                }
                if (captured != null) hashes.Add(relative, expected);
            }
            if (shadow == null && File.GetLastWriteTimeUtc(path) != modified)
                throw new IOException("Исходный файл изменился при копировании: " + path);
            if (captured != null)
                captured.Add(new CapturedFile { Path = path, Relative = relative, Modified = modified });
            return 1;
        }

        private static bool Match(string mask, string name)
        {
            if (mask == "*.*") return true;
            string pattern = "^" + System.Text.RegularExpressions.Regex.Escape(mask)
                .Replace(@"\*", ".*").Replace(@"\?", ".") + "$";
            return System.Text.RegularExpressions.Regex.IsMatch(name, pattern,
                System.Text.RegularExpressions.RegexOptions.IgnoreCase |
                System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        }

        private static FileStream OpenOutput(string path, NetworkAccess access, NetworkRole role)
        {
            using (access.Use(path, role))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                return new FileStream(path, FileMode.CreateNew);
            }
        }

        private static string CopyFile(string path, string shadow, Stream output, Job job, CancellationToken token)
        {
            if (shadow != null)
                using (Stream input = ShadowFile.Open(shadow))
                    return Transfer(input, output, job.Verify, token);
            try
            {
                FileShare sharing = job.CopyOpenFiles ? FileShare.ReadWrite | FileShare.Delete : FileShare.Read;
                using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, sharing))
                {
                    long size = input.Length;
                    string hash = Transfer(input, output, job.Verify, token);
                    if (input.Position != size || input.Length != size)
                        throw new IOException("Исходный файл изменил размер: " + path);
                    return hash;
                }
            }
            catch (IOException error)
            {
                int code = error.HResult & 0xFFFF;
                if (job.CopyOpenFiles && (code == 32 || code == 33))
                    throw new IOException("Сетевой файл заблокирован для чтения: " + path, error);
                throw;
            }
        }

        private static string Hash(Stream input, CancellationToken token) { return Transfer(input, Stream.Null, true, token); }

        private static string Transfer(Stream input, Stream output, bool hash, CancellationToken token)
        {
            var buffer = new byte[128 * 1024];
            using (SHA256 sha = hash ? SHA256.Create() : null)
            {
                int read;
                while ((read = input.Read(buffer, 0, buffer.Length)) != 0)
                {
                    token.ThrowIfCancellationRequested();
                    output.Write(buffer, 0, read);
                    if (sha != null) sha.TransformBlock(buffer, 0, read, buffer, 0);
                }
                if (sha == null) return "";
                sha.TransformFinalBlock(buffer, 0, 0);
                return Convert.ToBase64String(sha.Hash);
            }
        }

        private static void VerifyZip(string path, Dictionary<string, string> hashes, CancellationToken token)
        {
            using (var stream = File.OpenRead(path)) VerifyZip(stream, hashes, token);
        }

        private static void VerifyZip(Stream stream, Dictionary<string, string> hashes, CancellationToken token)
        {
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Read, true))
            {
                foreach (ZipArchiveEntry entry in zip.Entries.Where(e => !e.FullName.EndsWith("/")))
                    using (Stream input = entry.Open())
                    {
                        string expected;
                        if (!hashes.TryGetValue(entry.FullName, out expected) || Hash(input, token) != expected)
                            throw new IOException("Ошибка проверки ZIP: " + entry.FullName);
                        hashes.Remove(entry.FullName);
                    }
            }
            if (hashes.Count != 0) throw new IOException("В архиве отсутствуют файлы.");
        }

        internal static string Restore(string snapshot, string destination, NetworkAccess access)
        {
            NetworkRole targetRole = String.Equals(NetworkAccess.ShareFor(snapshot), NetworkAccess.ShareFor(destination),
                StringComparison.OrdinalIgnoreCase) ? NetworkRole.Destination : NetworkRole.Source;
            using (access.Use(destination, targetRole))
                return RestoreConnected(snapshot, destination, access, targetRole);
        }

        private static string RestoreConnected(string snapshot, string destination, NetworkAccess access, NetworkRole targetRole)
        {
            PlainPath(destination);
            bool isFolder;
            string resolvedSnapshot;
            using (access.Use(snapshot, NetworkRole.Destination))
            {
                PlainPath(snapshot);
                isFolder = Directory.Exists(snapshot);
                resolvedSnapshot = isFolder ? NativePath.ResolveExistingAncestor(snapshot) : null;
            }
            if (isFolder && Store.Within(resolvedSnapshot, NativePath.ResolveExistingAncestor(destination)))
                throw new IOException("Выберите папку восстановления за пределами выбранной копии.");
            string output = Store.Absolute(destination);
            Directory.CreateDirectory(output);
            string pending = Path.Combine(output, ".tb-restore-" + Guid.NewGuid().ToString("N") + ".partial");
            Directory.CreateDirectory(pending);
            try
            {
                if (isFolder)
                {
                    using (access.Use(snapshot, NetworkRole.Destination))
                        RestoreFolder(snapshot, pending, true, access, targetRole);
                }
                else
                {
                    ZipArchive archive;
                    using (access.Use(snapshot, NetworkRole.Destination))
                        archive = ZipFile.OpenRead(snapshot);
                    using (var zip = archive)
                    {
                        foreach (ZipArchiveEntry entry in zip.Entries)
                        {
                            string name = entry.FullName.Replace('\\', '/');
                            string[] parts = name.TrimEnd('/').Split('/');
                            if (parts.Any(p => !SafePart(p)))
                                throw new InvalidDataException("Небезопасный путь в архиве: " + name);
                            string target = parts.Aggregate(pending, Path.Combine);
                            if (name.EndsWith("/")) Directory.CreateDirectory(target);
                            else
                            {
                                Directory.CreateDirectory(Path.GetDirectoryName(target));
                                entry.ExtractToFile(target, false);
                            }
                        }
                    }
                }
                string[] entries = Directory.GetFileSystemEntries(pending);
                foreach (string entry in entries)
                {
                    string target = Path.Combine(output, Path.GetFileName(entry));
                    PlainPath(target);
                    if (File.Exists(target) || Directory.Exists(target))
                        throw new IOException("В папке восстановления уже есть: " + target + ". Выберите другую папку.");
                }
                foreach (string entry in entries)
                {
                    string target = Path.Combine(output, Path.GetFileName(entry));
                    PlainPath(output);
                    if (Directory.Exists(entry)) Directory.Move(entry, target);
                    else File.Move(entry, target);
                }
                return output;
            }
            finally { if (Directory.Exists(pending)) RemoveTree(pending); }
        }

        internal static bool SafePart(string value)
        {
            if (String.IsNullOrEmpty(value) || value.EndsWith(".") || value.EndsWith(" ") ||
                value.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                return false;
            string baseName = value.Split('.')[0].TrimEnd().ToUpperInvariant();
            if (new[] { "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$" }.Contains(baseName)) return false;
            return !(baseName.Length == 4 && (baseName.StartsWith("COM") || baseName.StartsWith("LPT")) &&
                "0123456789¹²³".Contains(baseName[3]));
        }

        private static void RestoreFolder(string source, string output, bool root, NetworkAccess access, NetworkRole targetRole)
        {
            foreach (string entry in Directory.EnumerateFileSystemEntries(source))
            {
                if (root && Path.GetFileName(entry) == ArchiveCatalog.FolderMarker && ArchiveCatalog.IsCopyMarker(entry, source)) continue;
                FileAttributes attr = File.GetAttributes(entry);
                NoLink(entry, attr);
                string target = Path.Combine(output, Path.GetFileName(entry));
                if ((attr & FileAttributes.Directory) != 0)
                {
                    using (access.Use(target, targetRole)) Directory.CreateDirectory(target);
                    RestoreFolder(entry, target, false, access, targetRole);
                }
                else
                {
                    using (var input = File.OpenRead(entry))
                    using (var copy = OpenOutput(target, access, targetRole)) input.CopyTo(copy);
                    DateTime modified = File.GetLastWriteTimeUtc(entry);
                    using (access.Use(target, targetRole)) File.SetLastWriteTimeUtc(target, modified);
                }
            }
        }

        internal static void RemoveTree(string path)
        {
            FileAttributes attr = File.GetAttributes(path);
            if ((attr & FileAttributes.Directory) != 0)
            {
                if ((attr & FileAttributes.ReparsePoint) == 0)
                    foreach (string child in Directory.EnumerateFileSystemEntries(path)) RemoveTree(child);
                Directory.Delete(path, false);
            }
            else File.Delete(path);
        }
    }
}
