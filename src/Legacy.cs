#if !SERVICE
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Forms;

namespace TiBackUp
{
    internal sealed class IniSection
    {
        internal readonly string Name;
        internal readonly Dictionary<string, string> Values =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        internal IniSection(string name) { Name = name; }
        public override string ToString() { return Name; }

        internal static List<IniSection> Read(string path)
        {
            if (new FileInfo(path).Length > 16 * 1024 * 1024)
                throw new IOException("Файл заданий превышает 16 МБ.");
            byte[] data = File.ReadAllBytes(path);
            string content;
            if (data.Take(2).SequenceEqual(new byte[] { 0xff, 0xfe })) content = Encoding.Unicode.GetString(data);
            else if (data.Take(2).SequenceEqual(new byte[] { 0xfe, 0xff })) content = Encoding.BigEndianUnicode.GetString(data);
            else
            {
                try { content = new UTF8Encoding(false, true).GetString(data); }
                catch (DecoderFallbackException) { content = Encoding.GetEncoding(1251).GetString(data); }
            }
            if (content.IndexOf('\0') >= 0) throw new IOException("Не удалось прочитать этот вариант файла BPD как INI.");
            var sections = new List<IniSection>();
            IniSection section = null;
            using (var lines = new StringReader(content.TrimStart('\uFEFF')))
            {
                string raw;
                while ((raw = lines.ReadLine()) != null)
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith(";") || line.StartsWith("#")) continue;
                    if (line.StartsWith("[") && line.EndsWith("]"))
                    {
                        section = new IniSection(line.Substring(1, line.Length - 2));
                        sections.Add(section);
                        continue;
                    }
                    int equal = line.IndexOf('=');
                    if (equal <= 0 || section == null) continue;
                    string key = line.Substring(0, equal).Trim();
                    string value = line.Substring(equal + 1).Trim();
                    if (value.Length >= 2 && value[0] == '"' && value[value.Length - 1] == '"')
                        value = value.Substring(1, value.Length - 2);
                    section.Values[key] = value;
                }
            }
            if (!sections.Any(s => s.Values.Count > 0)) throw new IOException("В файле INI нет секций с параметрами.");
            return sections.Where(s => s.Values.Count > 0).ToList();
        }

        internal string Value(string key)
        {
            string value;
            return Values.TryGetValue(key, out value) ? value : "";
        }
    }

    internal sealed class ImportForm : Form
    {
        private readonly CheckedListBox sections = new CheckedListBox { Dock = DockStyle.Fill, CheckOnClick = true };
        private readonly TextBox preview = new TextBox { ReadOnly = true, Multiline = true,
            Dock = DockStyle.Fill, ScrollBars = ScrollBars.Both, WordWrap = false };
        private readonly ComboBox[] fields = new ComboBox[7];
        private readonly TextBox report = new TextBox { ReadOnly = true, Multiline = true, Dock = DockStyle.Fill,
            ScrollBars = ScrollBars.Vertical };
        private readonly List<IniSection> data;
        private static readonly string[][] Aliases = {
            new[] { "Description", "TaskName", "Name", "Comment" },
            new[] { "IncludeFiles", "Source", "Sources", "SourceFiles", "SourcePath", "Include" },
            new[] { "ArchiveFolder", "ArchivePath", "Destination", "DestDir", "DestPath", "ArhPath", "TargetPath" },
            new[] { "ExcludeFiles", "Exclude", "ExcludeMask" },
            new[] { "IncludeSubfolders", "Recurse", "Recursive", "SubFolders" },
            new[] { "ArchiveDepth", "Depth", "Keep", "Retention" },
            new[] { "StartTime", "BackupTime", "ScheduleTime", "Time" }
        };

        internal ImportForm(List<IniSection> data)
        {
            this.data = data;
            Text = "Импорт заданий APBackUp";
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(860, 560);
            MinimumSize = new Size(720, 510);
            var content = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(12), ColumnCount = 2,
                RowCount = 6 };
            content.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 230));
            content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            content.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
            content.RowStyles.Add(new RowStyle(SizeType.Percent, 60));
            content.RowStyles.Add(new RowStyle(SizeType.Absolute, 126));
            content.RowStyles.Add(new RowStyle(SizeType.Percent, 40));
            content.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));
            var instruction = new Label { Dock = DockStyle.Fill,
                Text = "Отметьте секции с заданиями и укажите, какие поля содержат нужные значения." };
            content.Controls.Add(instruction, 0, 0);
            content.SetColumnSpan(instruction, 2);
            content.Controls.Add(sections, 0, 1);
            content.Controls.Add(preview, 1, 1);
            var map = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, RowCount = 4 };
            for (int i = 0; i < 4; i++) map.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 25));
            for (int i = 0; i < 4; i++) map.RowStyles.Add(new RowStyle(SizeType.Percent, 25));
            content.Controls.Add(map, 0, 2);
            content.SetColumnSpan(map, 2);
            string[] labels = { "Название", "Источники", "Папка назначения", "Исключения",
                "Включать подпапки", "Число копий", "Время запуска" };
            var keys = data.SelectMany(s => s.Values.Keys).Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToArray();
            for (int i = 0; i < fields.Length; i++)
            {
                var combo = fields[i] = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
                combo.Items.Add("");
                combo.Items.AddRange(keys);
                string match = Aliases[i].Select(a => keys.FirstOrDefault(k =>
                    String.Equals(k, a, StringComparison.OrdinalIgnoreCase))).FirstOrDefault(k => k != null);
                combo.SelectedItem = match ?? "";
                int col = (i % 2) * 2;
                map.Controls.Add(new Label { Text = labels[i], Dock = DockStyle.Fill,
                    TextAlign = ContentAlignment.MiddleLeft }, col, i / 2);
                map.Controls.Add(combo, col + 1, i / 2);
            }
            sections.Items.AddRange(data.Cast<object>().ToArray());
            sections.SelectedIndexChanged += delegate
            {
                var item = sections.SelectedItem as IniSection;
                preview.Lines = item == null ? new string[0] : item.Values.Select(pair =>
                    pair.Key + " = " + (Sensitive(pair.Key) ? "(скрыто)" : pair.Value)).ToArray();
            };
            sections.SelectedIndex = 0;
            content.Controls.Add(report, 0, 3);
            content.SetColumnSpan(report, 2);
            var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft };
            var import = new Button { Text = "Импортировать", AutoSize = true };
            var check = new Button { Text = "Проверить", AutoSize = true };
            var close = new Button { Text = "Закрыть", AutoSize = true };
            import.Click += delegate { ConvertSelected(true); };
            check.Click += delegate { ConvertSelected(false); };
            close.Click += delegate { Close(); };
            actions.Controls.AddRange(new Control[] { close, import, check });
            content.Controls.Add(actions, 0, 4);
            content.SetColumnSpan(actions, 2);
            Controls.Add(content);
        }

        private static bool Sensitive(string key)
        {
            return new[] { "password", "passwd", "pwd", "secret" }.Any(s =>
                key.IndexOf(s, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private string Field(IniSection section, int index)
        {
            string key = (string)fields[index].SelectedItem;
            if (Sensitive(key)) throw new ArgumentException("Поле пароля нельзя сопоставить с параметром задания.");
            return section.Value(key);
        }

        private void ConvertSelected(bool save)
        {
            var output = new List<string>();
            if (sections.CheckedItems.Count == 0) { report.Text = "Отметьте секции для переноса."; return; }
            var imported = new List<IniSection>();
            foreach (IniSection section in sections.CheckedItems)
            {
                try
                {
                    string name = Field(section, 0);
                    var job = new Job { Name = String.IsNullOrWhiteSpace(name) ? section.Name : name,
                        Sources = String.Join(Environment.NewLine, Field(section, 1).Split(';').Select(x => x.Trim().Trim('"'))),
                        Destination = Field(section, 2), Exclude = Field(section, 3) };
                    string recursion = Field(section, 4).ToLowerInvariant();
                    if (new[] { "0", "false", "no" }.Contains(recursion)) job.Recursive = false;
                    else if (!new[] { "", "1", "true", "yes", "-1" }.Contains(recursion))
                        throw new ArgumentException("Не удалось понять параметр подпапок: " + recursion);
                    string keep = Field(section, 5);
                    if (keep.Length > 0 && !Int32.TryParse(keep, out job.Keep))
                        throw new ArgumentException("Число копий должно быть целым числом.");
                    string at = Field(section, 6);
                    if (at.Length > 0)
                    {
                        TimeSpan time;
                        if (!TimeSpan.TryParse(at, System.Globalization.CultureInfo.InvariantCulture, out time) ||
                            time < TimeSpan.Zero || time >= TimeSpan.FromDays(1))
                            throw new ArgumentException("Время запуска должно быть в формате ЧЧ:ММ.");
                        job.At = time.ToString(@"hh\:mm");
                    }
                    job.Validate();
                    if (save) { Store.Save(job); imported.Add(section); }
                    output.Add(job.Name + " — " + (save ? "импортировано" : "готово к импорту") +
                        ". Проверьте режим, папки и расписание. Автозапуск выключен.\r\n  " +
                        String.Join("; ", Store.Lines(job.Sources)) + " → " + job.Destination);
                }
                catch (Exception error) { output.Add(section.Name + " — " + error.Message); }
            }
            foreach (IniSection section in imported) sections.Items.Remove(section);
            report.Lines = output.ToArray();
        }
    }
}

#endif
