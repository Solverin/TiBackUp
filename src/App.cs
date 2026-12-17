using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Drawing;
using System.IO;
using System.Linq;
using System.ServiceProcess;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace TiBackUp
{
    internal static class App
    {
        [STAThread]
        private static void Main(string[] args)
        {
#if SERVICE
            ServiceBase.Run(new BackupService());
#else
            if (!new System.Security.Principal.WindowsPrincipal(
                System.Security.Principal.WindowsIdentity.GetCurrent()).IsInRole(
                System.Security.Principal.WindowsBuiltInRole.Administrator))
            {
                MessageBox.Show("Для работы TiBackUp требуются права администратора.", "TiBackUp");
                return;
            }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            try { Application.Run(new Dashboard()); }
            catch (Exception error) { MessageBox.Show(error.Message, "TiBackUp"); }
#endif
        }
    }

#if !SERVICE
    internal sealed class Dashboard : Form
    {
        private readonly ListBox jobs = new ListBox { Dock = DockStyle.Fill, DrawMode = DrawMode.OwnerDrawFixed, IntegralHeight = false };
        private readonly ListBox copies = new ListBox { Dock = DockStyle.Fill, HorizontalScrollbar = true, IntegralHeight = false, BorderStyle = BorderStyle.FixedSingle };
        private readonly TextBox log = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true,
            WordWrap = false, ScrollBars = ScrollBars.Both, BorderStyle = BorderStyle.FixedSingle };
        private readonly Label status = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft };
        private readonly Timer timer = new Timer { Interval = 1000 };
        private readonly Dictionary<Guid, JobRunState> jobStates = new Dictionary<Guid, JobRunState>();
        private bool serviceStopped;
        private bool updating, readingCopies;
        private long logLength = -1;
        private readonly CheckBox allLogs = new CheckBox { Text = "Общий журнал", AutoSize = true };
        private Job Selected { get { return jobs.SelectedItem as Job; } }

        internal Dashboard()
        {
            Text = "TiBackUp " + Assembly.GetExecutingAssembly().GetName().Version.ToString(3);
            Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            Font = new Font("Segoe UI", 10);
            ClientSize = new Size(960, 610);
            MinimumSize = new Size(800, 470);
            StartPosition = FormStartPosition.CenterScreen;
            AutoScaleMode = AutoScaleMode.Font;
            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(12), ColumnCount = 3, RowCount = 3 };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 178));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 224));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));

            var title = new Label { Text = "TiBackUp", Dock = DockStyle.Fill,
                Font = new Font("Segoe UI Semibold", 18), TextAlign = ContentAlignment.MiddleLeft };
            layout.Controls.Add(title, 0, 0);
            layout.SetColumnSpan(title, 3);

            var sidebar = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown,
                WrapContents = false, AutoScroll = true, Padding = new Padding(0, 0, 6, 0) };
            layout.Controls.Add(sidebar, 0, 1);
            var heading = new Label { Text = "Задания", Dock = DockStyle.Fill,
                Font = new Font("Segoe UI Semibold", 12), TextAlign = ContentAlignment.MiddleLeft };
            var jobPanel = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2,
                Padding = new Padding(4) };
            jobPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
            jobPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            jobs.Font = Font;
            jobs.ItemHeight = Math.Max(32, Font.Height + 12);
            Shown += delegate { jobs.ItemHeight = Math.Max(jobs.ItemHeight, jobs.Font.Height + 12); };
            jobs.BorderStyle = BorderStyle.FixedSingle;
            jobs.AccessibleDescription = "Жёлтый кружок — выполняется; зелёная галочка — успешно; красный кружок — ошибка.";
            jobs.DrawItem += DrawJob;
            jobPanel.Controls.Add(heading, 0, 0);
            jobPanel.Controls.Add(jobs, 0, 1);
            layout.Controls.Add(jobPanel, 1, 1);

            var work = new Panel { Dock = DockStyle.Fill, Padding = new Padding(8, 0, 0, 0) };
            layout.Controls.Add(work, 2, 1);
            var jobActions = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3 };
            jobActions.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));
            jobActions.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            jobActions.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            jobActions.Controls.Add(new Label { Text = "Управление заданиями", Dock = DockStyle.Fill,
                Font = new Font("Segoe UI Semibold", 14), TextAlign = ContentAlignment.MiddleLeft }, 0, 0);
            var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true };
            foreach (Button item in new[] { Button("Новое задание", () => Edit(null)), Button("Изменить", () => Edit(Selected)),
                Button("Запустить", Queue), Button("Удалить", Delete), Button("Импорт APBackUp", Import) })
                actions.Controls.Add(item);
            actions.Controls[0].Tag = "primary";
            jobActions.Controls.Add(actions, 0, 1);
            var details = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, WordWrap = true, ScrollBars = ScrollBars.Vertical, BorderStyle = BorderStyle.FixedSingle, TabStop = false };
            jobActions.Controls.Add(details, 0, 2);
            Action updateDetails = delegate {
                Job job = Selected;
                details.Text = job == null ? "Выберите или создайте задание." :
                    job.Name + "\r\n\r\nИсточники:\r\n" + job.Sources +
                    "\r\n\r\nНазначение:\r\n" + job.Destination;
            };
            jobs.SelectedIndexChanged += delegate { updateDetails(); };

            var recoveryPanel = new TableLayoutPanel { ColumnCount = 1, RowCount = 3, Dock = DockStyle.Fill };
            recoveryPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));
            recoveryPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            recoveryPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            recoveryPanel.Controls.Add(new Label { Text = "Копии и восстановление", Dock = DockStyle.Fill,
                Font = new Font("Segoe UI Semibold", 14), TextAlign = ContentAlignment.MiddleLeft }, 0, 0);
            var recoveryActions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true };
            recoveryActions.Controls.Add(Button("Обновить", () => RefreshCopies(true)));
            var restoreButton = Button("Восстановить копию", RestoreSelected);
            restoreButton.Tag = "primary";
            restoreButton.Enabled = false;
            copies.SelectedIndexChanged += delegate { restoreButton.Enabled = copies.SelectedItem is BackupCopy; };
            recoveryActions.Controls.Add(restoreButton);
            recoveryPanel.Controls.Add(recoveryActions, 0, 1);
            recoveryPanel.Controls.Add(copies, 0, 2);
            var journalPanel = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3 };
            journalPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));
            journalPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 32));
            journalPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            journalPanel.Controls.Add(new Label { Text = "Журнал", Dock = DockStyle.Fill,
                Font = new Font("Segoe UI Semibold", 14), TextAlign = ContentAlignment.MiddleLeft }, 0, 0);
            journalPanel.Controls.Add(allLogs, 0, 1);
            log.Font = new Font("Consolas", 10);
            journalPanel.Controls.Add(log, 0, 2);
            allLogs.CheckedChanged += delegate { logLength = -1; RefreshLog(); };

            Control[] pages = { jobActions, recoveryPanel, journalPanel };
            foreach (Control page in pages) work.Controls.Add(page);
            var navigation = new List<Button>();
            var tips = new ToolTip();
            FormClosed += delegate { tips.Dispose(); };
            Action<int> navigate = delegate(int index) {
                for (int i = 0; i < pages.Length; i++)
                {
                    pages[i].Visible = i == index;
                    navigation[i].Tag = i == index ? "selected-nav" : "nav";
                }
                pages[index].BringToFront();
                UiTheme.Apply(this);
            };
            string[] labels = { "Задания", "Копии", "Журнал", "Сменить тему", "О программе" };
            string[] glyphs = { "\uE8FD", "\uE8B7", "\uE8A5", "\uE790", "\uE946" };
            for (int i = 0; i < labels.Length; i++)
            {
                int index = i;
                var nav = Button(labels[i], delegate {
                    if (index < 3) navigate(index);
                    else if (index == 3) UiTheme.Toggle();
                    else ShowAbout();
                });
                nav.AutoSize = false;
                nav.Size = new Size(158, 38);
                nav.TextAlign = ContentAlignment.MiddleLeft;
                nav.AccessibleName = labels[i];
                nav.Tag = "nav";
                tips.SetToolTip(nav, labels[i]);
                navigation.Add(nav);
                sidebar.Controls.Add(nav);
            }
            bool collapsed = false;
            float expandedWidth = 0;
            int expandedButtonWidth = 0;
            var iconFont = new Font("Segoe MDL2 Assets", 12);
            FormClosed += delegate { iconFont.Dispose(); };
            var collapse = Button("Свернуть", delegate {
                if (!collapsed)
                {
                    expandedWidth = layout.ColumnStyles[0].Width;
                    expandedButtonWidth = navigation[0].Width;
                }
                collapsed = !collapsed;
                layout.ColumnStyles[0].Width = collapsed ? expandedWidth * 58f / 178f : expandedWidth;
                for (int i = 0; i < navigation.Count; i++)
                {
                    navigation[i].Width = collapsed ? Math.Max(1, (int)Math.Round(expandedButtonWidth * 40.0 / 158.0)) : expandedButtonWidth;
                    navigation[i].Text = collapsed ? glyphs[i] : labels[i];
                    navigation[i].Font = collapsed ? iconFont : Font;
                    navigation[i].TextAlign = collapsed ? ContentAlignment.MiddleCenter : ContentAlignment.MiddleLeft;
                }
            });
            collapse.AutoSize = false;
            collapse.Size = new Size(40, 36);
            collapse.Text = "\u2630";
            collapse.AccessibleName = "Свернуть или развернуть меню";
            tips.SetToolTip(collapse, collapse.AccessibleName);
            sidebar.Controls.Add(collapse);
            sidebar.Controls.SetChildIndex(collapse, 0);
            collapse.Tag = "nav";
            layout.Controls.Add(status, 0, 2);
            layout.SetColumnSpan(status, 3);
            Controls.Add(layout);
            navigate(0);
            jobs.SelectedIndexChanged += delegate
            {
                if (updating) return;
                copies.Items.Clear();
                logLength = -1; RefreshLog();
                RefreshCopies(false);
            };
            jobs.DoubleClick += delegate { if (Selected != null) Safe(() => Edit(Selected)); };
            timer.Tick += delegate { RefreshStatus(); RefreshJobStates(); RefreshLog(); };
            FormClosed += delegate { timer.Dispose(); };
            Reload(Guid.Empty);
            updateDetails();
            RefreshStatus();
            RefreshJobStates();
            RefreshLog();
            timer.Start();
            UiTheme.Apply(this);
        }

        private void ShowAbout()
        {
            using (var dialog = new AboutDialog())
                dialog.ShowDialog(this);
        }

        private void DrawJob(object sender, DrawItemEventArgs e)
        {
            e.DrawBackground();
            if (e.Index < 0 || e.Index >= jobs.Items.Count) return;
            Job job = (Job)jobs.Items[e.Index];
            JobRunState state;
            jobStates.TryGetValue(job.Id, out state);
            int size = Math.Max(12, Math.Min(18, e.Bounds.Height - 8));
            int x = e.Bounds.Left + 5, y = e.Bounds.Top + (e.Bounds.Height - size) / 2;
            if (state != JobRunState.None)
            {
                var oldMode = e.Graphics.SmoothingMode;
                e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                if (state == JobRunState.Success)
                {
                    using (var pen = new Pen(Color.FromArgb(22, 163, 74), 3f))
                    {
                        pen.StartCap = pen.EndCap = System.Drawing.Drawing2D.LineCap.Round;
                        e.Graphics.DrawLines(pen, new[] {
                            new PointF(x + size * .12f, y + size * .53f),
                            new PointF(x + size * .38f, y + size * .80f),
                            new PointF(x + size * .88f, y + size * .19f) });
                    }
                }
                else
                {
                    using (var brush = new SolidBrush(state == JobRunState.Running ?
                        Color.FromArgb(250, 204, 21) : Color.FromArgb(220, 38, 38)))
                        e.Graphics.FillEllipse(brush, x + 1, y + 1, size - 2, size - 2);
                    using (var pen = new Pen(state == JobRunState.Running ?
                        Color.FromArgb(161, 98, 7) : Color.FromArgb(153, 27, 27)))
                        e.Graphics.DrawEllipse(pen, x + 1, y + 1, size - 2, size - 2);
                }
                e.Graphics.SmoothingMode = oldMode;
            }
            int left = x + size + 8;
            var bounds = new Rectangle(left, e.Bounds.Top, Math.Max(0, e.Bounds.Right - left - 3), e.Bounds.Height);
            TextRenderer.DrawText(e.Graphics, job.Name, e.Font, bounds, e.ForeColor,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            e.DrawFocusRectangle();
        }

        private void RefreshJobStates()
        {
            bool changed = false, refreshCopies = false;
            foreach (Job job in jobs.Items)
            {
                try
                {
                    JobRunState state = Store.ReadJobState(Store.JobStateFile(job.Id));
                    if (serviceStopped && state == JobRunState.Running) state = JobRunState.Error;
                    JobRunState previous;
                    bool known = jobStates.TryGetValue(job.Id, out previous);
                    if (!known || previous != state)
                    {
                        jobStates[job.Id] = state;
                        changed = true;
                        if (known && state == JobRunState.Success && Selected == job) refreshCopies = true;
                    }
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            if (changed) jobs.Invalidate();
            if (refreshCopies) RefreshCopies(false);
        }

        private Button Button(string label, Action action)
        {
            var button = new Button { Text = label, AutoSize = true, Height = 32, Padding = new Padding(5, 1, 5, 1) };
            button.Click += delegate { Safe(action); };
            return button;
        }

        private void Safe(Action action)
        {
            try { action(); }
            catch (Exception error) { Error(error); }
        }

        private void Error(Exception error) { MessageBox.Show(this, error.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error); }

        private void Reload(Guid selection)
        {
            updating = true;
            try
            {
                jobs.Items.Clear();
                jobStates.Clear();
                var loaded = new List<Job>();
                foreach (string path in Directory.GetFiles(Store.Jobs, "*.xml"))
                    try { loaded.Add(Store.Load(path)); }
                    catch (Exception error) { Error(new IOException(Path.GetFileName(path) + ": " + error.Message)); }
                jobs.Items.AddRange(loaded.OrderBy(j => j.Name).Cast<object>().ToArray());
                Job chosen = loaded.FirstOrDefault(j => j.Id == selection);
                if (chosen != null) jobs.SelectedItem = chosen;
                else if (jobs.Items.Count != 0) jobs.SelectedIndex = 0;
            }
            finally { updating = false; }
            RefreshJobStates();
            logLength = -1; RefreshLog();
            copies.Items.Clear();
            RefreshCopies(false);
        }

        private void Edit(Job job)
        {
            using (var editor = new JobEditor(job ?? new Job()))
                if (editor.ShowDialog(this) == DialogResult.OK) Reload(editor.Job.Id);
        }

        private void Queue()
        {
            Job job = Selected;
            if (job == null) return;
            using (var service = new ServiceController(Store.ServiceName))
                if (service.Status != ServiceControllerStatus.Running)
                    throw new InvalidOperationException("Запустите службу «TiBackUp» в оснастке служб Windows.");
            string path = Store.Marker(Store.Queue, job.Id);
            if (!File.Exists(path))
            {
                try { using (new FileStream(path, FileMode.CreateNew)) { } }
                catch (IOException) { if (!File.Exists(path)) throw; }
            }
            status.Text = "Задание передано службе. Результат появится в журнале.";
        }

        private void Delete()
        {
            Job job = Selected;
            if (job == null || MessageBox.Show(this,
                "Удалить задание «" + job.Name + "»? Готовые копии можно будет открыть из папки назначения.",
                Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            File.Delete(Store.JobFile(job.Id));
            File.Delete(Store.Marker(Store.Queue, job.Id));
            File.Delete(Store.Marker(Store.Runs, job.Id));
            File.Delete(Store.JobStateFile(job.Id));
            Reload(Guid.Empty);
        }

        private void Import()
        {
            using (var file = new OpenFileDialog { Filter = "Задания APBackUp (*.bpd;*.ini)|*.bpd;*.ini|Все файлы|*.*" })
                if (file.ShowDialog(this) == DialogResult.OK)
                {
                    using (var form = new ImportForm(IniSection.Read(file.FileName)))
                    {
                        UiTheme.Apply(form);
                        form.ShowDialog(this);
                    }
                    Reload(Guid.Empty);
                }
        }

        private void RefreshStatus()
        {
            serviceStopped = false;
            try
            {
                using (var service = new ServiceController(Store.ServiceName))
                {
                    var current = service.Status;
                    serviceStopped = current == ServiceControllerStatus.Stopped;
                    if (current == ServiceControllerStatus.Running)
                        status.Text = "Служба Windows работает";
                    else status.Text = "Служба Windows остановлена или меняет состояние";
                }
            }
            catch (InvalidOperationException) { status.Text = "Служба Windows недоступна"; }
        }

        private void RefreshLog()
        {
            try
            {
                using (var stream = new FileStream(Store.LogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    if (stream.Length == logLength) return;
                    logLength = stream.Length;
                    // Scan all records for selected job; display last 128 KiB of filtered text.
                    stream.Seek(allLogs.Checked ? Math.Max(0, logLength - 128 * 1024) : 0, SeekOrigin.Begin);
                    using (var reader = new StreamReader(stream))
                    {
                        if (stream.Position != 0) reader.ReadLine();
                        string filtered = allLogs.Checked ? Store.FilterLog(reader.ReadToEnd(), null) :
                            Selected == null ? "" : Store.FilterLog(reader.ReadToEnd(), Selected.Id);
                        log.Text = filtered.Length > 131072 ? filtered.Substring(filtered.Length - 131072) : filtered;
                    }
                }
                log.SelectionStart = log.TextLength;
                log.ScrollToCaret();
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private async void RefreshCopies(bool showErrors)
        {
            if (readingCopies || Selected == null) return;
            readingCopies = true;
            try
            {
                Job job = Selected;
                while (job != null)
                {
                    try
                    {
                        BackupCopy[] result = await Task.Run(() => {
                            using (var access = NetworkAccess.Open(job))
                            using (access.Use(job.Destination, NetworkRole.Destination))
                                return Backup.Copies(job).ToArray();
                        });
                        if (IsDisposed || Selected == job)
                        {
                            if (!IsDisposed)
                            {
                                copies.Items.Clear();
                                copies.Items.AddRange(result);
                            }
                            break;
                        }
                    }
                    catch (Exception error)
                    {
                        if (IsDisposed) break;
                        if (Selected == job) { if (showErrors) Error(error); break; }
                    }
                    job = Selected;
                }
            }
            finally { readingCopies = false; }
        }

        private void RestoreSelected()
        {
            var snapshot = copies.SelectedItem as BackupCopy;
            if (snapshot != null) Restore(snapshot.Path, Selected);
        }

        private async void Restore(string path, Job job)
        {
            string destination;
            using (var dialog = new FolderBrowserDialog { Description = "Куда восстановить файлы" })
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                destination = dialog.SelectedPath;
            }
            Enabled = false;
            try
            {
                string result = await Task.Run(() => {
                    using (var access = NetworkAccess.Open(job))
                        return Backup.Restore(path, destination, access);
                });
                if (job != null) Store.Log(job, " — восстановлено: " + path + " -> " + result);
                else Store.Log("Восстановлено: " + path + " -> " + result);
                logLength = -1; RefreshLog();
                if (!IsDisposed) MessageBox.Show(this, "Файлы восстановлены в папку:\r\n" + result, Text);
            }
            catch (Exception error) {
                if (job != null) Store.Log(job, " — ошибка восстановления: " + error.Message);
                else Store.Log("Ошибка восстановления: " + error.Message);
                logLength = -1; RefreshLog();
                if (!IsDisposed) Error(error);
            }
            finally { if (!IsDisposed) Enabled = true; }
        }
    }

    internal sealed class AboutDialog : Form
    {
        private const string GitHubUrl = "https://github.com/Solverin/TiBackUp";
        
        internal AboutDialog()
        {
            Version version = Assembly.GetExecutingAssembly().GetName().Version;
            Text = "О программе TiBackUp";
            Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            Font = new Font("Segoe UI", 10);
            ClientSize = new Size(500, 356);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;

            var layout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                Padding = new Padding(22),
                ColumnCount = 1,
                RowCount = 7
            };
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 52));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));

            var heading = new Label
            {
                Text = "TiBackUp",
                Dock = DockStyle.Fill,
                Font = new Font("Segoe UI Semibold", 22),
                ForeColor = Color.FromArgb(24, 55, 75),
                TextAlign = ContentAlignment.MiddleLeft
            };
            layout.Controls.Add(heading, 0, 0);
            layout.Controls.Add(new Label
            {
                Text = "Версия " + version.ToString(4),
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft
            }, 0, 1);
            layout.Controls.Add(new Label
            {
                Text = "Программа для резервного копирования и восстановления данных Windows. Поддерживает работу фоновой службы до входа пользователя.",
                Dock = DockStyle.Fill,
                AutoSize = false
            }, 0, 2);

            layout.Controls.Add(Link("GitHub — исходный код и релизы", GitHubUrl), 0, 3);
            layout.Controls.Add(new Label
            {
                Text = "© 2026 TiBackUp Project. Программа без гарантий.",
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft,
                ForeColor = SystemColors.GrayText
            }, 0, 5);
            var license = new LinkLabel {
                Text = "Лицензия GNU GPL v3 (GPL-3.0-only)",
                Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft
            };
            license.LinkClicked += delegate { ShowLicense(); };
            layout.Controls.Add(license, 0, 4);

            var close = new Button
            {
                Text = "Закрыть",
                AutoSize = true,
                DialogResult = DialogResult.OK,
                Anchor = AnchorStyles.Right
            };
            var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft };
            buttons.Controls.Add(close);
            layout.Controls.Add(buttons, 0, 6);
            Controls.Add(layout);
            UiTheme.Apply(this);
            AcceptButton = close;
            CancelButton = close;
        }

        private void ShowLicense()
        {
            using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("TiBackUp.LICENSE"))
            using (var reader = new StreamReader(stream))
            using (var dialog = new Form {
                Text = "GNU General Public License v3.0",
                StartPosition = FormStartPosition.CenterParent,
                ClientSize = new Size(760, 540), MinimizeBox = false
            })
            {
                var body = new TextBox {
                    Multiline = true, ReadOnly = true, Dock = DockStyle.Fill,
                    ScrollBars = ScrollBars.Both, WordWrap = false, MaxLength = 0,
                    Font = new Font(FontFamily.GenericMonospace, 10),
                    Text = reader.ReadToEnd().Replace("\r\n", "\n").Replace("\n", Environment.NewLine)
                };
                dialog.Controls.Add(body);
                UiTheme.Apply(dialog);
                dialog.ShowDialog(this);
            }
        }

        private static LinkLabel Link(string caption, string address)
        {
            var link = new LinkLabel
            {
                Text = caption,
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft,
                AutoSize = false
            };
            link.LinkClicked += delegate
            {
                try
                {
                    Process.Start(new ProcessStartInfo(address) { UseShellExecute = true });
                }
                catch (Exception error)
                {
                    MessageBox.Show("Не удалось открыть ссылку: " + error.Message,
                        "TiBackUp", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            };
            return link;
        }
    }

    internal sealed class JobEditor : Form
    {
        internal readonly Job Job;
        private readonly TextBox name = new TextBox();
        private readonly ListBox sources = new ListBox { HorizontalScrollbar = true, IntegralHeight = false,
            SelectionMode = SelectionMode.MultiExtended };
        private readonly TextBox destination = new TextBox();
        private readonly TextBox exclude = new TextBox();
        private readonly TextBox archiveMask = new TextBox { MaxLength = 128 };
        private readonly MaskedTextBox at = new MaskedTextBox("00:00") {
            Width = 76, Culture = System.Globalization.CultureInfo.InvariantCulture,
            TextMaskFormat = MaskFormat.IncludeLiterals, AsciiOnly = true,
            InsertKeyMode = InsertKeyMode.Overwrite, ResetOnSpace = false, BeepOnError = true };
        private readonly NumericUpDown keep = new NumericUpDown { Minimum = 0, Maximum = 9999, Width = 80 };
        private readonly CheckBox enable = new CheckBox { Text = "Запускать по расписанию", AutoSize = true };
        private readonly CheckBox zip = new CheckBox { Text = "ZIP / ZIP64", AutoSize = true };
        private readonly CheckBox verify = new CheckBox { Text = "Проверять записанные файлы", AutoSize = true };
        private readonly CheckBox recursive = new CheckBox { Text = "Включать подпапки", AutoSize = true };
        private readonly CheckBox copyOpenFiles = new CheckBox { Text = "Обрабатывать открытые файлы", AutoSize = true };
        private readonly ComboBox compression = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 220 };
        private readonly CheckBox deleteSources = new CheckBox { Text = "Удалять исходные файлы после проверки копии", AutoSize = true };
        private readonly NumericUpDown every = new NumericUpDown { Minimum = 1, Maximum = 999, Width = 70 };
        private readonly ComboBox repeat = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 150 };
        private List<NetworkCredentialRecord> credentials;
        private bool credentialsChanged;
        private readonly DateTimePicker startDate = new DateTimePicker { Format = DateTimePickerFormat.Short, Width = 125 };

        internal JobEditor(Job job)
        {
            Job = job;
            credentials = NetworkAccess.Load(job.NetworkKey);
            Text = "Настройки задания";
            Font = new Font("Segoe UI", 10);
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.Sizable;
            MaximizeBox = true;
            MinimizeBox = false;
            AutoScaleMode = AutoScaleMode.Font;
            ClientSize = new Size(1020, 560);
            MinimumSize = SizeFromClientSize(new Size(980, 550));
            var shell = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Padding = new Padding(12, 8, 12, 8) };
            shell.RowStyles.Add(new RowStyle(SizeType.Absolute, 310));
            shell.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            shell.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));

            // Keep paths full-width; use the bottom half for two independent settings groups.
            var form = SettingsGrid(156, 28, 30, 110, 32, 30, 28, 52);
            Section(form, 0, "Основное и пути");
            Row(form, 1, "Название", name);

            var groups = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = new Padding(0) };
            groups.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 59));
            groups.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 41));
            groups.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            var copying = SettingsGrid(156, 28, 30, 30, 30, 30, 24);
            copying.Margin = new Padding(0, 0, 12, 0);
            var schedule = SettingsGrid(116, 28, 30, 30, 30, 32);
            groups.Controls.Add(copying, 0, 0);
            groups.Controls.Add(schedule, 1, 0);
            Section(copying, 0, "Копирование и хранение");
            Section(schedule, 0, "Расписание");

            var sourceButtons = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, Margin = new Padding(0) };
            var addFolder = new Button { Text = "Папка…", AutoSize = true };
            var addFile = new Button { Text = "Файлы…", AutoSize = true };
            var addPath = new Button { Text = "Путь или маска…", AutoSize = true };
            var removePath = new Button { Text = "Удалить", AutoSize = true };
            addFolder.Click += delegate
            {
                using (var dialog = new FolderBrowserDialog())
                    if (dialog.ShowDialog(this) == DialogResult.OK) Append(new[] { dialog.SelectedPath });
            };
            addFile.Click += delegate
            {
                using (var dialog = new OpenFileDialog { Multiselect = true })
                    if (dialog.ShowDialog(this) == DialogResult.OK) Append(dialog.FileNames);
            };
            addPath.Click += delegate { EnterSources(-1); };
            removePath.Click += delegate
            {
                foreach (int index in sources.SelectedIndices.Cast<int>().OrderByDescending(i => i).ToArray())
                    sources.Items.RemoveAt(index);
            };
            sources.DoubleClick += delegate { if (sources.SelectedIndices.Count == 1) EnterSources(sources.SelectedIndex); };
            sourceButtons.Controls.AddRange(new Control[] { addFolder, addFile, addPath, removePath });
            var sourcePanel = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Margin = new Padding(0) };
            sourcePanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            sourcePanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            sourcePanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
            sources.Dock = DockStyle.Fill;
            sourcePanel.Controls.Add(sources, 0, 0);
            sourcePanel.Controls.Add(sourceButtons, 0, 1);
            Row(form, 2, "Источники", sourcePanel);
            var targetPanel = new TableLayoutPanel { ColumnCount = 2, RowCount = 1, Dock = DockStyle.Fill, Margin = new Padding(0) };
            targetPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            targetPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 100));
            destination.Dock = DockStyle.Fill;
            var browse = new Button { Text = "Выбрать…", Dock = DockStyle.Fill, Margin = new Padding(3, 1, 3, 1) };
            browse.Click += delegate
            {
                using (var dialog = new FolderBrowserDialog())
                    if (dialog.ShowDialog(this) == DialogResult.OK) destination.Text = dialog.SelectedPath;
            };
            targetPanel.Controls.Add(destination, 0, 0);
            targetPanel.Controls.Add(browse, 1, 0);
            Row(form, 3, "Куда сохранять", targetPanel);
            Row(form, 4, "Исключения через ;", exclude);
            var maskPanel = new TableLayoutPanel { ColumnCount = 1, RowCount = 2, Margin = new Padding(0) };
            maskPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            maskPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));
            maskPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
            archiveMask.Dock = DockStyle.Fill;
            maskPanel.Controls.Add(archiveMask, 0, 0);
            maskPanel.Controls.Add(new Label { Text = "{name} — задание, {date} — ГГГГММДД, {time} — ЧЧММСС",
                Dock = DockStyle.Fill, Tag = "muted" }, 0, 1);
            Row(form, 6, "Маска имени копии", maskPanel);
            Row(form, 5, "", Flow(recursive, copyOpenFiles));
            WideRow(copying, 1, Flow(zip, verify));
            Row(copying, 3, "Хранить копий", Flow(keep, new Label { Text = "0 — хранить все", AutoSize = true, Margin = new Padding(8, 5, 0, 0) }));
            WideRow(schedule, 1, Flow(enable));
            Row(schedule, 2, "Время запуска", Flow(at, new Label { Text = "ЧЧ:ММ, время Windows", AutoSize = true, Margin = new Padding(4, 4, 0, 0) }));
            repeat.Items.AddRange(new object[] { "День / дней", "Неделю / недель", "Месяц / месяцев" });
            repeat.SelectedIndex = job.Repeat == RepeatUnit.Weeks ? 1 : job.Repeat == RepeatUnit.Months ? 2 : 0;
            every.Value = Math.Max(1, Math.Min(999, job.Every));
            DateTime anchor = job.Repeat == RepeatUnit.Legacy ? DateTime.Today : job.StartDate.Date;
            startDate.Value = anchor < startDate.MinDate ? startDate.MinDate : anchor > startDate.MaxDate ? startDate.MaxDate : anchor;
            Row(schedule, 3, "Повторять", Flow(every, repeat));
            Row(schedule, 4, "Дата начала", Flow(startDate));
            enable.CheckedChanged += delegate { every.Enabled = repeat.Enabled = startDate.Enabled = enable.Checked; };
            var save = new Button { Text = "Сохранить", AutoSize = true };
            var cancel = new Button { Text = "Отмена", AutoSize = true, DialogResult = DialogResult.Cancel };
            save.Click += delegate { SaveJob(); };
            compression.Items.AddRange(new object[] { "Без сжатия", "Быстрое", "Оптимальное" });
            compression.SelectedIndex = job.Compression == System.IO.Compression.CompressionLevel.NoCompression ? 0 :
                job.Compression == System.IO.Compression.CompressionLevel.Fastest ? 1 : 2;
            Row(copying, 2, "Качество сжатия", Flow(compression));
            deleteSources.Tag = "danger";
            WideRow(copying, 4, Flow(deleteSources));
            var hint = new Label { Text = "Удаление оригиналов требует подтверждения.", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, Tag = "muted" };
            WideRow(copying, 5, hint);
            var network = new Button { Text = "Сетевой доступ…", AutoSize = true };
            network.Click += delegate {
                try
                {
                    using (var dialog = new NetworkEditor(credentials,
                        Store.SourceLines(String.Join(Environment.NewLine, sources.Items.Cast<string>())), destination.Text))
                    {
                        UiTheme.Apply(dialog);
                        if (dialog.ShowDialog(this) == DialogResult.OK) { credentials = dialog.Records; credentialsChanged = true; }
                    }
                }
                catch (ArgumentException error) { MessageBox.Show(this, error.Message, Text); }
            };
            save.Tag = "primary";
            var footer = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, WrapContents = false, Margin = new Padding(0), Padding = new Padding(0, 3, 0, 0) };
            footer.Controls.AddRange(new Control[] { save, cancel, network });
            shell.Controls.Add(form, 0, 0);
            shell.Controls.Add(groups, 0, 1);
            shell.Controls.Add(footer, 0, 2);
            CancelButton = cancel;
            Controls.Add(shell);
            UiTheme.Apply(this);
            name.Text = job.Name;
            Append(Store.SourceLines(job.Sources));
            destination.Text = job.Destination;
            exclude.Text = job.Exclude;
            archiveMask.Text = String.IsNullOrWhiteSpace(job.ArchiveMask) ? ArchiveNames.DefaultMask : job.ArchiveMask;
            keep.Value = job.Keep;
            TimeSpan savedTime;
            at.Text = job.TryTime(out savedTime) ? job.At : "";
            at.Enter += delegate { at.SelectAll(); };
            enable.Checked = job.Enabled;
            every.Enabled = repeat.Enabled = startDate.Enabled = enable.Checked;
            zip.Checked = job.Zip;
            compression.Enabled = job.Zip;
            deleteSources.Checked = job.DeleteSources;
            verify.Checked = job.Verify || deleteSources.Checked;
            verify.Enabled = !deleteSources.Checked;
            zip.CheckedChanged += delegate {
                compression.Enabled = zip.Checked;
            };
            deleteSources.CheckedChanged += delegate {
                if (deleteSources.Checked) verify.Checked = true;
                verify.Enabled = !deleteSources.Checked;
            };
            recursive.Checked = job.Recursive;
            copyOpenFiles.Checked = job.CopyOpenFiles;
        }

        private void Append(IEnumerable<string> paths)
        {
            var known = new HashSet<string>(sources.Items.Cast<string>(), StringComparer.OrdinalIgnoreCase);
            foreach (string path in paths)
                if (known.Add(path)) sources.Items.Add(path);
        }

        private void EnterSources(int index)
        {
            using (var dialog = new Form { Text = "Пути и маски источников", ClientSize = new Size(560, 190),
                StartPosition = FormStartPosition.CenterParent, FormBorderStyle = FormBorderStyle.FixedDialog,
                MaximizeBox = false, MinimizeBox = false, Font = Font })
            {
                var input = new RichTextBox { Dock = DockStyle.Fill, WordWrap = true, DetectUrls = false,
                    Text = index < 0 ? "" : (string)sources.Items[index] };
                var add = new Button { Text = "Применить", AutoSize = true, DialogResult = DialogResult.OK };
                var cancel = new Button { Text = "Отмена", AutoSize = true, DialogResult = DialogResult.Cancel };
                var actions = Flow(add, cancel);
                actions.Dock = DockStyle.Bottom;
                actions.Height = 36;
                dialog.Controls.Add(input);
                dialog.Controls.Add(actions);
                dialog.Controls.Add(new Label { Text = @"Один путь на строку, например D:\Work\*.docx",
                    Height = 28, Dock = DockStyle.Top });
                dialog.CancelButton = cancel;
                UiTheme.Apply(dialog);
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                string[] paths = Store.SourceLines(input.Text).ToArray();
                if (paths.Length == 0) return;
                if (index >= 0)
                {
                    var entries = sources.Items.Cast<string>().ToList();
                    entries.RemoveAt(index);
                    entries.InsertRange(index, paths);
                    sources.Items.Clear();
                    Append(entries);
                }
                else Append(paths);
            }
        }

        private static FlowLayoutPanel Flow(params Control[] items)
        {
            var flow = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, Margin = new Padding(0) };
            flow.Controls.AddRange(items);
            return flow;
        }

        private static TableLayoutPanel SettingsGrid(int labelWidth, params int[] rowHeights)
        {
            var grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = rowHeights.Length, Margin = new Padding(0) };
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, labelWidth));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            foreach (int height in rowHeights)
                grid.RowStyles.Add(new RowStyle(SizeType.Absolute, height));
            return grid;
        }

        private static void WideRow(TableLayoutPanel form, int row, Control field)
        {
            field.Dock = DockStyle.Fill;
            field.TabIndex = row;
            form.Controls.Add(field, 0, row);
            form.SetColumnSpan(field, 2);
        }

        private static void Section(TableLayoutPanel form, int row, string title)
        {
            var heading = new Label { Text = title, Dock = DockStyle.Fill, Font = new Font("Segoe UI Semibold", 12), TextAlign = ContentAlignment.MiddleLeft, Tag = "heading" };
            form.Controls.Add(heading, 0, row);
            form.SetColumnSpan(heading, 2);
        }

        private static void Row(TableLayoutPanel form, int row, string label, Control field)
        {
            field.Dock = DockStyle.Fill;
            field.TabIndex = row;
            form.Controls.Add(new Label { Text = label, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft }, 0, row);
            form.Controls.Add(field, 1, row);
        }

        private void SaveJob()
        {
            var edit = new Job { Id = Job.Id, Name = name.Text.Trim(),
                Sources = String.Join(Environment.NewLine, sources.Items.Cast<string>()),
                Destination = destination.Text.Trim(), Exclude = exclude.Text, At = at.Text.Trim(),
                ArchiveMask = archiveMask.Text.Trim(),
                Compression = compression.SelectedIndex == 0 ? System.IO.Compression.CompressionLevel.NoCompression :
                    compression.SelectedIndex == 1 ? System.IO.Compression.CompressionLevel.Fastest :
                    System.IO.Compression.CompressionLevel.Optimal,
                DeleteSources = deleteSources.Checked, NetworkKey = Job.NetworkKey,
                Enabled = enable.Checked, Zip = zip.Checked, Verify = verify.Checked,
                Recursive = recursive.Checked, CopyOpenFiles = copyOpenFiles.Checked, Keep = (int)keep.Value,
                Repeat = (RepeatUnit)(repeat.SelectedIndex + 1), Every = (int)every.Value, StartDate = startDate.Value.Date };
            TimeSpan enteredTime;
            if (!at.MaskCompleted || !edit.TryTime(out enteredTime))
            {
                MessageBox.Show(this, "Введите время от 00:00 до 23:59 в формате ЧЧ:ММ.",
                    Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                at.Focus(); at.SelectAll();
                return;
            }
            if (edit.DeleteSources && MessageBox.Show(this,
                "После проверки копии исходные файлы будут удалены без корзины. Изменённые и заблокированные файлы будут сохранены. Продолжить?",
                Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            if (Job.Repeat == RepeatUnit.Legacy && Job.Enabled && edit.Enabled && Job.Days != 127 &&
                MessageBox.Show(this, "Старое расписание по дням недели будет заменено выбранным интервалом. Продолжить?",
                    Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            if (edit.At == Job.At && edit.Repeat == Job.Repeat && edit.Every == Job.Every &&
                edit.StartDate.Date == Job.StartDate.Date && edit.Enabled == Job.Enabled)
                edit.ScheduleSince = Job.ScheduleSince;
            try {
                edit.Validate();
                if (credentialsChanged) edit.NetworkKey = NetworkAccess.Save(credentials);
                Store.Save(edit); DialogResult = DialogResult.OK; Close();
            }
            catch (Exception error) { MessageBox.Show(this, error.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error); }
        }
    }
#endif
}
