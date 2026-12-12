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
#if !SERVICE
using System.Drawing;
using System.Windows.Forms;
#endif

namespace TiBackUp
{
    public enum NetworkRole { Any, Source, Destination }

    public sealed class NetworkCredentialRecord
    {
        public string Share = "", User = "", Password = "";
        public NetworkRole Role;
    }

    public sealed class NetworkAccess : IDisposable
    {
        private static readonly string Secrets = Path.Combine(Store.Root, "Secrets");
        private static readonly XmlSerializer Serializer = new XmlSerializer(typeof(List<NetworkCredentialRecord>));
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("TiBackUp network credentials v1");
        private readonly List<NetworkCredentialRecord> records;
        private readonly Dictionary<NetworkCredentialRecord, Connection> connections =
            new Dictionary<NetworkCredentialRecord, Connection>();

        private NetworkAccess(List<NetworkCredentialRecord> records)
        {
            Validate(records);
            this.records = records;
        }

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
                    String.IsNullOrWhiteSpace(record.User) || !Enum.IsDefined(typeof(NetworkRole), record.Role) ||
                    !shares.Add(record.Role + ":" + share))
                    throw new ArgumentException("Проверьте сетевые ресурсы и имена пользователей.");
            }
        }

        internal static NetworkAccess Open(Job job)
        {
            return new NetworkAccess(Load(job == null ? Guid.Empty : job.NetworkKey));
        }

        internal static NetworkCredentialRecord Find(List<NetworkCredentialRecord> records, string share, NetworkRole role)
        {
            return records.FirstOrDefault(x => x.Role == role &&
                       String.Equals(x.Share, share, StringComparison.OrdinalIgnoreCase)) ??
                   records.FirstOrDefault(x => x.Role == NetworkRole.Any &&
                       String.Equals(x.Share, share, StringComparison.OrdinalIgnoreCase));
        }

        internal WindowsImpersonationContext Use(string path, NetworkRole role)
        {
            if (records.Count == 0) return null;
            var record = Find(records, ShareFor(path), role);
            if (record == null) return WindowsIdentity.Impersonate(IntPtr.Zero);
            Connection connection;
            if (!connections.TryGetValue(record, out connection))
            {
                // Start each outbound session from the process identity, even inside another share's scope.
                using (WindowsIdentity.Impersonate(IntPtr.Zero))
                    connection = new Connection(record);
                connections.Add(record, connection);
            }
            return connection.Identity.Impersonate();
        }

        public void Dispose()
        {
            foreach (var connection in connections.Values) connection.Dispose();
        }

        private sealed class Connection : IDisposable
        {
            internal readonly WindowsIdentity Identity;
            private readonly string share;

            internal Connection(NetworkCredentialRecord record)
            {
                share = record.Share;
                // Each credential gets an isolated SMB session. No default credentials from this session are usable.
                SafeFileHandle token;
                if (!LogonUser("TiBackUp-Isolated", ".", Guid.NewGuid().ToString("N"), 9, 3, out token))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                using (token) Identity = new WindowsIdentity(token.DangerousGetHandle());
                try
                {
                    using (Identity.Impersonate())
                    {
                        var resource = new NetResource { Type = 1, RemoteName = share };
                        int error = WNetAddConnection2(ref resource, record.Password, record.User, 0);
                        if (error != 0) throw new IOException(share + ": " + new Win32Exception(error).Message);
                    }
                }
                catch { Identity.Dispose(); throw; }
            }

            public void Dispose()
            {
                try
                {
                    using (Identity.Impersonate()) WNetCancelConnection2(share, 0, false);
                }
                finally { Identity.Dispose(); }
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
                    using (var access = new NetworkAccess(Load(request.Key)))
                    {
                        foreach (var source in sources)
                        using (access.Use(source.Base, NetworkRole.Source))
                        {
                            Backup.PlainPath(source.Base);
                            if (Directory.Exists(source.Base)) Directory.EnumerateFileSystemEntries(source.Base).FirstOrDefault();
                            else using (var input = File.OpenRead(source.Base)) { }
                        }
                        if (ShareFor(destination) != null)
                        using (access.Use(destination, NetworkRole.Destination))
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
    internal sealed class NetworkEditor : Form
    {
        private sealed class CredentialFields
        {
            internal string Share;
            internal NetworkRole Role;
            internal readonly TextBox User = new TextBox { Dock = DockStyle.Fill };
            internal readonly TextBox Password = new TextBox { Dock = DockStyle.Fill, UseSystemPasswordChar = true };
        }

        internal List<NetworkCredentialRecord> Records { get; private set; }
        private readonly List<CredentialFields> fields = new List<CredentialFields>();
        private readonly string sources, destination;

        internal NetworkEditor(List<NetworkCredentialRecord> records, IEnumerable<string> paths, string target)
        {
            string[] sourcePaths = paths.ToArray();
            sources = String.Join(Environment.NewLine, sourcePaths);
            destination = target.Trim();
            Text = "Сетевой доступ";
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(670, 490);
            MinimumSize = new Size(620, 340);
            AutoScaleMode = AutoScaleMode.Font;
            Font = SystemFonts.MessageBoxFont;
            ShowInTaskbar = false;

            var body = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
            var resources = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 1,
                Padding = new Padding(12), GrowStyle = TableLayoutPanelGrowStyle.AddRows };
            resources.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            body.Controls.Add(resources);
            var shares = sourcePaths.Select(x => NetworkAccess.ShareFor(Source.Parse(x).Base))
                .Where(x => x != null).Distinct(StringComparer.OrdinalIgnoreCase);
            foreach (string share in shares)
                AddFields(resources, records, share, NetworkRole.Source, "Источник");
            string targetShare = NetworkAccess.ShareFor(destination);
            if (targetShare != null)
                AddFields(resources, records, targetShare, NetworkRole.Destination, "Назначение");

            resources.Controls.Add(new Label { AutoSize = true, Margin = new Padding(3, 10, 3, 3),
                Text = fields.Count == 0 ? @"Укажите сетевой путь вида \\сервер\ресурс в настройках задания."
                    : @"Оставьте поля пустыми для доступа под учётной записью службы." });

            var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 48, Padding = new Padding(12, 4, 0, 0) };
            var ok = new Button { Text = "Применить", AutoSize = true };
            var cancel = new Button { Text = "Отмена", DialogResult = DialogResult.Cancel, AutoSize = true };
            var test = new Button { Text = "Проверить от имени службы", AutoSize = true, Enabled = fields.Count != 0 };
            buttons.Controls.AddRange(new Control[] { ok, cancel, test });
            Controls.Add(body);
            Controls.Add(buttons);
            AcceptButton = ok;
            CancelButton = cancel;

            ok.Click += delegate {
                try { Records = ReadRecords(); DialogResult = DialogResult.OK; }
                catch (ArgumentException error) { MessageBox.Show(this, error.Message, Text); }
            };
            test.Click += async delegate {
                try {
                    var current = ReadRecords();
                    using (var service = new System.ServiceProcess.ServiceController(Store.ServiceName))
                        if (service.Status != System.ServiceProcess.ServiceControllerStatus.Running)
                            throw new IOException("Служба TiBackUp не запущена.");
                    Guid id = NetworkAccess.RequestTest(current, sources, destination);
                    test.Enabled = false;
                    for (int i = 0; i < 120 && !IsDisposed; i++) {
                        await System.Threading.Tasks.Task.Delay(1000);
                        string result = NetworkAccess.TestResult(id);
                        if (result != null) { if (!IsDisposed) MessageBox.Show(this, result, Text); return; }
                    }
                    if (!IsDisposed) MessageBox.Show(this, "Служба не ответила за 120 секунд; возможно, выполняется другое задание.", Text);
                } catch (Exception error) { if (!IsDisposed) MessageBox.Show(this, error.Message, Text); }
                finally { if (!IsDisposed) test.Enabled = true; }
            };
        }

        private void AddFields(TableLayoutPanel resources, List<NetworkCredentialRecord> records,
            string share, NetworkRole role, string label)
        {
            var input = new CredentialFields { Share = share, Role = role };
            var saved = NetworkAccess.Find(records, share, role);
            if (saved != null) { input.User.Text = saved.User; input.Password.Text = saved.Password; }
            fields.Add(input);
            input.User.AccessibleName = label + " — пользователь";
            input.Password.AccessibleName = label + " — пароль";
            var group = new GroupBox { Text = label + " — " + share, Dock = DockStyle.Top,
                AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink };
            var box = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true,
                ColumnCount = 2, Padding = new Padding(8, 4, 8, 8) };
            box.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            box.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            box.Controls.Add(new Label { Text = "Пользователь", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 0);
            box.Controls.Add(input.User, 1, 0);
            box.Controls.Add(new Label { Text = "Пароль", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 1);
            box.Controls.Add(input.Password, 1, 1);
            group.Controls.Add(box);
            resources.Controls.Add(group);
        }

        private List<NetworkCredentialRecord> ReadRecords()
        {
            var result = new List<NetworkCredentialRecord>();
            foreach (var input in fields)
            {
                string name = input.User.Text.Trim();
                if (name.Length == 0)
                {
                    if (input.Password.TextLength != 0)
                        throw new ArgumentException("Укажите пользователя для " + input.Share + ".");
                    continue;
                }
                result.Add(new NetworkCredentialRecord { Share = input.Share, Role = input.Role,
                    User = name, Password = input.Password.Text });
            }
            NetworkAccess.Validate(result);
            return result;
        }
    }
#endif
}
