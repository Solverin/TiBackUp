using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace TiBackUp
{
    internal sealed class ShadowCopies : IDisposable
    {
        private const string Namespace = @"\\.\root\cimv2";
        private const string MarkerPrefix = "vss-";
        private readonly Dictionary<string, string> volumes =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly List<Guid> owned = new List<Guid>();

        internal string Map(string path)
        {
            if (path.StartsWith(@"\\", StringComparison.Ordinal)) return null;
            string root = Path.GetPathRoot(path);
            string device;
            if (!volumes.TryGetValue(root, out device))
            {
                using (var definition = new ManagementClass(Scope(), new ManagementPath("Win32_ShadowCopy"), null))
                using (ManagementBaseObject parameters = definition.GetMethodParameters("Create"))
                {
                    parameters["Volume"] = root;
                    parameters["Context"] = "ClientAccessible";
                    using (ManagementBaseObject result = definition.InvokeMethod("Create", parameters, null))
                    {
                        uint code = Convert.ToUInt32(result["ReturnValue"]);
                        Guid id;
                        if (code != 0 || !Guid.TryParse(Convert.ToString(result["ShadowID"]), out id))
                            throw new IOException("VSS: не удалось создать снимок " + root + ", код " + code + ".");
                        owned.Add(id);
                        using (File.Create(Marker(id))) { }
                        using (ManagementObject snapshot = Object(id)) device = (string)snapshot["DeviceObject"];
                        if (String.IsNullOrWhiteSpace(device)) throw new IOException("VSS: отсутствует путь к снимку " + root);
                        device = device.TrimEnd('\\');
                        volumes.Add(root, device);
                    }
                }
            }
            return device + "\\" + path.Substring(root.Length);
        }

        private static string Marker(Guid id)
        {
            return Path.Combine(Store.Root, MarkerPrefix + id.ToString("N"));
        }

        private static ManagementObject Object(Guid id)
        {
            return new ManagementObject(Scope(),
                new ManagementPath("Win32_ShadowCopy.ID=\"" + id.ToString("B") + "\""), null);
        }

        private static ManagementScope Scope()
        {
            return new ManagementScope(Namespace, new ConnectionOptions { EnablePrivileges = true });
        }

        private static void Remove(Guid id)
        {
            try
            {
                using (ManagementObject snapshot = Object(id)) snapshot.Delete();
            }
            catch (ManagementException error)
            {
                if (error.ErrorCode != ManagementStatus.NotFound) throw;
            }
            File.Delete(Marker(id));
        }

        internal static void CleanUp()
        {
            try
            {
                foreach (string path in Directory.GetFiles(Store.Root, MarkerPrefix + "*"))
                {
                    Guid id;
                    if (Guid.TryParseExact(Path.GetFileName(path).Substring(MarkerPrefix.Length), "N", out id))
                        TryRemove(id);
                }
            }
            catch (Exception error) { Store.Log("VSS — очистка: " + error.Message); }
        }

        private static void TryRemove(Guid id)
        {
            try { Remove(id); }
            catch (Exception error) { Store.Log("VSS — не удалось удалить снимок " + id + ": " + error.Message); }
        }

        public void Dispose()
        {
            foreach (Guid id in owned) TryRemove(id);
        }
    }

    internal static class ShadowFile
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct Metadata
        {
            public FileAttributes Attributes;
            public FileTime Created, Accessed, Written;
            public uint SizeHigh, SizeLow;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FileTime
        {
            public uint Low, High;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct Entry
        {
            public Metadata Data;
            public uint Reserved0, Reserved1;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Name;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string Alternate;
        }

        private sealed class SearchHandle : SafeHandleZeroOrMinusOneIsInvalid
        {
            public SearchHandle() : base(true) { }
            protected override bool ReleaseHandle() { return FindClose(handle); }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileAttributesEx(string path, int level, out Metadata data);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SearchHandle FindFirstFile(string pattern, out Entry entry);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool FindNextFile(SearchHandle find, out Entry entry);
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool FindClose(IntPtr find);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string path, uint access, uint share,
            IntPtr security, uint mode, uint flags, IntPtr template);

        private static Metadata Info(string path)
        {
            Metadata data;
            if (!GetFileAttributesEx(path, 0, out data)) throw Failure(path);
            return data;
        }

        internal static FileAttributes Attributes(string path)
        {
            return path.EndsWith("\\", StringComparison.Ordinal) ? FileAttributes.Directory : Info(path).Attributes;
        }

        internal static DateTime Modified(string path)
        {
            FileTime written = Info(path).Written;
            return DateTime.FromFileTimeUtc(((long)written.High << 32) | written.Low);
        }

        internal static IEnumerable<string> Names(string path)
        {
            Entry entry;
            string pattern = path.TrimEnd('\\') + @"\*";
            using (SearchHandle find = FindFirstFile(pattern, out entry))
            {
                if (find.IsInvalid)
                {
                    int error = Marshal.GetLastWin32Error();
                    if (error == 2) yield break;
                    throw Failure(path, error);
                }
                do
                {
                    if (entry.Name != "." && entry.Name != "..") yield return entry.Name;
                } while (FindNextFile(find, out entry));
                int end = Marshal.GetLastWin32Error();
                if (end != 18) throw Failure(path, end);
            }
        }

        internal static Stream Open(string path)
        {
            SafeFileHandle handle = CreateFile(path, 0x80000000, 7, IntPtr.Zero, 3, 0x08000000, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                IOException error = Failure(path);
                handle.Dispose();
                throw error;
            }
            try { return new FileStream(handle, FileAccess.Read, 128 * 1024, false); }
            catch { handle.Dispose(); throw; }
        }

        private static IOException Failure(string path)
        {
            return Failure(path, Marshal.GetLastWin32Error());
        }

        private static IOException Failure(string path, int code)
        {
            var error = new Win32Exception(code);
            return new IOException("VSS — " + path + ": " + error.Message, error);
        }
    }
}
