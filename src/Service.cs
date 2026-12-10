using System;
using System.ComponentModel;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace TiBackUp
{
    internal static class NativePath
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct FileInformation
        {
            public FileAttributes Attributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME Created, Accessed, Written;
            public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string path, uint access, uint sharing,
            IntPtr security, uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path,
            uint capacity, uint flags);
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation info);

        private static SafeFileHandle Open(string path)
        {
            if (path.StartsWith(@"\\", StringComparison.Ordinal)) path = path.TrimEnd('\\');
            return CreateFile(path, 0, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int informationClass,
            ref byte information, uint size);

        internal static void DeleteVerifiedFile(string path, DateTime modified, Func<Stream, bool> matches,
            CancellationToken token)
        {
            // Read + DELETE, share read only, do not follow a final-component reparse point.
            using (SafeFileHandle handle = CreateFile(path, 0x80010000u, 1, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero))
            {
                if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
                FileInformation info;
                if (!GetFileInformationByHandle(handle, out info))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                if ((info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.ReadOnly)) != 0 ||
                    info.Links != 1)
                    throw new IOException("Защищённый файл, ссылка или файл только для чтения.");
                long ticks = ((long)(uint)info.Written.dwHighDateTime << 32) | (uint)info.Written.dwLowDateTime;
                if (DateTime.FromFileTimeUtc(ticks) != modified)
                    throw new IOException("Время изменения исходника отличается от копии.");
                var actual = new StringBuilder(32768);
                uint length = GetFinalPathNameByHandle(handle, actual, (uint)actual.Capacity, 0);
                if (length == 0 || length >= actual.Capacity)
                    throw new IOException("Не удалось проверить действительный путь.");
                string resolved = actual.ToString();
                if (resolved.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) resolved = @"\\" + resolved.Substring(8);
                else if (resolved.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase)) resolved = resolved.Substring(4);
                if (!String.Equals(resolved, path, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Действительный путь отличается от исходного.");
                using (var stream = new FileStream(handle, FileAccess.Read))
                {
                    if (!matches(stream)) throw new IOException("Содержимое исходника изменилось после копирования.");
                    token.ThrowIfCancellationRequested();
                    byte delete = 1;
                    if (!SetFileInformationByHandle(handle, 4, ref delete, 1))
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                }
            }
        }

        internal static FileAttributes ShareAttributes(string path)
        {
            using (SafeFileHandle handle = Open(path))
            {
                FileInformation information;
                if (!handle.IsInvalid && GetFileInformationByHandle(handle, out information))
                    return information.Attributes;
                throw new IOException("Сетевой ресурс недоступен: " + path,
                    new Win32Exception(Marshal.GetLastWin32Error()));
            }
        }

        internal static string ArchiveIdentity(string path)
        {
            // Some SMB servers report an index that changes when the share reconnects.
            if (path.StartsWith(@"\\", StringComparison.Ordinal)) return "";
            using (SafeFileHandle handle = Open(path))
            {
                FileInformation info;
                if (handle.IsInvalid || !GetFileInformationByHandle(handle, out info) ||
                    (info.IndexHigh == 0 && info.IndexLow == 0))
                    return "";
                return String.Format(CultureInfo.InvariantCulture, "{0:x8}{1:x8}{2:x8}",
                    info.Volume, info.IndexHigh, info.IndexLow);
            }
        }

        internal static string ResolveExistingAncestor(string path)
        {
            string tail = "";
            string current = path;
            while (!String.IsNullOrEmpty(current))
            {
                using (SafeFileHandle handle = Open(current))
                {
                    if (!handle.IsInvalid)
                    {
                        var buffer = new StringBuilder(32768);
                        uint count = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, 0);
                        if (count == 0 || count >= buffer.Capacity)
                            throw new IOException("Не удалось определить действительный путь: " + current,
                                new Win32Exception(Marshal.GetLastWin32Error()));
                        string result = buffer.ToString();
                        if (result.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
                            result = @"\\" + result.Substring(8);
                        else if (result.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase))
                            result = result.Substring(4);
                        return Path.Combine(result, tail);
                    }
                    int error = Marshal.GetLastWin32Error();
                    if (error != 2 && error != 3)
                        throw new IOException(current + ": " + new Win32Exception(error).Message);
                }
                tail = Path.Combine(Path.GetFileName(current), tail);
                current = Path.GetDirectoryName(current);
            }
            throw new IOException("Путь недоступен: " + path);
        }
    }

