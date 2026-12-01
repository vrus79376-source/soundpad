using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace TinySoundpad
{
    class SoundItem
    {
        public string Path;
        public int Mods;   // 1 = Alt, 2 = Ctrl, 4 = Shift
        public Keys Key;
    }

    class DevItem
    {
        public string Name;
        public int Id;     // -2 = off, -1 = default, 0.. = device number
        public override string ToString() { return Name; }
    }

    class Playing
    {
        public WaveOutEvent Out;
        public MediaFoundationReader Reader;
        public VolumeSampleProvider Vol;
    }

    static class Util
    {
        public static string HotkeyText(int mods, Keys key)
        {
            if (key == Keys.None) return "-";
            string s = "";
            if ((mods & 2) != 0) s += "Ctrl+";
            if ((mods & 1) != 0) s += "Alt+";
            if ((mods & 4) != 0) s += "Shift+";
            return s + key.ToString();
        }
    }

    class HotkeyDialog : Form
    {
        public int Mods;
        public Keys Key = Keys.None;

        public HotkeyDialog(string soundName)
        {
            Text = "Хоткей";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterParent;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            ClientSize = new Size(400, 140);
            KeyPreview = true;

            var lbl = new Label();
            lbl.Dock = DockStyle.Fill;
            lbl.TextAlign = ContentAlignment.MiddleCenter;
            lbl.Text = "Нажми сочетание клавиш для:\n" + soundName +
                       "\n\nЛучше F1-F12, Numpad или с Ctrl/Alt.\nEsc - отмена, Delete - убрать хоткей";
            Controls.Add(lbl);

            KeyDown += OnKey;
        }

        void OnKey(object sender, KeyEventArgs e)
        {
            e.Handled = true;
            e.SuppressKeyPress = true;

            Keys k = e.KeyCode;
            if (k == Keys.Escape) { DialogResult = DialogResult.Cancel; return; }
            if (k == Keys.Delete) { Mods = 0; Key = Keys.None; DialogResult = DialogResult.OK; return; }
            if (k == Keys.ControlKey || k == Keys.ShiftKey || k == Keys.Menu ||
                k == Keys.LWin || k == Keys.RWin) return;

            Mods = (e.Alt ? 1 : 0) | (e.Control ? 2 : 0) | (e.Shift ? 4 : 0);
            Key = k;
            DialogResult = DialogResult.OK;
        }
    }

    class MainForm : Form
    {
        [DllImport("user32.dll")]
        static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
        [DllImport("user32.dll")]
        static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        const int WM_HOTKEY = 0x0312;
        const int StopId = 1000;
        const uint MOD_NOREPEAT = 0x4000;

        static readonly string[] AllowedExt = { ".mp3", ".wav", ".flac", ".m4a", ".aac", ".wma", ".aiff" };

        readonly List<SoundItem> sounds = new List<SoundItem>();
        readonly List<Playing> active = new List<Playing>();

        ComboBox cbOut, cbMon;
        TrackBar tbVol;
        Label lblVolVal, status;
        CheckBox chkSolo;
        ListView lv;
        NotifyIcon tray;

        int registeredCount = 0;
        bool loading = true;

        static string SettingsDir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TinySoundpad"); }
        }
        static string SettingsFile { get { return Path.Combine(SettingsDir, "settings.txt"); } }

        public MainForm()
        {
            Text = "Tiny Soundpad";
            ClientSize = new Size(620, 440);
            MinimumSize = new Size(640, 380);
            StartPosition = FormStartPosition.CenterScreen;
            AllowDrop = true;
            DragEnter += OnDragEnter;
            DragDrop += OnDragDrop;

            BuildUi();
            FillDevices();
            LoadSettings();
            loading = false;
            RefreshList();
            UpdateVolLabel();
        }

        // ---------------------------------------------------------------- UI

        void BuildUi()
        {
            // list (Fill) - added first so it gets the remaining space
            lv = new ListView();
            lv.Dock = DockStyle.Fill;
            lv.View = View.Details;
            lv.FullRowSelect = true;
            lv.HideSelection = false;
            lv.MultiSelect = false;
            lv.AllowDrop = true;
            lv.Columns.Add("Звук", 400);
            lv.Columns.Add("Хоткей", 170);
            lv.DoubleClick += delegate { PlaySelected(); };
            lv.KeyDown += delegate (object s, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Delete) RemoveSelected();
                else if (e.KeyCode == Keys.Enter) PlaySelected();
            };
            lv.DragEnter += OnDragEnter;
            lv.DragDrop += OnDragDrop;
            Controls.Add(lv);

            // bottom panel
            var bottom = new Panel();
            bottom.Dock = DockStyle.Bottom;
            bottom.Height = 76;
            Controls.Add(bottom);

            bottom.Controls.Add(MakeButton("Добавить...", 10, delegate { AddDialog(); }, 100));
            bottom.Controls.Add(MakeButton("Удалить", 116, delegate { RemoveSelected(); }, 100));
            bottom.Controls.Add(MakeButton("Задать хоткей", 222, delegate { SetHotkey(); }, 130));
            bottom.Controls.Add(MakeButton("Играть", 358, delegate { PlaySelected(); }, 100));
            bottom.Controls.Add(MakeButton("Стоп", 464, delegate { StopAll(); }, 100));

            status = new Label();
            status.Left = 10;
            status.Top = 48;
            status.Width = 590;
            status.Height = 20;
            status.AutoEllipsis = true;
            status.Anchor = AnchorStyles.Left | AnchorStyles.Bottom | AnchorStyles.Right;
            bottom.Controls.Add(status);

            // top panel
            var top = new Panel();
            top.Dock = DockStyle.Top;
            top.Height = 104;
            Controls.Add(top);

            top.Controls.Add(MakeLabel("Вывод (в микрофон / кабель):", 10, 8));
            cbOut = new ComboBox();
            cbOut.DropDownStyle = ComboBoxStyle.DropDownList;
            cbOut.SetBounds(10, 28, 290, 24);
            cbOut.SelectedIndexChanged += delegate { SaveSettings(); };
            top.Controls.Add(cbOut);

            top.Controls.Add(MakeLabel("Мне в наушники:", 315, 8));
            cbMon = new ComboBox();
            cbMon.DropDownStyle = ComboBoxStyle.DropDownList;
            cbMon.SetBounds(315, 28, 290, 24);
            cbMon.SelectedIndexChanged += delegate { SaveSettings(); };
            top.Controls.Add(cbMon);

            top.Controls.Add(MakeLabel("Громкость:", 10, 66));
            tbVol = new TrackBar();
            tbVol.Minimum = 0;
            tbVol.Maximum = 150;
            tbVol.TickFrequency = 25;
            tbVol.Value = 100;
            tbVol.SetBounds(80, 58, 220, 40);
            tbVol.Scroll += delegate { OnVolumeChanged(); };
            top.Controls.Add(tbVol);

            lblVolVal = MakeLabel("100%", 305, 66);
            top.Controls.Add(lblVolVal);

            chkSolo = new CheckBox();
            chkSolo.Text = "Один звук за раз";
            chkSolo.AutoSize = true;
            chkSolo.Left = 380;
            chkSolo.Top = 64;
            chkSolo.CheckedChanged += delegate { SaveSettings(); };
            top.Controls.Add(chkSolo);

            // tray
            tray = new NotifyIcon();
            tray.Icon = SystemIcons.Application;
            tray.Text = "Tiny Soundpad";
            tray.Visible = true;
            var menu = new ContextMenuStrip();
            menu.Items.Add("Открыть", null, delegate { ShowMe(); });
            menu.Items.Add("Стоп всё", null, delegate { StopAll(); });
            menu.Items.Add("Выход", null, delegate { Close(); });
            tray.ContextMenuStrip = menu;
            tray.DoubleClick += delegate { ShowMe(); };
        }

        static Label MakeLabel(string text, int x, int y)
        {
            var l = new Label();
            l.Text = text;
            l.AutoSize = true;
            l.Left = x;
            l.Top = y;
            return l;
        }

        static Button MakeButton(string text, int x, EventHandler onClick, int width)
        {
            var b = new Button();
            b.Text = text;
            b.SetBounds(x, 8, width, 30);
            b.Click += onClick;
            return b;
        }

        void ShowMe()
        {
            Show();
            WindowState = FormWindowState.Normal;
            Activate();
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (WindowState == FormWindowState.Minimized) Hide();
        }

        void SetStatus(string s) { status.Text = s; }

        // ---------------------------------------------------------------- devices

        void FillDevices()
        {
            cbOut.Items.Add(new DevItem { Name = "По умолчанию", Id = -1 });
            cbMon.Items.Add(new DevItem { Name = "Выключено", Id = -2 });
            cbMon.Items.Add(new DevItem { Name = "По умолчанию", Id = -1 });

            int cableIndex = -1;
            for (int i = 0; i < WaveOut.DeviceCount; i++)
            {
                string name = WaveOut.GetCapabilities(i).ProductName;
                cbOut.Items.Add(new DevItem { Name = name, Id = i });
                cbMon.Items.Add(new DevItem { Name = name, Id = i });
                if (cableIndex < 0 && name.IndexOf("CABLE", StringComparison.OrdinalIgnoreCase) >= 0)
                    cableIndex = cbOut.Items.Count - 1;
            }

            cbOut.SelectedIndex = cableIndex >= 0 ? cableIndex : 0;
            cbMon.SelectedIndex = 1;
        }

        static int SelectedId(ComboBox cb)
        {
            var d = cb.SelectedItem as DevItem;
            return d == null ? -1 : d.Id;
        }

        static void SelectByName(ComboBox cb, string name)
        {
            for (int i = 0; i < cb.Items.Count; i++)
            {
                if (((DevItem)cb.Items[i]).Name == name) { cb.SelectedIndex = i; return; }
            }
        }

        // ---------------------------------------------------------------- list actions

        void RefreshList()
        {
            int sel = lv.SelectedIndices.Count > 0 ? lv.SelectedIndices[0] : -1;
            lv.BeginUpdate();
            lv.Items.Clear();
            foreach (var s in sounds)
            {
                var it = new ListViewItem(Path.GetFileNameWithoutExtension(s.Path));
                it.SubItems.Add(Util.HotkeyText(s.Mods, s.Key));
                lv.Items.Add(it);
            }
            lv.EndUpdate();
            if (sel >= 0 && sel < lv.Items.Count)
            {
                lv.Items[sel].Selected = true;
                lv.Items[sel].Focused = true;
            }
        }

        int SelectedIndex()
        {
            return lv.SelectedIndices.Count > 0 ? lv.SelectedIndices[0] : -1;
        }

        void AddDialog()
        {
            using (var d = new OpenFileDialog())
            {
                d.Multiselect = true;
                d.Filter = "Звуки|*.mp3;*.wav;*.flac;*.m4a;*.aac;*.wma;*.aiff|Все файлы|*.*";
                if (d.ShowDialog(this) == DialogResult.OK) AddFiles(d.FileNames);
            }
        }

        void AddFiles(IEnumerable<string> files)
        {
            foreach (var f in files)
            {
                string ext = Path.GetExtension(f).ToLowerInvariant();
                if (!AllowedExt.Contains(ext)) continue;
                if (sounds.Any(s => string.Equals(s.Path, f, StringComparison.OrdinalIgnoreCase))) continue;
                sounds.Add(new SoundItem { Path = f, Mods = 0, Key = Keys.None });
            }
            RefreshList();
            SaveSettings();
            RegisterHotkeys();
        }

        void RemoveSelected()
        {
            int i = SelectedIndex();
            if (i < 0) return;
            sounds.RemoveAt(i);
            RefreshList();
            SaveSettings();
            RegisterHotkeys();
        }

        void SetHotkey()
        {
            int i = SelectedIndex();
            if (i < 0) { SetStatus("Сначала выбери звук в списке."); return; }
            var s = sounds[i];
            using (var d = new HotkeyDialog(Path.GetFileNameWithoutExtension(s.Path)))
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                s.Mods = d.Mods;
                s.Key = d.Key;
            }
            RefreshList();
            SaveSettings();
            RegisterHotkeys();
        }

        void OnDragEnter(object sender, DragEventArgs e)
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop)) e.Effect = DragDropEffects.Copy;
        }

        void OnDragDrop(object sender, DragEventArgs e)
        {
            var files = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (files != null) AddFiles(files);
        }

        // ---------------------------------------------------------------- hotkeys

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            RegisterHotkeys();
        }

        void RegisterHotkeys()
        {
            if (!IsHandleCreated) return;

            for (int i = 1; i <= registeredCount; i++) UnregisterHotKey(Handle, i);
            UnregisterHotKey(Handle, StopId);
            registeredCount = sounds.Count;

            var failed = new List<string>();
            for (int i = 0; i < sounds.Count; i++)
            {
                var s = sounds[i];
                if (s.Key == Keys.None) continue;
                if (!RegisterHotKey(Handle, i + 1, (uint)s.Mods | MOD_NOREPEAT, (uint)s.Key))
                    failed.Add(Util.HotkeyText(s.Mods, s.Key));
            }

            // Ctrl+Alt+S = stop everything
            RegisterHotKey(Handle, StopId, 2u | 1u | MOD_NOREPEAT, (uint)Keys.S);

            if (failed.Count > 0)
                SetStatus("Хоткей занят другой программой: " + string.Join(", ", failed.ToArray()));
            else
                SetStatus("Стоп всех звуков: Ctrl+Alt+S. Файлы можно перетащить мышкой в окно.");
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_HOTKEY)
            {
                int id = m.WParam.ToInt32();
                if (id == StopId) StopAll();
                else if (id >= 1 && id <= sounds.Count) Play(sounds[id - 1]);
            }
            base.WndProc(ref m);
        }

        // ---------------------------------------------------------------- playback

        void PlaySelected()
        {
            int i = SelectedIndex();
            if (i < 0) { SetStatus("Сначала выбери звук в списке."); return; }
            Play(sounds[i]);
        }

        void Play(SoundItem s)
        {
            if (!File.Exists(s.Path)) { SetStatus("Файл не найден: " + s.Path); return; }
            if (chkSolo.Checked) StopAll();

            int o = SelectedId(cbOut);
            int m = SelectedId(cbMon);
            StartOn(s.Path, o);
            if (m != -2 && m != o) StartOn(s.Path, m);
        }

        void StartOn(string path, int deviceNumber)
        {
            try
            {
                var reader = new MediaFoundationReader(path);
                var vol = new VolumeSampleProvider(reader.ToSampleProvider());
                vol.Volume = tbVol.Value / 100f;
                var wo = new WaveOutEvent();
                wo.DeviceNumber = deviceNumber;
                wo.Init(new SampleToWaveProvider16(vol));

                var p = new Playing { Out = wo, Reader = reader, Vol = vol };
                wo.PlaybackStopped += delegate
                {
                    active.Remove(p);
                    try { wo.Dispose(); } catch { }
                    try { reader.Dispose(); } catch { }
                };
                active.Add(p);
                wo.Play();
            }
            catch (Exception ex)
            {
                SetStatus("Ошибка воспроизведения: " + ex.Message);
            }
        }

        void StopAll()
        {
            foreach (var p in active.ToArray())
            {
                try { p.Out.Stop(); } catch { }
            }
        }

        void OnVolumeChanged()
        {
            UpdateVolLabel();
            float v = tbVol.Value / 100f;
            foreach (var p in active.ToArray()) p.Vol.Volume = v;
            SaveSettings();
        }

        void UpdateVolLabel() { lblVolVal.Text = tbVol.Value + "%"; }

        // ---------------------------------------------------------------- settings

        void SaveSettings()
        {
            if (loading) return;
            try
            {
                Directory.CreateDirectory(SettingsDir);
                var lines = new List<string>();
                var o = cbOut.SelectedItem as DevItem;
                var m = cbMon.SelectedItem as DevItem;
                if (o != null) lines.Add("out=" + o.Name);
                if (m != null) lines.Add("mon=" + m.Name);
                lines.Add("vol=" + tbVol.Value);
                lines.Add("solo=" + (chkSolo.Checked ? "1" : "0"));
                foreach (var s in sounds)
                    lines.Add("snd=" + s.Path + "|" + s.Mods + "|" + (int)s.Key);
                File.WriteAllLines(SettingsFile, lines.ToArray());
            }
            catch { }
        }

        void LoadSettings()
        {
            try
            {
                if (!File.Exists(SettingsFile)) return;
                foreach (var line in File.ReadAllLines(SettingsFile))
                {
                    int eq = line.IndexOf('=');
                    if (eq < 0) continue;
                    string k = line.Substring(0, eq);
                    string v = line.Substring(eq + 1);

                    if (k == "out") SelectByName(cbOut, v);
                    else if (k == "mon") SelectByName(cbMon, v);
                    else if (k == "vol")
                    {
                        int n;
                        if (int.TryParse(v, out n)) tbVol.Value = Math.Max(0, Math.Min(150, n));
                    }
                    else if (k == "solo") chkSolo.Checked = (v == "1");
                    else if (k == "snd")
                    {
                        var parts = v.Split('|');
                        if (parts.Length != 3) continue;
                        int mods, key;
                        if (!int.TryParse(parts[1], out mods) || !int.TryParse(parts[2], out key)) continue;
                        sounds.Add(new SoundItem { Path = parts[0], Mods = mods, Key = (Keys)key });
                    }
                }
            }
            catch { }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            SaveSettings();
            StopAll();
            tray.Visible = false;
            tray.Dispose();
            base.OnFormClosing(e);
        }
    }

    static class Program
    {
        [STAThread]
        static void Main()
        {
            bool created;
            using (var mutex = new Mutex(true, "TinySoundpad_single_instance", out created))
            {
                if (!created)
                {
                    MessageBox.Show("Tiny Soundpad уже запущен (смотри значок в трее).");
                    return;
                }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new MainForm());
            }
        }
    }
}
