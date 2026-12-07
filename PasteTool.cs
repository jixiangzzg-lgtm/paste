using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace PasteTool
{
    public class ClipboardEntry
    {
        public string Id { get; set; }
        public string Type { get; set; }
        public string Text { get; set; }
        public string ImageFile { get; set; }
        public string Source { get; set; }
        public DateTime CreatedUtc { get; set; }
        public bool Pinned { get; set; }
        public bool Favorite { get; set; }
        public string Group { get; set; }
        public string Note { get; set; }
    }

    public class AppSettings
    {
        public int RetentionDays { get; set; }
        public int MaxItems { get; set; }
        public string ExcludedApps { get; set; }
        public uint HotkeyModifiers { get; set; }
        public int HotkeyKey { get; set; }
        public int PreviewFontLevel { get; set; }

        public AppSettings()
        {
            RetentionDays = 30;
            MaxItems = 200;
            ExcludedApps = "1password,bitwarden,keepass,keepassxc";
            HotkeyModifiers = 0x0002;
            HotkeyKey = (int)Keys.Space;
            PreviewFontLevel = 1;
        }
    }

    internal sealed class TranslationResult
    {
        public string SourceText { get; set; }
        public string TranslatedText { get; set; }
    }

    internal static class NativeMethods
    {
        [DllImport("user32.dll")] internal static extern bool AddClipboardFormatListener(IntPtr handle);
        [DllImport("user32.dll")] internal static extern bool RemoveClipboardFormatListener(IntPtr handle);
        [DllImport("user32.dll")] internal static extern bool RegisterHotKey(IntPtr handle, int id, uint modifiers, uint key);
        [DllImport("user32.dll")] internal static extern bool UnregisterHotKey(IntPtr handle, int id);
        [DllImport("user32.dll")] internal static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] internal static extern IntPtr GetClipboardOwner();
        [DllImport("user32.dll")] internal static extern bool SetForegroundWindow(IntPtr handle);
        [DllImport("user32.dll")] internal static extern uint GetWindowThreadProcessId(IntPtr handle, out uint processId);
        [DllImport("user32.dll")] internal static extern uint GetClipboardSequenceNumber();
    }

    public sealed class MainForm : Form
    {
        private const int ClipboardUpdate = 0x031D;
        private const int HotkeyMessage = 0x0312;
        private readonly string dataDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PasteTool");
        private readonly JavaScriptSerializer serializer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
        private readonly List<ClipboardEntry> entries = new List<ClipboardEntry>();
        private readonly TextBox search = new TextBox();
        private readonly ComboBox typeFilter = new ComboBox();
        private readonly ComboBox groupFilter = new ComboBox();
        private readonly Button favoritesFilter = new Button();
        private bool showFavorites;
        private readonly ListView list = new ListView();
        private readonly TextBox textPreview = new TextBox();
        private readonly TextBox translatedPreview = new TextBox();
        private readonly TextBox compareOriginal = new TextBox();
        private readonly TextBox compareTranslated = new TextBox();
        private readonly TabControl previewTabs = new TabControl();
        private readonly ComboBox previewFontLevel = new ComboBox();
        private readonly Button savePreview = new Button();
        private readonly PictureBox imagePreview = new PictureBox();
        private readonly Label status = new Label();
        private readonly NotifyIcon tray = new NotifyIcon();
        private readonly Timer captureTimer = new Timer();
        private readonly Timer reopenTimer = new Timer();
        private readonly System.Threading.EventWaitHandle reopenSignal;
        private AppSettings settings = new AppSettings();
        private IntPtr targetWindow;
        private uint ownClipboardSequence;
        private bool exiting;
        private bool paused;
        private bool hotkeyRegistered;
        private string previewEntryId;
        private readonly Dictionary<string, string> previewDrafts = new Dictionary<string, string>();
        private readonly Dictionary<string, TranslationResult> translations = new Dictionary<string, TranslationResult>();
        private readonly HttpClient translationClient = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        private bool loadingPreview;
        private bool translating;
        private Font previewFont;

        public MainForm(System.Threading.EventWaitHandle reopenSignal)
        {
            this.reopenSignal = reopenSignal;
            Text = "PasteTool";
            Width = 960;
            Height = 550;
            MinimumSize = new Size(780, 400);
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Microsoft YaHei UI", 9F);
            KeyPreview = true;
            Icon = SystemIcons.Application;
            BuildInterface();
            ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;
            translationClient.DefaultRequestHeaders.UserAgent.ParseAdd("PasteTool/1.0");
            Directory.CreateDirectory(dataDirectory);
            LoadData();
            RefreshGroupFilter();
            previewFontLevel.SelectedIndex = Math.Max(0, Math.Min(2, settings.PreviewFontLevel));
            ApplyPreviewFontSize();
            RefreshList();
            BuildTray();
            captureTimer.Interval = 180;
            captureTimer.Tick += (sender, args) => { captureTimer.Stop(); CaptureClipboard(); };
            reopenTimer.Interval = 100;
            reopenTimer.Tick += (sender, args) =>
            {
                if (this.reopenSignal.WaitOne(0)) { LogDiagnostic("reopen signal received"); ShowPanel(false); }
            };
            reopenTimer.Start();
            KeyDown += OnKeyDown;
            FormClosing += OnFormClosing;
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            NativeMethods.AddClipboardFormatListener(Handle);
            hotkeyRegistered = NativeMethods.RegisterHotKey(Handle, 1, settings.HotkeyModifiers, (uint)settings.HotkeyKey);
            LogDiagnostic("hotkey registration: " + hotkeyRegistered + ", " + HotkeyLabel(settings.HotkeyModifiers, settings.HotkeyKey));
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            NativeMethods.RemoveClipboardFormatListener(Handle);
            if (hotkeyRegistered) NativeMethods.UnregisterHotKey(Handle, 1);
            base.OnHandleDestroyed(e);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            search.Focus();
            if (!hotkeyRegistered) tray.ShowBalloonTip(5000, "PasteTool", "快捷键已被占用，请通过托盘打开面板并修改快捷键。", ToolTipIcon.Warning);
        }

        protected override void WndProc(ref Message message)
        {
            if (message.Msg == ClipboardUpdate)
            {
                if (!paused && NativeMethods.GetClipboardSequenceNumber() != ownClipboardSequence) { captureTimer.Stop(); captureTimer.Start(); }
            }
            else if (message.Msg == HotkeyMessage && message.WParam.ToInt32() == 1)
            {
                LogDiagnostic("hotkey received");
                BeginInvoke((Action)(() =>
                {
                    if (Visible) Hide();
                    else ShowPanel(true);
                }));
            }
            base.WndProc(ref message);
        }

        private void BuildInterface()
        {
            var top = new Panel { Dock = DockStyle.Top, Height = 52, Padding = new Padding(12) };
            search.Dock = DockStyle.Fill;
            search.Font = new Font(Font.FontFamily, 11F);
            search.TextChanged += (sender, args) => RefreshList();
            search.KeyDown += (sender, args) =>
            {
                if (args.KeyCode == Keys.Down && list.Items.Count > 0) { list.Focus(); list.Items[0].Selected = true; args.Handled = true; }
                else if (args.KeyCode == Keys.Enter && list.Items.Count > 0) { PasteEntry((ClipboardEntry)list.Items[0].Tag); args.SuppressKeyPress = true; }
            };
            typeFilter.Dock = DockStyle.Right;
            typeFilter.Width = 110;
            typeFilter.DropDownStyle = ComboBoxStyle.DropDownList;
            typeFilter.Items.AddRange(new object[] { "全部", "文本", "链接", "图片" });
            typeFilter.SelectedIndex = 0;
            typeFilter.SelectedIndexChanged += (sender, args) => RefreshList();
            groupFilter.Dock = DockStyle.Right;
            groupFilter.Width = 135;
            groupFilter.DropDownStyle = ComboBoxStyle.DropDownList;
            groupFilter.SelectedIndexChanged += (sender, args) => RefreshList();
            favoritesFilter.Dock = DockStyle.Right;
            favoritesFilter.Width = 86;
            favoritesFilter.Text = "☆ 收藏";
            favoritesFilter.Click += (sender, args) =>
            {
                showFavorites = !showFavorites;
                favoritesFilter.Text = showFavorites ? "★ 收藏" : "☆ 收藏";
                favoritesFilter.BackColor = showFavorites ? Color.LightGoldenrodYellow : SystemColors.Control;
                RefreshList();
            };
            top.Controls.Add(search);
            top.Controls.Add(groupFilter);
            top.Controls.Add(typeFilter);
            top.Controls.Add(favoritesFilter);

            list.Dock = DockStyle.Fill;
            list.View = View.Details;
            list.FullRowSelect = true;
            list.HideSelection = false;
            list.MultiSelect = false;
            list.Columns.Add("类型", 70);
            list.Columns.Add("内容", 195);
            list.Columns.Add("备注", 105);
            list.Columns.Add("分组", 75);
            list.Columns.Add("来源", 80);
            list.Columns.Add("时间", 90);
            list.SelectedIndexChanged += (sender, args) => RefreshPreview();
            var listMenu = new ContextMenuStrip();
            var translateItem = listMenu.Items.Add("英译中 (T)", null, (sender, args) => TranslateSelected());
            var favoriteItem = listMenu.Items.Add("收藏/取消收藏", null, (sender, args) => ToggleFavorite());
            var groupItem = listMenu.Items.Add("设置分组", null, (sender, args) => SetGroup());
            var noteItem = listMenu.Items.Add("编辑备注", null, (sender, args) => EditNote());
            listMenu.Opening += (sender, args) =>
            {
                var entry = SelectedEntry();
                translateItem.Enabled = !translating && entry != null && entry.Type != "图片";
                favoriteItem.Enabled = entry != null;
                groupItem.Enabled = entry != null;
                noteItem.Enabled = entry != null && entry.Type != "图片";
            };
            list.ContextMenuStrip = listMenu;
            list.MouseDown += (sender, args) =>
            {
                if (args.Button != MouseButtons.Right) return;
                var row = list.GetItemAt(args.X, args.Y);
                if (row != null) row.Selected = true;
            };
            list.MouseDoubleClick += (sender, args) =>
            {
                if (args.Button != MouseButtons.Left) return;
                var row = list.GetItemAt(args.X, args.Y);
                if (row == null) return;
                row.Selected = true;
                CopySelected();
            };
            list.KeyDown += (sender, args) =>
            {
                if (args.KeyCode == Keys.Enter) { PasteSelected(); args.SuppressKeyPress = true; }
                if (args.KeyCode == Keys.Delete) { DeleteSelected(); args.SuppressKeyPress = true; }
                if (args.KeyCode == Keys.T && args.Modifiers == Keys.None) { TranslateSelected(); args.SuppressKeyPress = true; }
            };

            var preview = new Panel { Dock = DockStyle.Fill, Padding = new Padding(10) };
            var toolbar = new Panel { Dock = DockStyle.Top, Height = 32 };
            var title = new Label { Dock = DockStyle.Fill, Text = "预览", TextAlign = ContentAlignment.MiddleLeft, Font = new Font(Font, FontStyle.Bold) };
            previewFontLevel.Dock = DockStyle.Right;
            previewFontLevel.Width = 90;
            previewFontLevel.DropDownStyle = ComboBoxStyle.DropDownList;
            previewFontLevel.Items.AddRange(new object[] { "小", "中", "大" });
            previewFontLevel.SelectedIndexChanged += (sender, args) =>
            {
                if (previewFontLevel.SelectedIndex < 0) return;
                ApplyPreviewFontSize();
                settings.PreviewFontLevel = previewFontLevel.SelectedIndex;
                SaveSettings();
            };
            toolbar.Controls.Add(title);
            toolbar.Controls.Add(previewFontLevel);
            textPreview.Dock = DockStyle.Fill;
            textPreview.Multiline = true;
            textPreview.ScrollBars = ScrollBars.Vertical;
            textPreview.TextChanged += (sender, args) =>
            {
                if (loadingPreview || previewEntryId == null) return;
                previewDrafts[previewEntryId] = textPreview.Text;
                UpdateTranslationViews(SelectedEntry());
                UpdateSaveButton();
            };
            savePreview.Text = "保存修改";
            savePreview.Dock = DockStyle.Bottom;
            savePreview.Height = 30;
            savePreview.Click += (sender, args) => SavePreview();
            imagePreview.Dock = DockStyle.Fill;
            imagePreview.SizeMode = PictureBoxSizeMode.Zoom;
            imagePreview.Visible = false;
            previewTabs.Dock = DockStyle.Fill;
            var originalPage = new TabPage("原文");
            var translationPage = new TabPage("翻译");
            var comparisonPage = new TabPage("对比");
            originalPage.Controls.Add(textPreview);
            translatedPreview.Dock = DockStyle.Fill;
            translatedPreview.Multiline = true;
            translatedPreview.ReadOnly = true;
            translatedPreview.ScrollBars = ScrollBars.Vertical;
            translationPage.Controls.Add(translatedPreview);
            var comparison = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Vertical, SplitterWidth = 6, Panel1MinSize = 80, Panel2MinSize = 80 };
            compareOriginal.Dock = DockStyle.Fill;
            compareOriginal.Multiline = true;
            compareOriginal.ReadOnly = true;
            compareOriginal.ScrollBars = ScrollBars.Vertical;
            compareTranslated.Dock = DockStyle.Fill;
            compareTranslated.Multiline = true;
            compareTranslated.ReadOnly = true;
            compareTranslated.ScrollBars = ScrollBars.Vertical;
            comparison.Panel1.Controls.Add(compareOriginal);
            comparison.Panel2.Controls.Add(compareTranslated);
            comparisonPage.Controls.Add(comparison);
            previewTabs.TabPages.Add(originalPage);
            previewTabs.TabPages.Add(translationPage);
            previewTabs.TabPages.Add(comparisonPage);
            previewTabs.SelectedIndexChanged += (sender, args) =>
            {
                UpdateSaveButton();
                if (previewTabs.SelectedIndex == 1) TranslateSelected();
            };
            preview.Controls.Add(previewTabs);
            preview.Controls.Add(imagePreview);
            preview.Controls.Add(savePreview);
            preview.Controls.Add(toolbar);

            var split = new SplitContainer { Dock = DockStyle.Fill, Width = 930, Orientation = Orientation.Vertical, SplitterWidth = 6, Panel1MinSize = 330, Panel2MinSize = 220 };
            split.Panel1.Controls.Add(list);
            split.Panel2.Controls.Add(preview);
            split.SplitterDistance = 620;

            var bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 44, Padding = new Padding(8, 5, 0, 0) };
            AddButton(bottom, "粘贴", (sender, args) => PasteSelected());
            AddButton(bottom, "置顶/取消", (sender, args) => TogglePin());
            AddButton(bottom, "收藏/取消", (sender, args) => ToggleFavorite());
            AddButton(bottom, "分组", (sender, args) => SetGroup());
            AddButton(bottom, "备注", (sender, args) => EditNote());
            AddButton(bottom, "新建文字", (sender, args) => AddTextEntry());
            AddButton(bottom, "删除", (sender, args) => DeleteSelected());
            AddButton(bottom, "设置", (sender, args) => OpenSettings());
            status.AutoSize = true;
            status.Padding = new Padding(12, 6, 0, 0);
            bottom.Controls.Add(status);

            Controls.Add(split);
            Controls.Add(bottom);
            Controls.Add(top);
        }

        private static void AddButton(Control parent, string label, EventHandler action)
        {
            var button = new Button { Text = label, AutoSize = true, Height = 29 };
            button.Click += action;
            parent.Controls.Add(button);
        }

        private void BuildTray()
        {
            var menu = new ContextMenuStrip();
            menu.Items.Add("打开历史", null, (sender, args) => ShowPanel(false));
            menu.Items.Add("暂停/继续记录", null, (sender, args) => { paused = !paused; UpdateStatus(); });
            menu.Items.Add("设置", null, (sender, args) => OpenSettings());
            menu.Items.Add("清空普通历史", null, (sender, args) => ClearHistory());
            menu.Items.Add("清空全部历史", null, (sender, args) => ClearAllHistory());
            menu.Items.Add("退出", null, (sender, args) => { exiting = true; Close(); });
            tray.Icon = SystemIcons.Application;
            tray.Text = "PasteTool - " + HotkeyLabel(settings.HotkeyModifiers, settings.HotkeyKey);
            tray.ContextMenuStrip = menu;
            tray.Visible = true;
            tray.DoubleClick += (sender, args) => ShowPanel(false);
        }

        private void ShowPanel(bool fromHotkey)
        {
            if (!Visible) targetWindow = fromHotkey ? NativeMethods.GetForegroundWindow() : IntPtr.Zero;
            Show();
            WindowState = FormWindowState.Normal;
            Activate();
            search.Focus();
            search.SelectAll();
            LogDiagnostic("panel shown: " + Visible);
        }

        private void OnFormClosing(object sender, FormClosingEventArgs e)
        {
            if (!exiting && e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); return; }
            tray.Visible = false;
            tray.Dispose();
            reopenTimer.Stop();
            reopenTimer.Dispose();
            translationClient.Dispose();
            if (previewFont != null) previewFont.Dispose();
            imagePreview.Image = null;
        }

        private void OnKeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape) { Hide(); e.SuppressKeyPress = true; }
        }

        private void CaptureClipboard()
        {
            try
            {
                var foreground = NativeMethods.GetClipboardOwner();
                if (foreground == IntPtr.Zero) foreground = NativeMethods.GetForegroundWindow();
                uint processId;
                NativeMethods.GetWindowThreadProcessId(foreground, out processId);
                var source = processId == 0 ? "未知" : Process.GetProcessById((int)processId).ProcessName;
                if (processId == (uint)Process.GetCurrentProcess().Id || IsExcluded(source)) return;

                ClipboardEntry entry = null;
                if (Clipboard.ContainsImage())
                {
                    using (var image = Clipboard.GetImage())
                    {
                        if (image == null) return;
                        using (var stream = new MemoryStream())
                        {
                            image.Save(stream, ImageFormat.Png);
                            if (stream.Length > 10 * 1024 * 1024) return;
                            var bytes = stream.ToArray();
                            var id = Hash(bytes);
                            var file = Path.Combine(dataDirectory, id + ".png");
                            if (!File.Exists(file)) File.WriteAllBytes(file, bytes);
                            entry = new ClipboardEntry { Id = id, Type = "图片", ImageFile = file, Text = image.Width + " × " + image.Height + " 图片" };
                        }
                    }
                }
                else if (Clipboard.ContainsText(TextDataFormat.UnicodeText))
                {
                    var value = Clipboard.GetText(TextDataFormat.UnicodeText);
                    if (string.IsNullOrWhiteSpace(value)) return;
                    if (value.Length > 1000000) return;
                    entry = new ClipboardEntry { Id = Hash(Encoding.UTF8.GetBytes(value)), Type = Uri.IsWellFormedUriString(value.Trim(), UriKind.Absolute) ? "链接" : "文本", Text = value };
                }
                if (entry == null) return;
                entry.Source = source;
                entry.CreatedUtc = DateTime.UtcNow;
                var existing = entries.FirstOrDefault(item => item.Id == entry.Id);
                if (existing != null)
                {
                    existing.CreatedUtc = entry.CreatedUtc;
                    existing.Source = source;
                }
                else entries.Add(entry);
                PruneHistory();
                SaveHistory();
                RefreshGroupFilter();
                RefreshList();
            }
            catch (ExternalException) { RetryCapture(); }
            catch (Exception exception) { LogError(exception); }
        }

        private void RetryCapture()
        {
            captureTimer.Interval = 350;
            captureTimer.Start();
        }

        private bool IsExcluded(string source)
        {
            return (settings.ExcludedApps ?? "").Split(',').Any(name => name.Trim().Equals(source, StringComparison.OrdinalIgnoreCase));
        }

        private static string Hash(byte[] bytes)
        {
            using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
        }

        private void RefreshList()
        {
            if (list == null || typeFilter.SelectedIndex < 0 || groupFilter.SelectedIndex < 0) return;
            var selected = list.SelectedItems.Count == 0 ? null : ((ClipboardEntry)list.SelectedItems[0].Tag).Id;
            list.BeginUpdate();
            list.Items.Clear();
            var query = search.Text.Trim();
            foreach (var entry in entries.OrderByDescending(item => item.Pinned).ThenByDescending(item => item.CreatedUtc))
            {
                if (typeFilter.SelectedIndex != 0 && entry.Type != typeFilter.Text) continue;
                if (showFavorites && !entry.Favorite) continue;
                if (groupFilter.SelectedIndex > 0 && !string.Equals(entry.Group, groupFilter.Text, StringComparison.OrdinalIgnoreCase)) continue;
                if (query.Length > 0 && (entry.Text ?? "").IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0 && (entry.Note ?? "").IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0 && (entry.Source ?? "").IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0) continue;
                var preview = (entry.Text ?? "").Replace('\r', ' ').Replace('\n', ' ');
                if (preview.Length > 120) preview = preview.Substring(0, 120) + "…";
                var row = new ListViewItem((entry.Pinned ? "↑" : "") + (entry.Favorite ? "★" : "") + entry.Type);
                row.SubItems.Add(preview);
                row.SubItems.Add(entry.Note ?? "");
                row.SubItems.Add(entry.Group ?? "");
                row.SubItems.Add(entry.Source ?? "");
                row.SubItems.Add(entry.CreatedUtc.ToLocalTime().ToString("MM-dd HH:mm"));
                row.Tag = entry;
                list.Items.Add(row);
                if (entry.Id == selected) row.Selected = true;
            }
            list.EndUpdate();
            UpdateStatus();
            RefreshPreview();
        }

        private void RefreshGroupFilter()
        {
            var previous = groupFilter.SelectedItem as string ?? "全部分组";
            groupFilter.BeginUpdate();
            groupFilter.Items.Clear();
            groupFilter.Items.Add("全部分组");
            foreach (var group in entries.Select(item => item.Group).Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(value => value)) groupFilter.Items.Add(group);
            groupFilter.SelectedIndex = groupFilter.Items.IndexOf(previous);
            if (groupFilter.SelectedIndex < 0) groupFilter.SelectedIndex = 0;
            groupFilter.EndUpdate();
        }

        private void UpdateStatus()
        {
            status.Text = (paused ? "已暂停 · " : "") + list.Items.Count + " 条结果";
        }

        private ClipboardEntry SelectedEntry()
        {
            return list.SelectedItems.Count == 0 ? null : (ClipboardEntry)list.SelectedItems[0].Tag;
        }

        private void RefreshPreview()
        {
            var entry = SelectedEntry();
            var changedEntry = previewEntryId != (entry == null ? null : entry.Id);
            previewEntryId = entry == null ? null : entry.Id;
            if (imagePreview.Image != null) { var old = imagePreview.Image; imagePreview.Image = null; old.Dispose(); }
            imagePreview.Visible = entry != null && entry.Type == "图片";
            previewTabs.Visible = !imagePreview.Visible;
            loadingPreview = true;
            textPreview.ReadOnly = entry == null;
            textPreview.Text = entry == null ? "选择一条记录查看内容" : PreviewText(entry);
            loadingPreview = false;
            UpdateTranslationViews(entry);
            if (changedEntry) previewTabs.SelectedIndex = 0;
            UpdateSaveButton();
            if (imagePreview.Visible && File.Exists(entry.ImageFile))
            {
                using (var image = Image.FromFile(entry.ImageFile)) imagePreview.Image = new Bitmap(image);
            }
        }

        private void UpdateSaveButton()
        {
            var entry = SelectedEntry();
            savePreview.Visible = entry != null && entry.Type != "图片" && previewTabs.SelectedIndex == 0;
            savePreview.Enabled = entry != null && previewDrafts.ContainsKey(entry.Id) && previewDrafts[entry.Id] != entry.Text;
        }

        private string PreviewText(ClipboardEntry entry)
        {
            return previewDrafts.ContainsKey(entry.Id) ? previewDrafts[entry.Id] : entry.Text;
        }

        private void ApplyPreviewFontSize()
        {
            var sizes = new[] { 10F, 13F, 16F };
            var level = Math.Max(0, Math.Min(2, previewFontLevel.SelectedIndex));
            var oldFont = previewFont;
            previewFont = new Font(Font.FontFamily, sizes[level]);
            textPreview.Font = previewFont;
            translatedPreview.Font = previewFont;
            compareOriginal.Font = previewFont;
            compareTranslated.Font = previewFont;
            if (oldFont != null) oldFont.Dispose();
        }

        private void UpdateTranslationViews(ClipboardEntry entry)
        {
            if (entry == null || entry.Type == "图片")
            {
                translatedPreview.Text = "选择一条文本记录后翻译";
                compareOriginal.Clear();
                compareTranslated.Clear();
                return;
            }
            var source = PreviewText(entry);
            TranslationResult result;
            var translated = translations.TryGetValue(entry.Id, out result) && result.SourceText == source
                ? result.TranslatedText : "尚无当前原文的译文，请右击条目选择“英译中”或按 T。";
            translatedPreview.Text = translated;
            compareOriginal.Text = source;
            compareTranslated.Text = translated;
        }

        private void SavePreview()
        {
            var entry = SelectedEntry();
            if (entry == null || entry.Type == "图片" || !previewDrafts.ContainsKey(entry.Id)) return;
            var edited = previewDrafts[entry.Id];
            if (string.IsNullOrWhiteSpace(edited))
            {
                MessageBox.Show(this, "内容不能为空。", "PasteTool", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (edited.Length > 1000000)
            {
                MessageBox.Show(this, "内容不能超过 100 万字符。", "PasteTool", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            previewDrafts.Remove(entry.Id);
            translations.Remove(entry.Id);
            entry.Text = edited;
            entry.Type = Uri.IsWellFormedUriString(edited.Trim(), UriKind.Absolute) ? "链接" : "文本";
            entry.Id = Hash(Encoding.UTF8.GetBytes(edited));
            var duplicate = entries.FirstOrDefault(item => item != entry && item.Id == entry.Id);
            if (duplicate != null)
            {
                entry.Favorite |= duplicate.Favorite;
                entry.Pinned |= duplicate.Pinned;
                if (string.IsNullOrWhiteSpace(entry.Group)) entry.Group = duplicate.Group;
                if (string.IsNullOrWhiteSpace(entry.Note)) entry.Note = duplicate.Note;
                entries.Remove(duplicate);
            }
            SaveHistory();
            RefreshGroupFilter();
            RefreshList();
        }

        private async void TranslateSelected()
        {
            var entry = SelectedEntry();
            if (translating || entry == null || entry.Type == "图片") return;
            var source = PreviewText(entry);
            if (string.IsNullOrWhiteSpace(source)) return;
            if (source.Length > 5000)
            {
                MessageBox.Show(this, "单次翻译最多支持 5000 个字符。", "PasteTool", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            TranslationResult cached;
            if (translations.TryGetValue(entry.Id, out cached) && cached.SourceText == source)
            {
                previewTabs.SelectedIndex = 1;
                return;
            }
            translating = true;
            status.Text = "翻译中…";
            translatedPreview.Text = "翻译中…";
            compareTranslated.Text = "翻译中…";
            try
            {
                var translated = await TranslateTextAsync(source);
                translations[entry.Id] = new TranslationResult { SourceText = source, TranslatedText = translated };
                if (SelectedEntry() == entry && PreviewText(entry) == source)
                {
                    UpdateTranslationViews(entry);
                    previewTabs.SelectedIndex = 1;
                    status.Text = "翻译完成";
                }
                else UpdateStatus();
            }
            catch (Exception exception)
            {
                LogError(exception);
                status.Text = "翻译失败";
                if (SelectedEntry() == entry) UpdateTranslationViews(entry);
                MessageBox.Show(this, "翻译失败，请检查网络连接或稍后重试。", "PasteTool", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            finally { translating = false; }
        }

        private async Task<string> TranslateTextAsync(string source)
        {
            var translated = new StringBuilder();
            foreach (var chunk in SplitTranslationChunks(source))
            {
                var url = "https://api.mymemory.translated.net/get?q=" + Uri.EscapeDataString(chunk) + "&langpair=en%7Czh-CN";
                var json = await translationClient.GetStringAsync(url);
                var response = serializer.DeserializeObject(json) as Dictionary<string, object>;
                if (response == null || !response.ContainsKey("responseStatus") || Convert.ToInt32(response["responseStatus"]) != 200)
                    throw new InvalidOperationException("Translation service rejected the request.");
                var data = response["responseData"] as Dictionary<string, object>;
                if (data == null || !data.ContainsKey("translatedText"))
                    throw new InvalidOperationException("Translation service returned no text.");
                if (translated.Length > 0) translated.Append(' ');
                translated.Append(WebUtility.HtmlDecode(Convert.ToString(data["translatedText"])));
            }
            return translated.ToString();
        }

        private static IEnumerable<string> SplitTranslationChunks(string source)
        {
            var offset = 0;
            while (offset < source.Length)
            {
                var length = Math.Min(450, source.Length - offset);
                while (Encoding.UTF8.GetByteCount(source.Substring(offset, length)) > 450) length--;
                if (offset + length < source.Length)
                {
                    var boundary = source.LastIndexOfAny(new[] { ' ', '\r', '\n', '\t' }, offset + length - 1, length);
                    if (boundary > offset + length / 2) length = boundary - offset + 1;
                }
                yield return source.Substring(offset, length);
                offset += length;
            }
        }

        private void PasteSelected()
        {
            var entry = SelectedEntry();
            if (entry != null) PasteEntry(entry);
        }

        private void CopySelected()
        {
            var entry = SelectedEntry();
            if (entry == null) return;
            try
            {
                CopyEntryToClipboard(entry);
                status.Text = "已复制到剪贴板";
            }
            catch (Exception exception) { LogError(exception); MessageBox.Show(this, "复制失败：" + exception.Message, "PasteTool"); }
        }

        private void PasteEntry(ClipboardEntry entry)
        {
            try
            {
                CopyEntryToClipboard(entry);
                Hide();
                if (targetWindow != IntPtr.Zero && targetWindow != Handle)
                {
                    NativeMethods.SetForegroundWindow(targetWindow);
                    var timer = new Timer { Interval = 150 };
                    timer.Tick += (sender, args) => { timer.Stop(); timer.Dispose(); SendKeys.SendWait("^v"); };
                    timer.Start();
                }
            }
            catch (Exception exception) { LogError(exception); MessageBox.Show("粘贴失败：" + exception.Message, "PasteTool"); }
        }

        private void CopyEntryToClipboard(ClipboardEntry entry)
        {
            if (entry.Type == "图片")
            {
                using (var image = Image.FromFile(entry.ImageFile))
                using (var copy = new Bitmap(image)) Clipboard.SetImage(copy);
            }
            else Clipboard.SetText(entry.Text, TextDataFormat.UnicodeText);
            ownClipboardSequence = NativeMethods.GetClipboardSequenceNumber();
        }

        private void TogglePin()
        {
            var entry = SelectedEntry();
            if (entry == null) return;
            entry.Pinned = !entry.Pinned;
            SaveHistory();
            RefreshList();
        }

        private void ToggleFavorite()
        {
            var entry = SelectedEntry();
            if (entry == null) return;
            entry.Favorite = !entry.Favorite;
            SaveHistory();
            RefreshList();
        }

        private void EditNote()
        {
            var entry = SelectedEntry();
            if (entry == null || entry.Type == "图片") return;
            using (var dialog = new Form { Text = "编辑备注", Width = 440, Height = 230, StartPosition = FormStartPosition.CenterParent, Font = Font })
            {
                dialog.Controls.Add(new Label { Left = 16, Top = 14, Width = 390, Text = "备注仅用于查找和说明，不会随内容粘贴" });
                var note = new TextBox { Left = 16, Top = 42, Width = 390, Height = 105, Multiline = true, ScrollBars = ScrollBars.Vertical, MaxLength = 1000, Text = entry.Note ?? "" };
                var save = new Button { Text = "保存", Left = 316, Top = 155, Width = 90, DialogResult = DialogResult.OK };
                dialog.Controls.Add(note);
                dialog.Controls.Add(save);
                dialog.AcceptButton = save;
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                entry.Note = note.Text.Trim();
                SaveHistory();
                RefreshList();
            }
        }

        private void SetGroup()
        {
            var entry = SelectedEntry();
            if (entry == null) return;
            using (var dialog = new Form { Text = "设置分组", Width = 360, Height = 180, StartPosition = FormStartPosition.CenterParent, FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false, Font = Font })
            {
                dialog.Controls.Add(new Label { Left = 16, Top = 16, Width = 310, Text = "选择现有分组或输入新名称；留空表示移出分组" });
                var group = new ComboBox { Left = 16, Top = 45, Width = 310, Text = entry.Group ?? "", MaxLength = 40 };
                group.Items.AddRange(entries.Select(item => item.Group).Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(value => value).Cast<object>().ToArray());
                var save = new Button { Text = "保存", Left = 236, Top = 85, Width = 90, DialogResult = DialogResult.OK };
                dialog.Controls.Add(group);
                dialog.Controls.Add(save);
                dialog.AcceptButton = save;
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                var name = group.Text.Trim();
                if (name == "全部分组")
                {
                    MessageBox.Show(this, "该名称为内置筛选，请使用其他分组名。", "PasteTool");
                    return;
                }
                entry.Group = name;
                SaveHistory();
                RefreshGroupFilter();
                RefreshList();
            }
        }

        private void AddTextEntry()
        {
            using (var dialog = new Form { Text = "新建常用文字", Width = 480, Height = 405, StartPosition = FormStartPosition.CenterParent, Font = Font })
            {
                var content = new TextBox { Left = 12, Top = 12, Width = 440, Height = 210, Multiline = true, ScrollBars = ScrollBars.Vertical, MaxLength = 1000000 };
                var group = new ComboBox { Left = 70, Top = 237, Width = 240, MaxLength = 40 };
                group.Items.AddRange(entries.Select(item => item.Group).Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(value => value).Cast<object>().ToArray());
                var note = new TextBox { Left = 70, Top = 272, Width = 380, Height = 55, Multiline = true, MaxLength = 1000 };
                var save = new Button { Text = "收藏并保存", Left = 330, Top = 335, Width = 120, DialogResult = DialogResult.OK };
                dialog.Controls.Add(content);
                dialog.Controls.Add(new Label { Left = 12, Top = 240, Width = 52, Text = "分组" });
                dialog.Controls.Add(group);
                dialog.Controls.Add(new Label { Left = 12, Top = 275, Width = 52, Text = "备注" });
                dialog.Controls.Add(note);
                dialog.Controls.Add(save);
                dialog.AcceptButton = save;
                if (dialog.ShowDialog(this) != DialogResult.OK || string.IsNullOrWhiteSpace(content.Text)) return;
                var groupName = group.Text.Trim();
                if (groupName == "全部分组")
                {
                    MessageBox.Show(this, "该名称为内置筛选，请使用其他分组名。", "PasteTool");
                    return;
                }
                var contentText = content.Text;
                var id = Hash(Encoding.UTF8.GetBytes(contentText));
                var entry = entries.FirstOrDefault(item => item.Id == id);
                if (entry == null)
                {
                    entry = new ClipboardEntry { Id = id, Type = Uri.IsWellFormedUriString(contentText.Trim(), UriKind.Absolute) ? "链接" : "文本", Text = contentText, Source = "手动创建", CreatedUtc = DateTime.UtcNow };
                    entries.Add(entry);
                }
                entry.Favorite = true;
                if (groupName.Length > 0) entry.Group = groupName;
                if (note.Text.Trim().Length > 0) entry.Note = note.Text.Trim();
                SaveHistory();
                RefreshGroupFilter();
                groupFilter.SelectedItem = groupName.Length > 0 ? groupName : "全部分组";
                showFavorites = true;
                favoritesFilter.Text = "★ 收藏";
                favoritesFilter.BackColor = Color.LightGoldenrodYellow;
                RefreshList();
            }
        }

        private void DeleteSelected()
        {
            var entry = SelectedEntry();
            if (entry == null) return;
            entries.Remove(entry);
            previewDrafts.Remove(entry.Id);
            DeleteImageIfUnused(entry);
            SaveHistory();
            RefreshGroupFilter();
            RefreshList();
        }

        private void ClearHistory()
        {
            if (MessageBox.Show("删除所有未置顶、未收藏的历史记录？", "PasteTool", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            foreach (var entry in entries.Where(item => !item.Pinned && !item.Favorite).ToList()) { entries.Remove(entry); DeleteImageIfUnused(entry); }
            SaveHistory();
            RefreshGroupFilter();
            RefreshList();
        }

        private void ClearAllHistory()
        {
            if (MessageBox.Show("手动删除全部历史记录，包括收藏和置顶内容？此操作无法撤销。", "PasteTool", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            foreach (var entry in entries.ToList()) { entries.Remove(entry); DeleteImageIfUnused(entry); }
            SaveHistory();
            RefreshGroupFilter();
            RefreshList();
        }

        private void PruneHistory()
        {
            var expired = entries.Where(item => !item.Pinned && !item.Favorite && item.CreatedUtc < DateTime.UtcNow.AddDays(-settings.RetentionDays)).ToList();
            var excess = entries.Where(item => !item.Pinned && !item.Favorite).OrderByDescending(item => item.CreatedUtc).Skip(settings.MaxItems).ToList();
            foreach (var entry in expired.Concat(excess).Distinct()) { entries.Remove(entry); DeleteImageIfUnused(entry); }
        }

        private void DeleteImageIfUnused(ClipboardEntry entry)
        {
            if (!string.IsNullOrEmpty(entry.ImageFile) && !entries.Any(item => item.ImageFile == entry.ImageFile) && File.Exists(entry.ImageFile)) File.Delete(entry.ImageFile);
        }

        private void LoadData()
        {
            try
            {
                var settingsFile = Path.Combine(dataDirectory, "settings.json");
                if (File.Exists(settingsFile)) settings = serializer.Deserialize<AppSettings>(File.ReadAllText(settingsFile, Encoding.UTF8)) ?? new AppSettings();
                var historyFile = Path.Combine(dataDirectory, "history.json");
                if (File.Exists(historyFile)) entries.AddRange(serializer.Deserialize<List<ClipboardEntry>>(File.ReadAllText(historyFile, Encoding.UTF8)) ?? new List<ClipboardEntry>());
                settings.RetentionDays = Math.Max(1, settings.RetentionDays);
                settings.MaxItems = Math.Max(1, settings.MaxItems);
                if (settings.HotkeyKey == 0) { settings.HotkeyModifiers = 0x0002; settings.HotkeyKey = (int)Keys.Space; }
                entries.RemoveAll(item => item == null || item.Id == null || (item.Type == "图片" && !File.Exists(item.ImageFile)));
                PruneHistory();
            }
            catch (Exception exception) { LogError(exception); MessageBox.Show("历史记录读取失败，详细信息已写入本地错误日志。", "PasteTool"); }
        }

        private void SaveHistory()
        {
            try { WriteAtomic(Path.Combine(dataDirectory, "history.json"), serializer.Serialize(entries)); }
            catch (Exception exception) { LogError(exception); }
        }

        private void SaveSettings()
        {
            try { WriteAtomic(Path.Combine(dataDirectory, "settings.json"), serializer.Serialize(settings)); }
            catch (Exception exception) { LogError(exception); }
        }

        private static void WriteAtomic(string path, string content)
        {
            var temporary = path + ".tmp";
            File.WriteAllText(temporary, content, Encoding.UTF8);
            if (File.Exists(path)) File.Replace(temporary, path, null);
            else File.Move(temporary, path);
        }

        private void LogError(Exception exception)
        {
            try { File.AppendAllText(Path.Combine(dataDirectory, "errors.log"), DateTime.Now + " " + exception + Environment.NewLine, Encoding.UTF8); }
            catch { }
        }

        private void LogDiagnostic(string message)
        {
            try { File.AppendAllText(Path.Combine(dataDirectory, "events.log"), DateTime.Now + " " + message + Environment.NewLine, Encoding.UTF8); }
            catch { }
        }

        private void OpenSettings()
        {
            using (var dialog = new Form { Text = "设置", Width = 430, Height = 305, StartPosition = FormStartPosition.CenterParent, FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false, Font = Font })
            {
                var days = new NumericUpDown { Left = 145, Top = 20, Width = 100, Minimum = 1, Maximum = 3650, Value = Math.Min(3650, settings.RetentionDays) };
                var count = new NumericUpDown { Left = 145, Top = 60, Width = 100, Minimum = 1, Maximum = 10000, Value = Math.Min(10000, settings.MaxItems) };
                var excluded = new TextBox { Left = 145, Top = 100, Width = 245, Text = settings.ExcludedApps ?? "" };
                dialog.Controls.Add(new Label { Left = 20, Top = 23, Width = 120, Text = "保留天数" });
                dialog.Controls.Add(new Label { Left = 20, Top = 63, Width = 120, Text = "最多普通记录" });
                dialog.Controls.Add(new Label { Left = 20, Top = 103, Width = 120, Text = "排除应用进程名" });
                dialog.Controls.Add(new Label { Left = 145, Top = 130, Width = 245, Text = "多个名称用英文逗号分隔，不含 .exe" });
                var hotkeyModifiers = settings.HotkeyModifiers;
                var hotkeyKey = settings.HotkeyKey;
                var hotkey = new TextBox { Left = 145, Top = 160, Width = 245, ReadOnly = true, Text = HotkeyLabel(hotkeyModifiers, hotkeyKey) };
                hotkey.KeyDown += (sender, args) =>
                {
                    if (args.KeyCode != Keys.ControlKey && args.KeyCode != Keys.ShiftKey && args.KeyCode != Keys.Menu && args.KeyCode != Keys.LWin && args.KeyCode != Keys.RWin && (args.Control || args.Alt || args.Shift))
                    {
                        hotkeyModifiers = (uint)((args.Control ? 0x0002 : 0) | (args.Alt ? 0x0001 : 0) | (args.Shift ? 0x0004 : 0));
                        hotkeyKey = (int)args.KeyCode;
                        hotkey.Text = HotkeyLabel(hotkeyModifiers, hotkeyKey);
                    }
                    args.SuppressKeyPress = true;
                };
                dialog.Controls.Add(new Label { Left = 20, Top = 163, Width = 120, Text = "打开面板快捷键" });
                dialog.Controls.Add(hotkey);
                dialog.Controls.Add(new Label { Left = 145, Top = 190, Width = 245, Text = "点击输入框后按新的组合键" });
                var save = new Button { Text = "保存", Left = 300, Top = 220, Width = 90 };
                save.Click += (sender, args) =>
                {
                    if (!ApplyHotkey(hotkeyModifiers, hotkeyKey))
                    {
                        MessageBox.Show(dialog, "快捷键无法注册，可能已被其他程序占用。原快捷键保持不变。", "PasteTool", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        return;
                    }
                    dialog.DialogResult = DialogResult.OK;
                };
                dialog.Controls.Add(days);
                dialog.Controls.Add(count);
                dialog.Controls.Add(excluded);
                dialog.Controls.Add(save);
                dialog.AcceptButton = save;
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                settings.RetentionDays = (int)days.Value;
                settings.MaxItems = (int)count.Value;
                settings.ExcludedApps = excluded.Text;
                settings.HotkeyModifiers = hotkeyModifiers;
                settings.HotkeyKey = hotkeyKey;
                SaveSettings();
                PruneHistory();
                SaveHistory();
                RefreshList();
            }
        }

        private bool ApplyHotkey(uint modifiers, int key)
        {
            if (hotkeyRegistered && modifiers == settings.HotkeyModifiers && key == settings.HotkeyKey) return true;
            if (hotkeyRegistered) NativeMethods.UnregisterHotKey(Handle, 1);
            if (!NativeMethods.RegisterHotKey(Handle, 1, modifiers, (uint)key))
            {
                hotkeyRegistered = NativeMethods.RegisterHotKey(Handle, 1, settings.HotkeyModifiers, (uint)settings.HotkeyKey);
                return false;
            }
            hotkeyRegistered = true;
            tray.Text = "PasteTool - " + HotkeyLabel(modifiers, key);
            return true;
        }

        private static string HotkeyLabel(uint modifiers, int key)
        {
            return ((modifiers & 0x0002) != 0 ? "Ctrl+" : "") +
                   ((modifiers & 0x0001) != 0 ? "Alt+" : "") +
                   ((modifiers & 0x0004) != 0 ? "Shift+" : "") +
                   ((Keys)key == Keys.Space ? "Space" : ((Keys)key).ToString());
        }
    }

    internal static class Program
    {
        [STAThread]
        private static void Main()
        {
            bool created;
            using (var reopenSignal = new System.Threading.EventWaitHandle(false, System.Threading.EventResetMode.AutoReset, "Local\\PasteToolReopen"))
            using (var instance = new System.Threading.Mutex(true, "Local\\PasteToolSingleInstance", out created))
            {
                if (!created)
                {
                    try
                    {
                        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PasteTool");
                        Directory.CreateDirectory(directory);
                        File.AppendAllText(Path.Combine(directory, "events.log"), DateTime.Now + " second instance requested reopen" + Environment.NewLine);
                    }
                    catch { }
                    reopenSignal.Set();
                    return;
                }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new MainForm(reopenSignal));
            }
        }
    }
}
