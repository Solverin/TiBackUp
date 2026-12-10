using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Xml.Serialization;
using Microsoft.Win32.SafeHandles;

namespace TiBackUp
{
    public sealed class NetworkCredentialRecord
    {
        public string Share = "", User = "", Password = "";
    }

    public sealed class NetworkAccess : IDisposable
    {
        private static readonly string Secrets = Path.Combine(Store.Root, "Secrets");
        private static readonly XmlSerializer Serializer = new XmlSerializer(typeof(List<NetworkCredentialRecord>));
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("TiBackUp network credentials v1");
        private readonly List<string> connected = new List<string>();
        private WindowsImpersonationContext context;
        private WindowsIdentity identity;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct NetResource
        {
            internal int Scope, Type, DisplayType, Usage;
            internal string LocalName, RemoteName, Comment, Provider;
        }
        [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
        private static extern int WNetAddConnection2(ref NetResource resource, string password, string user, int flags);
        [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
        private static extern int WNetCancelConnection2(string name, int flags, bool force);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool LogonUser(string user, string domain, string password, int type, int provider, out SafeFileHandle token);

        internal static string ShareFor(string path)
        {
            if (String.IsNullOrWhiteSpace(path) || !path.StartsWith(@"\\", StringComparison.Ordinal)) return null;
            string[] parts = path.TrimStart('\\').Split('\\');
            if (parts.Length < 2 || !Backup.SafePart(parts[0]) || !Backup.SafePart(parts[1]))
                throw new ArgumentException("Укажите UNC-путь в формате \\\\сервер\\ресурс.");
            return @"\\" + parts[0] + "\\" + parts[1];
        }

        private static string SecretFile(Guid key) { return Path.Combine(Secrets, key.ToString("N") + ".dat"); }

        internal static List<NetworkCredentialRecord> Load(Guid key)
        {
            if (key == Guid.Empty) return new List<NetworkCredentialRecord>();
            byte[] plain = ProtectedData.Unprotect(File.ReadAllBytes(SecretFile(key)), Entropy, DataProtectionScope.LocalMachine);
            try { using (var stream = new MemoryStream(plain)) return (List<NetworkCredentialRecord>)Serializer.Deserialize(stream); }
            finally { Array.Clear(plain, 0, plain.Length); }
        }

        internal static Guid Save(List<NetworkCredentialRecord> records)
        {
            Validate(records);
            if (records.Count == 0) return Guid.Empty;
            Guid key = Guid.NewGuid();
            using (var stream = new MemoryStream())
            {
                Serializer.Serialize(stream, records);
                byte[] plain = stream.ToArray();
                try
                {
                    byte[] encrypted = ProtectedData.Protect(plain, Entropy, DataProtectionScope.LocalMachine);
                    Store.Write(SecretFile(key), output => output.Write(encrypted, 0, encrypted.Length));
                }
                finally { Array.Clear(plain, 0, plain.Length); }
            }
            return key;
        }

        internal static void Validate(List<NetworkCredentialRecord> records)
        {
            var shares = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var record in records)
            {
                string share = ShareFor(record.Share);
                if (share == null || !String.Equals(share, record.Share, StringComparison.OrdinalIgnoreCase) ||
                    String.IsNullOrWhiteSpace(record.User) || !shares.Add(share))
                    throw new ArgumentException("Укажите уникальные сетевые ресурсы и имена пользователей.");
            }
            foreach (var server in records.GroupBy(x => x.Share.Split('\\')[2], StringComparer.OrdinalIgnoreCase))
                if (server.Any(x => !String.Equals(x.User, server.First().User, StringComparison.OrdinalIgnoreCase) ||
                    x.Password != server.First().Password))
                    throw new ArgumentException("Для одного SMB-сервера используйте одинаковые учётные данные.");
        }

        internal static NetworkAccess Connect(Job job)
        {
            if (job == null) return new NetworkAccess();
            var records = Load(job.NetworkKey);
            return Connect(records, Store.SourceLines(job.Sources).Select(x => Source.Parse(x).Base).Concat(new[] { job.Destination }));
        }

        internal static NetworkAccess Connect(List<NetworkCredentialRecord> records, IEnumerable<string> paths)
        {
            Validate(records);
            var needed = paths.Select(ShareFor).Where(x => x != null).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var selected = records.Where(x => needed.Contains(x.Share, StringComparer.OrdinalIgnoreCase)).ToList();
            var scope = new NetworkAccess();
            if (selected.Count == 0) return scope;
            // Do not silently use the first server's credentials on unconfigured servers.
            if (selected.Count != needed.Length)
                throw new IOException("Укажите учётные данные для всех сетевых ресурсов этого задания или удалите отдельные учётные данные.");
            try
            {
                // NEW_CREDENTIALS clones local privileges but uses an isolated outbound logon session.
                // Use intentionally invalid default credentials; only explicit WNet connections authenticate.
                SafeFileHandle token;
                if (!LogonUser("TiBackUp-Isolated", ".", Guid.NewGuid().ToString("N"), 9, 3, out token))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                using (token) scope.identity = new WindowsIdentity(token.DangerousGetHandle());
                scope.context = scope.identity.Impersonate();
                foreach (var record in selected)
                {
                    var resource = new NetResource { Type = 1, RemoteName = record.Share };
                    int error = WNetAddConnection2(ref resource, record.Password, record.User, 0);
                    if (error != 0) throw new IOException(record.Share + ": " + new Win32Exception(error).Message);
                    scope.connected.Add(record.Share);
                }
                return scope;
            }
            catch { scope.Dispose(); throw; }
        }

        public void Dispose()
        {
            try
            {
                for (int i = connected.Count - 1; i >= 0; i--)
                    WNetCancelConnection2(connected[i], 0, false);
            }
            finally
            {
                if (context != null) { context.Undo(); context.Dispose(); context = null; }
                if (identity != null) { identity.Dispose(); identity = null; }
            }
        }

        public sealed class TestRequest
        {
            public Guid Key;
            public string Sources = "", Destination = "";
        }
        private static readonly XmlSerializer TestSerializer = new XmlSerializer(typeof(TestRequest));
        internal static Guid RequestTest(List<NetworkCredentialRecord> records, string sources, string destination)
        {
            Guid id = Guid.NewGuid();
            Guid key = Save(records);
            var request = new TestRequest { Key = key, Sources = sources, Destination = destination };
            try { Store.Write(Path.Combine(Secrets, id.ToString("N") + ".test"), stream => TestSerializer.Serialize(stream, request)); }
            catch { if (key != Guid.Empty) File.Delete(SecretFile(key)); throw; }
            return id;
        }
        internal static string TestResult(Guid id)
        {
            string path = Path.Combine(Secrets, id.ToString("N") + ".result");
            if (!File.Exists(path)) return null;
            string result = Store.ReadMarker(path);
            File.Delete(path);
            return result;
        }
        internal static void ProcessTests(CancellationToken token)
        {
            if (!Directory.Exists(Secrets)) return;
            foreach (string path in Directory.GetFiles(Secrets, "*.test"))
            {
                token.ThrowIfCancellationRequested();
                Guid id;
                if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out id)) continue;
                TestRequest request = null;
                string result;
                try
                {
                    using (var stream = File.OpenRead(path)) request = (TestRequest)TestSerializer.Deserialize(stream);
                    var sources = Store.SourceLines(request.Sources).Select(Source.Parse).Where(x => ShareFor(x.Base) != null).ToList();
                    string destination = Store.Absolute(request.Destination);
                    var paths = sources.Select(x => x.Base).Concat(new[] { destination }).ToArray();
                    using (Connect(Load(request.Key), paths))
                    {
                        foreach (var source in sources)
                        {
                            Backup.PlainPath(source.Base);
                            if (Directory.Exists(source.Base)) Directory.EnumerateFileSystemEntries(source.Base).FirstOrDefault();
                            else using (var input = File.OpenRead(source.Base)) { }
                        }
                        if (ShareFor(destination) != null)
                        {
                            Backup.PlainPath(destination);
                            if (!Directory.Exists(destination)) throw new IOException("Для проверки создайте папку назначения на сервере.");
                            string probe = Path.Combine(destination, ".tb-probe-" + Guid.NewGuid().ToString("N") + ".tmp");
                            using (var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.DeleteOnClose))
                            {
                                stream.WriteByte(42);
                                stream.Flush(true);
                                stream.Position = 0;
                                if (stream.ReadByte() != 42) throw new IOException("Не удалось прочитать тестовый файл.");
                            }
                        }
                    }
                    result = "OK: Сетевой доступ от имени службы проверен.";
                }
                catch (Exception error) { result = "Ошибка: " + error.Message; }
                try
                {
                    Store.Write(Path.Combine(Secrets, id.ToString("N") + ".result"), stream => {
                        byte[] bytes = Encoding.UTF8.GetBytes(result);
                        stream.Write(bytes, 0, bytes.Length);
                    });
                    File.Delete(path);
                    if (request != null && request.Key != Guid.Empty) File.Delete(SecretFile(request.Key));
                }
                catch (IOException error) { Store.Log("Проверка сети: " + error.Message); }
                catch (UnauthorizedAccessException error) { Store.Log("Проверка сети: " + error.Message); }
            }
        }
    }