#if SERVICE
    internal sealed class BackupService : ServiceBase
    {
        private CancellationTokenSource stop;
        private Thread scheduler, worker;
        private BlockingCollection<RunRequest> requests;
        private ConcurrentDictionary<Guid, byte> manualPending;

        private sealed class RunRequest
        {
            internal Job Job;
            internal DateTime? Slot;
            internal bool Manual;
        }

        internal BackupService()
        {
            ServiceName = Store.ServiceName;
            CanStop = true;
            CanShutdown = true;
            AutoLog = false;
        }

        protected override void OnStart(string[] args)
        {
            RecoverInterruptedStates();
            stop = new CancellationTokenSource();
            requests = new BlockingCollection<RunRequest>();
            manualPending = new ConcurrentDictionary<Guid, byte>();
            worker = new Thread(() => Work(stop.Token)) { IsBackground = true };
            scheduler = new Thread(() => Schedule(stop.Token)) { IsBackground = true };
            worker.Start();
            scheduler.Start();
        }

        protected override void OnStop()
        {
            stop.Cancel();
            while (!scheduler.Join(1000) || !worker.Join(1000)) RequestAdditionalTime(10000);
            requests.Dispose();
            stop.Dispose();
        }

        protected override void OnShutdown()
        {
            stop.Cancel();
            worker.Join(1500);
        }

        private void Schedule(CancellationToken token)
        {
            Store.Log("Служба запущена.");
            while (!token.IsCancellationRequested)
            {
                try
                {
                    DateTime now = DateTime.Now;
                    foreach (string file in Directory.GetFiles(Store.Jobs, "*.xml"))
                    {
                        token.ThrowIfCancellationRequested();
                        try { Enqueue(Store.Load(file), now); }
                        catch (FileNotFoundException) { }
                        catch (Exception error) { Store.Log(Path.GetFileName(file) + " — " + error.Message); }
                    }
                }
                catch (OperationCanceledException) { break; }
                catch (Exception error) { Store.Log("Расписание — " + error.Message); }
                token.WaitHandle.WaitOne(1000);
            }
        }

        private void Enqueue(Job job, DateTime now)
        {
            string run = Store.Marker(Store.Runs, job.Id);
            DateTime last;
            DateTime.TryParseExact(Store.ReadMarker(run), "o", CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out last);
            DateTime? slot = job.Due(now, last);
            if (slot.HasValue)
            {
                Store.Write(run, stream =>
                {
                    byte[] bytes = Encoding.UTF8.GetBytes(slot.Value.ToString("o", CultureInfo.InvariantCulture));
                    stream.Write(bytes, 0, bytes.Length);
                });
                Store.Log(job, " — поставлено в очередь по расписанию на " +
                    slot.Value.ToLocalTime().ToString("dd.MM.yyyy HH:mm", CultureInfo.InvariantCulture) + ".");
            }
            bool manual = File.Exists(Store.Marker(Store.Queue, job.Id)) && manualPending.TryAdd(job.Id, 0);
            if (manual || slot.HasValue)
                requests.Add(new RunRequest { Job = job, Manual = manual, Slot = slot });
        }

        private void Work(CancellationToken token)
        {
            try
            {
                ShadowCopies.CleanUp();
                while (!token.IsCancellationRequested)
                {
                    RunRequest request;
                    if (requests.TryTake(out request, 500, token)) Process(request, token);
                    NetworkAccess.ProcessTests(token);
                }
            }
            catch (OperationCanceledException) { }
            finally { Store.Log("Служба остановлена."); }
        }

        private void RecoverInterruptedStates()
        {
            foreach (string path in Directory.GetFiles(Store.Runs, "*.status"))
            {
                try
                {
                    if (Store.ReadJobState(path) == JobRunState.Running)
                        Store.WriteJobState(path, JobRunState.Error);
                }
                catch (IOException error) { Store.Log("Состояние задания: " + error.Message); }
                catch (UnauthorizedAccessException error) { Store.Log("Состояние задания: " + error.Message); }
            }
        }

        private void SetState(Guid id, JobRunState state)
        {
            try { Store.WriteJobState(Store.JobStateFile(id), state); }
            catch (IOException error) { Store.Log("Состояние задания: " + error.Message); }
            catch (UnauthorizedAccessException error) { Store.Log("Состояние задания: " + error.Message); }
        }

        private void Process(RunRequest request, CancellationToken token)
        {
            Guid id = request.Job.Id;
            bool finish = true, started = false;
            try
            {
                Job job = Store.Load(Store.JobFile(id));
                if (!request.Manual && (!job.Enabled || job.ScheduleSince != request.Job.ScheduleSince)) return;
                string trigger = request.Slot.HasValue ? " — запуск по расписанию на " +
                    request.Slot.Value.ToLocalTime().ToString("dd.MM.yyyy HH:mm", CultureInfo.InvariantCulture) + "."
                    : " — ручной запуск.";
                started = true;
                SetState(id, JobRunState.Running);
                Store.Log(job, trigger);
                string path = Backup.Run(job, token);
                Store.Log(job, " — готово: " + path);
                SetState(id, JobRunState.Success);
            }
            catch (FileNotFoundException error)
            {
                if (started || File.Exists(Store.JobFile(id)))
                {
                    SetState(id, JobRunState.Error);
                    Store.Log(request.Job, " — ошибка: " + error.Message);
                }
            }
            catch (OperationCanceledException)
            {
                finish = false;
                if (started) SetState(id, JobRunState.Error);
                throw;
            }
            catch (Exception error)
            {
                SetState(id, JobRunState.Error);
                Store.Log(request.Job, " — ошибка: " + error.Message);
            }
            finally
            {
                if (request.Manual)
                {
                    try { if (finish) File.Delete(Store.Marker(Store.Queue, id)); }
                    catch (IOException error) { Store.Log(request.Job, " — очередь: " + error.Message); }
                    catch (UnauthorizedAccessException error) { Store.Log(request.Job, " — очередь: " + error.Message); }
                    byte removed;
                    manualPending.TryRemove(id, out removed);
                }
            }
        }
    }
#endif
}
