using System;
using System.Drawing;
using System.Windows.Forms;
using Microsoft.Win32;

namespace TiBackUp
{
    // Visual-only theme support. Settings are per Windows user and never touch backup data.
    internal static class UiTheme
    {
        private const string RegistryPath = @"Software\TiBackUp";
        private const string ThemeValue = "UiTheme";
        private static bool dark;

        internal static bool IsDark { get { return dark; } }

        private static Color Window { get { return dark ? Color.FromArgb(30, 34, 41) : Color.FromArgb(246, 248, 251); } }
        private static Color Surface { get { return dark ? Color.FromArgb(39, 45, 54) : Color.White; } }
        private static Color Text { get { return dark ? Color.FromArgb(232, 237, 243) : Color.FromArgb(39, 52, 68); } }
        private static Color Muted { get { return dark ? Color.FromArgb(164, 175, 190) : Color.FromArgb(105, 119, 137); } }
        private static Color Accent { get { return dark ? Color.FromArgb(91, 157, 224) : Color.FromArgb(40, 120, 199); } }
        private static Color Border { get { return dark ? Color.FromArgb(65, 74, 87) : Color.FromArgb(222, 228, 236); } }

        static UiTheme()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RegistryPath))
                    dark = key != null && String.Equals(Convert.ToString(key.GetValue(ThemeValue, "Light")),
                        "Dark", StringComparison.OrdinalIgnoreCase);
            }
            catch { dark = false; }
        }

        internal static void Toggle()
        {
            dark = !dark;
            try
            {
                using (RegistryKey key = Registry.CurrentUser.CreateSubKey(RegistryPath))
                    if (key != null) key.SetValue(ThemeValue, dark ? "Dark" : "Light", RegistryValueKind.String);
            }
            catch { }
            foreach (Form form in Application.OpenForms)
                Apply(form);
        }

        internal static void Apply(Control root)
        {
            if (root == null) return;
            root.BackColor = Window;
            root.ForeColor = Text;
            ApplyChildren(root);
        }

        private static void ApplyChildren(Control parent)
        {
            foreach (Control control in parent.Controls)
            {
                control.ForeColor = Text;
                string role = control.Tag as string;
                if (control is Form || control is TableLayoutPanel || control is FlowLayoutPanel ||
                    control is Panel || control is TabPage || control is TabControl)
                    control.BackColor = Window;
                else if (control is ListBox || control is TextBox || control is RichTextBox ||
                    control is ComboBox || control is NumericUpDown || control is MaskedTextBox ||
                    control is DateTimePicker)
                    control.BackColor = Surface;
                else if (control is Button)
                {
                    Button button = (Button)control;
                    button.FlatStyle = FlatStyle.Flat;
                    button.FlatAppearance.BorderColor = Border;
                    button.BackColor = Surface;
                    button.ForeColor = Text;
                    if (role == "selected-nav" || role == "primary")
                    {
                        button.BackColor = dark ? Color.FromArgb(42, 105, 165) : Color.FromArgb(35, 101, 171);
                        button.ForeColor = Color.White;
                        button.FlatAppearance.BorderColor = button.BackColor;
                    }
                    else if (role == "nav")
                    {
                        button.BackColor = Window;
                        button.FlatAppearance.BorderColor = Window;
                    }
                    button.FlatAppearance.MouseOverBackColor = role == "selected-nav" || role == "primary" ? Color.FromArgb(32, 90, 150) : Border;
                }
                else if (control is LinkLabel)
                {
                    control.BackColor = Window;
                    LinkLabel link = (LinkLabel)control;
                    link.LinkColor = Accent;
                    link.ActiveLinkColor = Accent;
                    link.VisitedLinkColor = Accent;
                }
                else if (control is CheckBox || control is RadioButton || control is Label)
                {
                    control.BackColor = Window;
                    if (role == "danger") control.ForeColor = dark ? Color.FromArgb(255, 160, 160) : Color.FromArgb(155, 34, 34);
                    if (role == "muted") control.ForeColor = Muted;
                }
                if (control is DateTimePicker)
                {
                    DateTimePicker picker = (DateTimePicker)control;
                    picker.CalendarMonthBackground = Surface;
                    picker.CalendarForeColor = Text;
                    picker.CalendarTitleBackColor = Window;
                    picker.CalendarTitleForeColor = Text;
                }
                ApplyChildren(control);
            }
        }
    }
}