#if !SERVICE
    internal sealed class NetworkEditor : System.Windows.Forms.Form
    {
        internal readonly List<NetworkCredentialRecord> Records;
        private readonly System.Windows.Forms.ComboBox share = new System.Windows.Forms.ComboBox { Width = 340 };
        private readonly System.Windows.Forms.TextBox user = new System.Windows.Forms.TextBox { Width = 340 };
        private readonly System.Windows.Forms.TextBox password = new System.Windows.Forms.TextBox { Width = 340, UseSystemPasswordChar = true };
        private readonly System.Windows.Forms.ListBox list = new System.Windows.Forms.ListBox { Dock = System.Windows.Forms.DockStyle.Top, Height = 115 };
        private readonly string sources, destination;
        internal NetworkEditor(List<NetworkCredentialRecord> records, IEnumerable<string> paths, string target)
        {
            Records = records.Select(x => new NetworkCredentialRecord { Share = x.Share, User = x.User, Password = x.Password }).ToList();
            sources = String.Join(Environment.NewLine, paths);
            destination = target;
            Text = "Сетевой доступ";
            StartPosition = System.Windows.Forms.FormStartPosition.CenterParent;
            ClientSize = new System.Drawing.Size(620, 430);
            AutoScroll = true;
            var panel = new System.Windows.Forms.FlowLayoutPanel { Dock = System.Windows.Forms.DockStyle.Fill, FlowDirection = System.Windows.Forms.FlowDirection.TopDown, WrapContents = false, Padding = new System.Windows.Forms.Padding(12), AutoScroll = true };
            foreach (string p in paths.Concat(new[] { target }))
                try { string root = NetworkAccess.ShareFor(p); if (root != null && !share.Items.Contains(root)) share.Items.Add(root); } catch (ArgumentException) { }
            if (share.Items.Count > 0) share.SelectedIndex = 0;
            panel.Controls.Add(new System.Windows.Forms.Label { Text = "Ресурс (\\\\сервер\\папка)", AutoSize = true });
            panel.Controls.Add(share);
            panel.Controls.Add(new System.Windows.Forms.Label { Text = "Имя пользователя (сервер\\пользователь или домен\\пользователь)", AutoSize = true });
            panel.Controls.Add(user);
            panel.Controls.Add(new System.Windows.Forms.Label { Text = "Пароль", AutoSize = true });
            panel.Controls.Add(password);
            var buttons = new System.Windows.Forms.FlowLayoutPanel { Width = 570, Height = 38 };
            var add = new System.Windows.Forms.Button { Text = "Добавить / изменить", AutoSize = true };
            var remove = new System.Windows.Forms.Button { Text = "Удалить", AutoSize = true };
            var test = new System.Windows.Forms.Button { Text = "Проверить от имени службы", AutoSize = true };
            buttons.Controls.AddRange(new System.Windows.Forms.Control[] { add, remove, test });
            panel.Controls.Add(buttons);
            list.Width = 560; panel.Controls.Add(list);
            var finish = new System.Windows.Forms.FlowLayoutPanel { Width = 560, Height = 40 };
            var ok = new System.Windows.Forms.Button { Text = "Применить", AutoSize = true };
            var cancel = new System.Windows.Forms.Button { Text = "Отмена", DialogResult = System.Windows.Forms.DialogResult.Cancel, AutoSize = true };
            finish.Controls.AddRange(new System.Windows.Forms.Control[] { ok, cancel }); panel.Controls.Add(finish);
            Controls.Add(panel); CancelButton = cancel;
            RefreshList();
            list.SelectedIndexChanged += delegate {
                if (list.SelectedIndex < 0) return;
                var selected = Records[list.SelectedIndex]; share.Text = selected.Share; user.Text = selected.User; password.Text = selected.Password;
            };
            add.Click += delegate {
                try {
                    string root = NetworkAccess.ShareFor(share.Text);
                    if (root == null || String.IsNullOrWhiteSpace(user.Text)) throw new ArgumentException("Укажите ресурс и имя пользователя.");
                    var updated = Records.Where(x => !String.Equals(x.Share, root, StringComparison.OrdinalIgnoreCase)).ToList();
                    updated.Add(new NetworkCredentialRecord { Share = root, User = user.Text.Trim(), Password = password.Text });
                    NetworkAccess.Validate(updated);
                    Records.Clear(); Records.AddRange(updated); RefreshList(); password.Clear();
                } catch (Exception error) { System.Windows.Forms.MessageBox.Show(this, error.Message, Text); }
            };
            remove.Click += delegate { if (list.SelectedIndex >= 0) { Records.RemoveAt(list.SelectedIndex); RefreshList(); password.Clear(); } };
            ok.Click += delegate { DialogResult = System.Windows.Forms.DialogResult.OK; Close(); };
            test.Click += async delegate {
                try {
                    using (var service = new System.ServiceProcess.ServiceController(Store.ServiceName))
                        if (service.Status != System.ServiceProcess.ServiceControllerStatus.Running) throw new IOException("Служба TiBackUp не запущена.");
                    Guid id = NetworkAccess.RequestTest(Records, sources, destination);
                    test.Enabled = false;
                    for (int i = 0; i < 120 && !IsDisposed; i++) {
                        await System.Threading.Tasks.Task.Delay(1000);
                        string result = NetworkAccess.TestResult(id);
                        if (result != null) { if (!IsDisposed) System.Windows.Forms.MessageBox.Show(this, result, Text); return; }
                    }
                    if (!IsDisposed) System.Windows.Forms.MessageBox.Show(this, "Служба не ответила за 120 секунд; возможно, выполняется другое задание.", Text);
                } catch (Exception error) { if (!IsDisposed) System.Windows.Forms.MessageBox.Show(this, error.Message, Text); }
                finally { if (!IsDisposed) test.Enabled = true; }
            };
        }
        private void RefreshList()
        {
            list.Items.Clear();
            foreach (var record in Records) list.Items.Add(record.Share + " — " + record.User);
        }
    }
#endif
}
