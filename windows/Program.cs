using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using Microsoft.Web.WebView2.WinForms;

internal static class Program
{
    [STAThread]
    private static int Main(string[] arguments)
    {
        Application.ThreadException += (sender, args) =>
        {
            ErrorLog.Write("Windows-App", "Unerwarteter Fehler auf der Oberfläche.", args.Exception);
            MessageBox.Show("Ein unerwarteter Fehler ist aufgetreten. Details stehen im Fehlerlog.", "TikTok-Bot");
        };
        AppDomain.CurrentDomain.UnhandledException += (sender, args) =>
            ErrorLog.Write("Windows-App", "Die App ist unerwartet abgebrochen.", args.ExceptionObject as Exception);
        System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (sender, args) =>
            ErrorLog.Write("Windows-App", "Eine Hintergrundaufgabe ist fehlgeschlagen.", args.Exception.GetBaseException());
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        using (var window = new BotWindow(arguments.Length == 1 && arguments[0] == "--smoke-test"))
        {
            Application.Run(window);
            return window.ExitCode;
        }
    }
}

internal sealed class BotWindow : Form
{
    private readonly WebView2 browser = new WebView2();
    private readonly LiveGiftFeed gifts;
    private readonly LiveComments comments = new LiveComments { Dock = DockStyle.Fill };
    private readonly TextBox room = new TextBox { Width = 275, AccessibleName = "@Name oder LIVE-Link" };
    private readonly Button open = new Button { Text = "LIVE öffnen", AutoSize = true, Enabled = false };
    private readonly Button login = new Button { Text = "Anmeldung wird geprüft …", AutoSize = true, Enabled = false };
    private readonly Label account = new Label { Dock = DockStyle.Bottom, Height = 26, Text = "Bot-Konto: noch nicht erkannt" };
    private readonly Timer accountTimer = new Timer { Interval = 4000 };
    private bool checkingAccount;
    private readonly Timer liveTimer = new Timer { Interval = 20000 };
    private readonly CheckBox monitor = new CheckBox { Text = "LIVE automatisch prüfen", AutoSize = true };
    private readonly CheckBox muteLive = new CheckBox { Text = "TikTok-LIVE-Ton stumm", AutoSize = true, Checked = true };
    private string watchedRoom;
    private string botHandle;
    private string configuredHandle;
    private bool missingAccountLogged;
    private readonly Label status = new Label { Dock = DockStyle.Bottom, Height = 32, Text = "TikTok-Ansicht wird gestartet …" };
    private readonly Label settingsFeedback = new Label { Dock = DockStyle.Bottom, Height = 25, Visible = false };
    private AppTheme theme = AppTheme.Designs[0];
    private bool? saveSucceeded;
    private readonly bool smokeTest;
    private readonly Label accountState = new Label { AutoSize = true, Text = "Bot-Konto: Anmeldung wird geprüft" };
    private readonly string data;
    internal int ExitCode { get; private set; }

    internal BotWindow(bool smokeTest)
    {
        this.smokeTest = smokeTest;
        ExitCode = smokeTest ? 1 : 0;
        data = smokeTest ? Path.Combine(Path.GetTempPath(), "TikTokBot-Smoke-" + Guid.NewGuid()) :
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TikTok-Bot", "WindowsPrototype");
        ErrorLog.Configure(data);
        comments.LoadVoicePreferences(data);
        gifts = new LiveGiftFeed(this, comments.AnnounceGift);
        browser.CreationProperties = new CoreWebView2CreationProperties
        {
            UserDataFolder = Path.Combine(data, "BotProfile"),
            AdditionalBrowserArguments = "--disable-background-timer-throttling --disable-renderer-backgrounding --disable-backgrounding-occluded-windows"
        };
        Text = "TikTok-Bot";
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(1180, 820);
        MinimumSize = new Size(1000, 430);
        var toolbar = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(8) };
        toolbar.Controls.Add(new Label { Text = "Festes LIVE-Konto", AutoSize = true, Margin = new Padding(3, 7, 3, 0) });
        room.ReadOnly = true;
        var editTarget = new Button { Text = "Streamer ändern", AutoSize = true };
        editTarget.Click += delegate
        {
            if (room.ReadOnly)
            {
                room.ReadOnly = false;
                editTarget.Text = "Streamer speichern";
                room.Focus();
                room.SelectAll();
                return;
            }
            var target = LiveAddress(room.Text);
            if (target == null)
            {
                status.Text = "Gib einen @Namen oder einen vollständigen TikTok-LIVE-Link ein.";
                return;
            }
            if (!SaveMonitor(target)) return;
            room.ReadOnly = true;
            editTarget.Text = "Streamer ändern";
            room.Text = target;
            if (!monitor.Checked)
            {
                monitor.Checked = true;
                return;
            }
            if (browser.CoreWebView2 != null) browser.CoreWebView2.Navigate(target);
        };
        var commands = new MusicCommands(data, ShowSettingsFeedback) { Dock = DockStyle.Fill };
        var music = new MusicQueue(() => comments.ChatAvailable, data, ShowSettingsFeedback, commands) { Dock = DockStyle.Fill };
        var learning = new ChatLearning(data, ShowSettingsFeedback) { Dock = DockStyle.Fill };
        var replies = new ChatReplies(() => music.RequestsEnabled, data, ShowSettingsFeedback, commands, learning) { Dock = DockStyle.Fill };
        var spam = new SpamProtection(data, ShowSettingsFeedback) { Dock = DockStyle.Fill };
        BindSetting("mute-live", muteLive);
        music.BindSettings(BindSetting);
        replies.BindSettings(BindSetting);
        replies.SendLiveReply = SendLiveReply;
        music.SendChoice = message => replies.AutoSendEnabled ? SendLiveReply(message, null, true) : System.Threading.Tasks.Task.FromResult<string>(null);
        comments.VoiceSettingsSaved += ShowSettingsFeedback;
        var profile = new Button { Text = "Profil öffnen", AutoSize = true, Enabled = false };
        profile.Click += delegate
        {
            var target = watchedRoom;
            if (target == null)
            {
                status.Text = "Gib einen @Namen oder einen vollständigen TikTok-LIVE-Link ein.";
                return;
            }
            browser.CoreWebView2.Navigate(target.Substring(0, target.Length - "/live".Length));
        };
        open.EnabledChanged += delegate { profile.Enabled = open.Enabled; };
        toolbar.Controls.AddRange(new Control[] { room, editTarget, open, profile, login });

        var notices = new ContextMenuStrip();
        var bell = new Button { Name = "HeaderNotifications", Text = "🔔", Size = new Size(74, 37), Margin = Padding.Empty, AccessibleName = "Benachrichtigungen" };
        var messages = new System.Collections.Generic.List<Tuple<string>>();
        var unread = 0;
        Action refreshBell = delegate
        {
            bell.Text = unread == 0 ? "🔔" : "🔔 " + unread;
            bell.AccessibleName = "Benachrichtigungen, " + unread + " ungelesen";
            bell.BackColor = SystemInformation.HighContrast ? SystemColors.Control :
                unread > 0 ? theme.Selection : theme.Surface;
            if (!SystemInformation.HighContrast) bell.ForeColor = unread > 0 ? theme.Accent : theme.Ink;
        };
        Action<string> notify = message =>
        {
            if (messages.Count == 100) messages.RemoveAt(0);
            messages.Add(Tuple.Create(message));
            unread = Math.Min(messages.Count, unread + 1);
            refreshBell();
        };
        spam.SpamDetected += notify;
        bell.Click += delegate
        {
            while (notices.Items.Count > 0) notices.Items[0].Dispose();
            unread = 0;
            refreshBell();
            if (messages.Count == 0) notices.Items.Add("Keine Benachrichtigungen").Enabled = false;
            else
            {
                notices.Items.Add("Alle löschen", null, (sender, args) =>
                {
                    messages.Clear();
                    unread = 0;
                    refreshBell();
                });
                notices.Items.Add(new ToolStripSeparator());
                foreach (var message in messages)
                {
                    var entry = new ToolStripMenuItem(message.Item1.Replace("&", "&&"));
                    entry.DropDownItems.Add("Benachrichtigung löschen", null, (sender, args) =>
                    {
                        var index = messages.FindIndex(item => ReferenceEquals(item, message));
                        if (index < 0) return;
                        if (index >= messages.Count - unread) unread--;
                        messages.RemoveAt(index);
                        refreshBell();
                    });
                    notices.Items.Insert(2, entry);
                }
            }
            notices.Show(bell, new Point(0, bell.Height));
        };
        var header = new Panel { Dock = DockStyle.Top, Height = 98, Padding = new Padding(14, 5, 14, 4) };
        var titleBar = new Panel { Dock = DockStyle.Top, Height = 43 };
        var brand = new Label { Dock = DockStyle.Fill, Text = "TikTok-Bot", Font = AppTheme.HeadingFont };
        var restart = new Button { Name = "HeaderRestart", Size = new Size(108, 37), Margin = new Padding(0, 0, 10, 0), Text = "Neustart", AccessibleName = "TikTok-Bot neu starten" };
        restart.Click += delegate
        {
            try { Application.Restart(); }
            catch (Exception error)
            {
                ErrorLog.Write("Windows-App", "Neustart konnte nicht ausgelöst werden.", error);
                status.Text = "Neustart fehlgeschlagen. Details stehen im Fehlerlog.";
            }
        };
        var headerActions = new FlowLayoutPanel { Dock = DockStyle.Right, Width = 192, WrapContents = false, Margin = Padding.Empty };
        headerActions.Controls.AddRange(new Control[] { restart, bell });
        titleBar.Controls.AddRange(new Control[] { brand, headerActions });
        toolbar.Dock = DockStyle.Fill;
        header.Controls.AddRange(new Control[] { toolbar, titleBar });
        toolbar.Padding = new Padding(0, 3, 0, 0);
        music.WishAdded += title => notify("Musikwunsch: " + title);
        var tabs = new AppTabs();
        var liveTab = new TabPage("TikTok-Webansicht");
        var webSlot = new Panel { Dock = DockStyle.Fill };
        liveTab.Controls.Add(webSlot);
        var chatTab = new TabPage("Kommentare und Stimme");
        chatTab.Controls.Add(comments);
        var musicTab = new TabPage("Musik");
        comments.IsOwnComment = IsOwnComment;
        comments.ViewerComment += async (handle, name, message) =>
        {
            var candidate = spam.Evaluate(handle, name, message, DateTime.UtcNow);
            if (candidate != null)
            {
                if (spam.AutoMuteEnabled)
                {
                    var result = await MuteLiveViewer(candidate);
                    spam.RecordMuteResult(candidate, result);
                    notify("Spam-Schutz @" + candidate.Handle + ": " + result);
                }
                return true;
            }
            if (!await music.ConsiderRequest(handle, name, message)) replies.ConsiderLiveComment(message, music.RequestsEnabled, handle);
            return false;
        };
        gifts.ChatReceived += async (handle, name, message) =>
        {
            try { await comments.ProcessAutomationComment(handle, name, message); }
            catch (Exception error) { ErrorLog.Write("Chatantworten", "TikTok-Chatereignis konnte nicht verarbeitet werden.", error); }
        };
        browser.NavigationStarting += delegate { music.ResetChoices(); replies.ResetLiveContext(); };
        musicTab.Controls.Add(music);
        var updatesTab = new TabPage("Updates");
        var updater = new Updates { Dock = DockStyle.Fill };
        updater.UpdateAvailable += version => notify("Update " + version + " verfügbar.");
        updatesTab.Controls.Add(updater);
        var errorTab = new TabPage("Fehlerlog");
        errorTab.Controls.Add(new ErrorLogView { Dock = DockStyle.Fill });
        var statsTab = new TabPage("LIVE-Auswertung");
        var stats = new LiveStats(data) { Dock = DockStyle.Fill };
        statsTab.Controls.Add(stats);
        comments.ViewerActivity += stats.Record;
        comments.AudienceChanged += stats.SetAudience;
        comments.ConnectionChanged += connected => stats.ChatConnection(watchedRoom, connected);
        gifts.AudienceChanged += stats.SetEventAudience;
        gifts.RoomConnected += (id, started) => { comments.SetLiveEnded(false); stats.EventConnection(watchedRoom, id, started); };
        gifts.RoomDisconnected += stats.EventDisconnected;
        gifts.StreamEnded += () => { comments.SetLiveEnded(true); stats.StreamEnded(); };
        gifts.RoomOffline += () => comments.SetLiveEnded(true);
        gifts.GiftReceived += stats.RecordGift;
        FormClosing += delegate
        {
            // Flush the current UI state too. Most controls save immediately, but
            // this protects preferences when the app is closed during a busy session.
            SavePreference(Path.Combine(data, "mute-live.txt"), muteLive.Checked.ToString());
            SavePreference(Path.Combine(data, "live-monitor.txt"), monitor.Checked.ToString());
            if (watchedRoom != null) SavePreference(Path.Combine(data, "watched-live.txt"), watchedRoom);
            replies.PersistSettings();
            music.PersistSettings();
        };
        FormClosed += delegate { stats.End(); };
        browser.NavigationStarting += (sender, args) =>
        {
            if (IsAllowedRoom(args.Uri, watchedRoom)) stats.SetRoom(watchedRoom);
            stats.SetAudience(null);
        };
        var repliesTab = new TabPage("Chatantworten");
        repliesTab.Controls.Add(replies);
        var settingsTab = new TabPage("Einstellungen");
        var menu = new ListBox { Dock = DockStyle.Left, Width = 200, IntegralHeight = false, ItemHeight = 36, DrawMode = DrawMode.OwnerDrawFixed, AccessibleName = "Einstellungsbereiche" };
        menu.DrawItem += (sender, args) =>
        {
            if (args.Index < 0) return;
            var selected = (args.State & DrawItemState.Selected) != 0;
            var contrast = SystemInformation.HighContrast;
            using (var brush = new SolidBrush(contrast ? (selected ? SystemColors.Highlight : SystemColors.Window) :
                (selected ? theme.Selection : theme.Surface))) args.Graphics.FillRectangle(brush, args.Bounds);
            var bounds = new Rectangle(args.Bounds.X + 12, args.Bounds.Y, args.Bounds.Width - 24, args.Bounds.Height);
            var ink = contrast ? (selected ? SystemColors.HighlightText : SystemColors.WindowText) : (selected ? theme.Accent : theme.Ink);
            TextRenderer.DrawText(args.Graphics, menu.Items[args.Index].ToString(), menu.Font, bounds, ink,
                TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            args.DrawFocusRectangle();
        };
        var settingsContent = new Panel { Dock = DockStyle.Fill, Padding = new Padding(14) };
        settingsTab.Padding = new Padding(12);
        settingsTab.Controls.AddRange(new Control[] { settingsContent, menu });
        var settingsPanels = new System.Collections.Generic.Dictionary<string, Panel>(StringComparer.Ordinal);
        Action<TabPage> openSetting = page =>
        {
            tabs.SelectedTab = settingsTab;
            menu.SelectedItem = page.Text;
        };
        tabs.AddPages(chatTab, repliesTab, musicTab, statsTab, settingsTab);
        tabs.SelectedTab = chatTab;
        Controls.AddRange(new Control[] { tabs, settingsFeedback, status, account, header });
        var liveOptions = new Panel { Dock = DockStyle.Top, Height = 40, Padding = new Padding(8, 0, 8, 0) };
        var liveOptionsLeft = new FlowLayoutPanel { Dock = DockStyle.Left, AutoSize = true, WrapContents = false, Padding = Padding.Empty };
        var liveStatus = new Label { AutoSize = true, Margin = new Padding(3, 6, 12, 0) };
        var spamStatus = new Label { AutoSize = true, Dock = DockStyle.Right, TextAlign = ContentAlignment.MiddleRight, Margin = new Padding(8, 6, 3, 0) };
        Action<bool> updateLiveStatus = connected =>
        {
            liveStatus.ForeColor = SystemInformation.HighContrast ? SystemColors.ControlText :
                connected ? (theme.Name == "Klar" ? Color.DarkGreen : Color.PaleGreen) :
                (theme.Name == "Klar" ? Color.Firebrick : Color.LightSalmon);
            liveStatus.Text = connected ? "● LIVE verbunden" : "● Nicht live";
        };
        updateLiveStatus(false);
        comments.ConnectionChanged += updateLiveStatus;
        Action updateSpamStatus = delegate
        {
            var connected = comments.ChatAvailable;
            spamStatus.Text = spam.AutoMuteEnabled ? "● Spam-Auto-Stumm an" : "● Beobachtungsmodus an";
            if (!connected) spamStatus.Text += " · wartet auf Chat";
            spamStatus.ForeColor = SystemInformation.HighContrast ? SystemColors.ControlText :
                (theme.Name == "Klar" ? Color.DarkGreen : Color.PaleGreen);
        };
        spam.ModeChanged += updateSpamStatus;
        comments.ConnectionChanged += delegate { updateSpamStatus(); };
        updateSpamStatus();
        var nickname = new Button { Text = "Bot-Profil / Spitzname ändern", AutoSize = true };
        nickname.Click += delegate
        {
            var core = browser.CoreWebView2;
            var name = configuredHandle ?? botHandle;
            if (core != null)
            {
                openSetting(liveTab);
                core.Navigate(name == null ? "https://www.tiktok.com/login" : "https://www.tiktok.com/" + name);
                status.Text = "Wähle auf deinem TikTok-Profil „Profil bearbeiten“, um den Spitznamen zu ändern.";
            }
        };
        muteLive.CheckedChanged += delegate
        {
            if (browser.CoreWebView2 != null) browser.CoreWebView2.IsMuted = muteLive.Checked;
        };
        liveOptionsLeft.Controls.AddRange(new Control[] { liveStatus, monitor, nickname, muteLive });
        liveOptions.Controls.AddRange(new Control[] { spamStatus, liveOptionsLeft });
        ConfigureLiveMonitor(() => tabs.SelectedTab == settingsTab && Equals(menu.SelectedItem, liveTab.Text));
        var accountTab = new TabPage("Bot-Konto");
        var accountTools = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, Padding = new Padding(12) };
        var signIn = new Button { Text = "Bei TikTok anmelden", AutoSize = true, Enabled = login.Enabled };
        login.EnabledChanged += delegate { signIn.Enabled = login.Enabled; };
        signIn.Click += delegate { if (login.Enabled) login.PerformClick(); };
        var configured = new TextBox { Width = 260, AccessibleName = "Bot-Konto @Name" };
        var saveAccount = new Button { Text = "@Name speichern", AutoSize = true };
        var accountHelp = new Label { AutoSize = true, Text = "Die TikTok-Sitzung wird im lokalen Browserprofil gespeichert." };
        var accountPath = Path.Combine(data, "bot-account.txt");
        if (!smokeTest && File.Exists(accountPath))
        {
            try
            {
                configured.Text = File.ReadAllText(accountPath).Trim();
                if (Regex.IsMatch(configured.Text, @"\A@[a-zA-Z0-9_.]{1,64}\z")) configuredHandle = configured.Text;
            }
            catch (IOException error) { ErrorLog.Write("Bot-Konto", "Bot-Konto konnte nicht geladen werden.", error); }
            catch (UnauthorizedAccessException error) { ErrorLog.Write("Bot-Konto", "Bot-Konto konnte nicht geladen werden.", error); }
        }
        saveAccount.Click += delegate
        {
            var name = configured.Text.Trim();
            if (!Regex.IsMatch(name, @"\A@[a-zA-Z0-9_.]{1,64}\z"))
            {
                accountHelp.Text = "Gib den öffentlichen TikTok-@Namen ein.";
                return;
            }
            try
            {
                Directory.CreateDirectory(data);
                File.WriteAllText(accountPath, name);
                ShowSettingsFeedback(true);
                configuredHandle = name;
                missingAccountLogged = false;
                accountHelp.Text = "Gespeichert: " + name + ". Die Anmeldung erfolgt bei TikTok.";
            }
            catch (IOException error) { ShowSettingsFeedback(false); Report("Bot-Konto konnte nicht gespeichert werden.", error.GetType().Name); }
            catch (UnauthorizedAccessException error) { ShowSettingsFeedback(false); Report("Bot-Konto konnte nicht gespeichert werden.", error.GetType().Name); }
        };
        var diagnostics = new Button { Text = "Fehlerprotokoll anzeigen", AutoSize = true };
        diagnostics.Click += delegate { openSetting(errorTab); };
        accountTools.Controls.AddRange(new Control[] { accountState, signIn, new Label { Text = "Öffentlicher @Name des Bot-Kontos", AutoSize = true }, configured, saveAccount, accountHelp, diagnostics });
        accountTab.Controls.Add(accountTools);
        var intervalsTab = new TabPage("Prüfintervalle");
        var intervals = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown };
        var updateTimer = new Timer();
        AddInterval(intervals, "Updates prüfen (Minuten)", "update-interval", 60, updateTimer);
        AddInterval(intervals, "LIVE prüfen (Sekunden)", "live-interval-seconds", 20, liveTimer, 20, 14400, 1000, "live-interval");
        updateTimer.Tick += async delegate { await updater.Check(); };
        if (!smokeTest)
            Shown += async delegate { updateTimer.Start(); await updater.Check(); };
        Disposed += delegate { updateTimer.Dispose(); notices.Dispose(); };
        intervalsTab.Controls.Add(intervals);
        var designsTab = new TabPage("Designs");
        var designOptions = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, Padding = new Padding(12) };
        var designTitle = new Label { Text = "Design auswählen", Font = AppTheme.HeadingFont, AutoSize = true };
        var designPicker = new ThemeComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 250, AccessibleName = "Design" };
        var designPath = Path.Combine(data, "design.txt");
        try { if (File.Exists(designPath)) theme = AppTheme.Find(File.ReadAllText(designPath).Trim()); }
        catch (IOException error) { ErrorLog.Write("Designs", "Design konnte nicht geladen werden.", error); }
        catch (UnauthorizedAccessException error) { ErrorLog.Write("Designs", "Design konnte nicht geladen werden.", error); }
        foreach (var design in AppTheme.Designs) designPicker.Items.Add(design.Name);
        designPicker.SelectedItem = theme.Name;
        Action applyDesign = delegate
        {
            var next = AppTheme.Find(designPicker.SelectedItem as string);
            if (!SavePreference(designPath, next.Name)) { designPicker.SelectedItem = theme.Name; return; }
            theme = next;
            theme.Apply(this);
            if (!SystemInformation.HighContrast) brand.ForeColor = theme.Accent;
            updateLiveStatus(comments.ChatAvailable);
            refreshBell();
            if (saveSucceeded.HasValue) ShowSettingsFeedback(saveSucceeded.Value);
        };
        designPicker.SelectionChangeCommitted += delegate { applyDesign(); };
        var previews = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(0, 12, 0, 0) };
        foreach (var design in AppTheme.Designs)
        {
            var preview = new Button { Text = design.Name, Tag = design, Width = 110, Height = 41, FlatStyle = FlatStyle.Flat,
                BackColor = design.Selection, ForeColor = design.Accent, UseVisualStyleBackColor = false };
            preview.FlatAppearance.BorderColor = design.Border;
            if (SystemInformation.HighContrast)
            {
                preview.BackColor = SystemColors.Control;
                preview.ForeColor = SystemColors.ControlText;
            }
            preview.Click += delegate
            {
                designPicker.SelectedItem = design.Name;
                applyDesign();
            };
            previews.Controls.Add(preview);
        }
        designOptions.Controls.AddRange(new Control[] { designTitle, designPicker, previews });
        designsTab.Controls.Add(designOptions);
        var helpTab = new TabPage("Anleitung");
        helpTab.Controls.Add(new BotHelp { Dock = DockStyle.Fill });
        var speechTab = new TabPage("Wörter nicht vorlesen");
        var speechFilters = new SpeechFilters(data, ShowSettingsFeedback) { Dock = DockStyle.Fill };
        comments.ShouldReadComment = speechFilters.ShouldRead;
        speechTab.Controls.Add(speechFilters);
        var commandsTab = new TabPage("Befehle");
        commandsTab.Controls.Add(commands);
        var replyFiltersTab = new TabPage("KI-Antwortfilter");
        var replyFilters = new SpeechFilters(data, ShowSettingsFeedback, true) { Dock = DockStyle.Fill };
        replies.ShouldReply = replyFilters.ShouldRead;
        replyFiltersTab.Controls.Add(replyFilters);
        var learningTab = new TabPage("Lernvorschläge bearbeiten");
        learningTab.Controls.Add(learning);
        var ownRepliesTab = new TabPage("Eigene Chatantworten");
        ownRepliesTab.Controls.Add(replies.RuleEditor);
        var spamTab = new TabPage("Spam-Schutz");
        spamTab.Controls.Add(spam);
        var settingsPages = new[] { accountTab, liveTab, errorTab, intervalsTab, designsTab, speechTab, replyFiltersTab, spamTab,
            commandsTab, helpTab, learningTab, ownRepliesTab }.OrderBy(page => page.Text, StringComparer.Create(
                System.Globalization.CultureInfo.GetCultureInfo("de-DE"), true)).Concat(new[] { updatesTab });
        foreach (var page in settingsPages)
        {
            menu.Items.Add(page.Text);
            var panel = new Panel { Dock = DockStyle.Fill, Visible = false };
            while (page.Controls.Count > 0) panel.Controls.Add(page.Controls[0]);
            settingsContent.Controls.Add(panel);
            settingsPanels.Add(page.Text, panel);
        }
        // Keep the LIVE renderer mounted when another page covers it.
        Controls.Add(browser);
        Action layoutBrowser = delegate
        {
            if (tabs.SelectedTab == settingsTab && Equals(menu.SelectedItem, liveTab.Text))
            {
                browser.Bounds = RectangleToClient(webSlot.RectangleToScreen(webSlot.ClientRectangle));
                browser.BringToFront();
            }
            else
            {
                browser.Bounds = tabs.Bounds;
                browser.SendToBack();
            }
        };
        tabs.SelectionChanged += layoutBrowser;
        webSlot.SizeChanged += delegate { layoutBrowser(); };
        tabs.SizeChanged += delegate { layoutBrowser(); };
        Shown += delegate { layoutBrowser(); };
        menu.SelectedIndexChanged += delegate
        {
            foreach (var entry in settingsPanels)
                entry.Value.Visible = Equals(entry.Key, menu.SelectedItem);
            layoutBrowser();
        };
        menu.SelectedItem = accountTab.Text;
        Controls.Add(liveOptions);
        AcceptButton = open;
        open.Click += delegate
        {
            var target = watchedRoom;
            if (target == null)
            {
                status.Text = "Speichere zuerst ein festes LIVE-Konto über „Streamer ändern“.";
                return;
            }
            gifts.Watch(target);
            browser.CoreWebView2.Navigate(target);
        };
        login.Click += async delegate
        {
            if (await RefreshAccount() == false && !IsDisposed)
            {
                openSetting(liveTab);
                browser.CoreWebView2.Navigate("https://www.tiktok.com/login");
            }
        };
        Font = AppTheme.TextFont;
        theme.Apply(this);
        if (!SystemInformation.HighContrast) brand.ForeColor = theme.Accent;
        updateLiveStatus(false);
        Shown += InitializeBrowser;
    }

    private void AddInterval(Control panel, string label, string file, int fallback, Timer timer,
        int minimum = 1, int maximum = 240, int millisecondsPerUnit = 60000, string legacyMinutesFile = null)
    {
        var path = Path.Combine(data, file + ".txt");
        var interval = fallback;
        try
        {
            int saved;
            if (File.Exists(path) && int.TryParse(File.ReadAllText(path), out saved) && saved >= minimum && saved <= maximum)
                interval = saved;
            else if (!File.Exists(path) && legacyMinutesFile != null)
            {
                var legacy = Path.Combine(data, legacyMinutesFile + ".txt");
                if (File.Exists(legacy) && int.TryParse(File.ReadAllText(legacy), out saved) && saved >= 1 && saved <= 240)
                    interval = saved * 60;
            }
        }
        catch (IOException error) { ErrorLog.Write("Einstellungen", "Prüfintervall konnte nicht geladen werden.", error); }
        catch (UnauthorizedAccessException error) { ErrorLog.Write("Einstellungen", "Prüfintervall konnte nicht geladen werden.", error); }
        var field = new NumericUpDown { Minimum = minimum, Maximum = maximum, Value = interval, Width = 100, AccessibleName = label };
        timer.Interval = interval * millisecondsPerUnit;
        field.ValueChanged += delegate
        {
            if (SavePreference(path, ((int)field.Value).ToString())) timer.Interval = (int)field.Value * millisecondsPerUnit;
        };
        panel.Controls.Add(new Label { Text = label, AutoSize = true });
        panel.Controls.Add(field);
    }

    private void ConfigureLiveMonitor(Func<bool> webViewSelected)
    {
        if (smokeTest) return;
        var file = Path.Combine(data, "watched-live.txt");
        try
        {
            if (File.Exists(file)) watchedRoom = LiveAddress(File.ReadAllText(file));
            if (watchedRoom != null)
            {
                room.Text = watchedRoom;
                var preference = Path.Combine(data, "live-monitor-disabled");
                var savedMonitor = Path.Combine(data, "live-monitor.txt");
                bool enabled;
                monitor.Checked = File.Exists(savedMonitor) && bool.TryParse(File.ReadAllText(savedMonitor), out enabled)
                    ? enabled : !File.Exists(preference);
            }
        }
        catch (IOException error) { ErrorLog.Write("LIVE-Prüfung", "LIVE-Einstellungen konnten nicht geladen werden.", error); }
        catch (UnauthorizedAccessException error) { ErrorLog.Write("LIVE-Prüfung", "LIVE-Einstellungen konnten nicht geladen werden.", error); }
        monitor.CheckedChanged += delegate
        {
            if (monitor.Checked && watchedRoom == null)
            {
                monitor.Checked = false;
                status.Text = "Speichere zuerst ein festes LIVE-Konto.";
                return;
            }
            SavePreference(Path.Combine(data, "live-monitor.txt"), monitor.Checked.ToString());
            gifts.Watch(monitor.Checked ? watchedRoom : null);
            if (monitor.Checked && browser.CoreWebView2 != null) browser.CoreWebView2.Navigate(watchedRoom);
        };
        liveTimer.Tick += delegate
        {
            var core = browser.CoreWebView2;
            var target = watchedRoom;
            if (core == null || target == null || !monitor.Checked || comments.ChatAvailable) return;
            // Leave sign-in and profile editing visible while the user works there.
            if (webViewSelected() && !IsAllowedRoom(core.Source, target)) return;
            try { core.Navigate(target); }
            catch (InvalidOperationException error) { ErrorLog.Write("LIVE-Prüfung", "Das gespeicherte LIVE konnte nicht geöffnet werden.", error); }
        };
    }

    private bool SaveMonitor(string target)
    {
        if (!SavePreference(Path.Combine(data, "watched-live.txt"), target)) return false;
        watchedRoom = target;
        gifts.Watch(monitor.Checked ? target : null);
        comments.SetConnection(false);
        return true;
    }

    private void BindSetting(string name, CheckBox field)
    {
        var path = Path.Combine(data, name + ".txt");
        try
        {
            bool saved;
            if (File.Exists(path) && bool.TryParse(File.ReadAllText(path), out saved)) field.Checked = saved;
        }
        catch (IOException error) { ErrorLog.Write("Einstellungen", "Einstellung konnte nicht gelesen werden.", error); }
        catch (UnauthorizedAccessException error) { ErrorLog.Write("Einstellungen", "Einstellung konnte nicht gelesen werden.", error); }
        field.CheckedChanged += delegate { SavePreference(path, field.Checked.ToString()); };
    }

    private bool SavePreference(string path, string value)
    {
        return ChatReplies.Persist(path, value, ShowSettingsFeedback);
    }

    private void ShowSettingsFeedback(bool saved)
    {
        saveSucceeded = saved;
        settingsFeedback.Text = saved ? "Einstellung gespeichert" : "Einstellung konnte nicht gespeichert werden";
        settingsFeedback.ForeColor = SystemInformation.HighContrast ? SystemColors.ControlText : saved ? theme.Accent :
            (theme.Name == "Klar" ? Color.Firebrick : Color.LightSalmon);
        settingsFeedback.Visible = true;
    }

    private static string LiveAddress(string input)
    {
        input = input.Trim();
        var handle = Regex.Match(input, @"\A@([a-zA-Z0-9_.]{1,64})\z");
        Uri uri;
        if (!handle.Success && Uri.TryCreate(input, UriKind.Absolute, out uri) &&
            uri.Scheme == "https" && uri.IsDefaultPort && uri.UserInfo.Length == 0 &&
            (uri.Host == "www.tiktok.com" || uri.Host == "tiktok.com"))
            handle = Regex.Match(uri.AbsolutePath, @"\A/@([a-zA-Z0-9_.]{1,64})/live/?\z", RegexOptions.IgnoreCase);
        return handle.Success ? "https://www.tiktok.com/@" + handle.Groups[1].Value + "/live" : null;
    }

    private static bool IsAllowedRoom(string address, string target)
    {
        Uri uri;
        return target != null && Uri.TryCreate(address, UriKind.Absolute, out uri) &&
            uri.Host == "www.tiktok.com" && string.Equals(LiveAddress(address), target, StringComparison.OrdinalIgnoreCase);
    }

    private async void InitializeBrowser(object sender, EventArgs args)
    {
        try
        {
            Directory.CreateDirectory(data);
            await browser.EnsureCoreWebView2Async();
            var core = browser.CoreWebView2;
            core.Settings.IsWebMessageEnabled = false;
            core.Settings.AreHostObjectsAllowed = false;
            core.IsMuted = muteLive.Checked;
            if (smokeTest)
            {
                core.NavigationCompleted += async (source, result) =>
                {
                    try
                    {
                        if (result.IsSuccess && core.DocumentTitle == "TikTok-Bot Smoke" &&
                            Directory.Exists(browser.CreationProperties.UserDataFolder) &&
                            LiveAddress("@creator") == "https://www.tiktok.com/@creator/live" &&
                            LiveAddress("https://tiktok.com/@creator/live?share=1") == "https://www.tiktok.com/@creator/live" &&
                            LiveAddress("https://www.tiktok.com.example.org/@creator/live") == null &&
                            await LiveComments.VerifyReader(core) && VerifyErrorLog() && LiveComments.VerifyVoicePreferences(data) &&
                            VerifyHeaderActions() && VerifyLoginButton() && SpeechFilters.Verify(data) &&
                            await MusicQueue.VerifyChoices(data) && MusicQueue.VerifySettingsPersistence(data) &&
                            ChatReplies.VerifySettingsPersistence(data) && MusicCommands.Verify(data) && ChatLearning.Verify(data) && LiveStats.Verify(data) &&
                            await ChatReplies.VerifyBundledModel() && SpamProtection.VerifyDetection())
                            ExitCode = 0;
                    }
                    finally { Close(); }
                };
                core.NavigateToString("<title>TikTok-Bot Smoke</title><div data-e2e='chat-room'>" +
                    "<div data-e2e='chat-message'><b data-e2e='message-owner-name'>Zuschauer</b>" +
                    "<span class='break-words align-middle'>Vorhandener Kommentar</span></div></div>");
                return;
            }

            core.NavigationStarting += delegate { status.Text = "Seite wird geladen …"; };
            core.NavigationCompleted += async (source, result) =>
            {
                if (result.HttpStatusCode == 404)
                    status.Text = "TikTok hat diese Seite nicht gefunden. Prüfe den @Namen.";
                else if (result.IsSuccess && result.HttpStatusCode < 400)
                {
                    status.Text = "TikTok-Seite geladen.";
                    var address = core.Source;
                    var handle = Regex.Match(address, @"\Ahttps://www\.tiktok\.com/(@[a-zA-Z0-9_.]{1,64})/?(?:[?#].*)?\z");
                    if (handle.Success)
                    {
                        try
                        {
                            var title = await core.ExecuteScriptAsync("document.querySelector('[data-e2e=user-title]')?.textContent.trim() ?? null");
                            if (IsDisposed || core.Source != address) return;
                            var expected = handle.Groups[1].Value;
                            status.Text = title.Equals("\"" + expected.TrimStart('@') + "\"", StringComparison.OrdinalIgnoreCase) ||
                                title.Equals("\"" + expected + "\"", StringComparison.OrdinalIgnoreCase)
                                ? "TikTok-Profil bestätigt: " + expected
                                : "TikTok-Profil konnte nicht eindeutig bestätigt werden.";
                        }
                        catch (InvalidOperationException error) { ErrorLog.Write("TikTok-Profil", "Profil konnte nicht überprüft werden.", error); }
                    }
                }
                else
                    Report("Seite konnte nicht geladen werden.", result.WebErrorStatus + ", HTTP " + result.HttpStatusCode);
            };
            core.ProcessFailed += (source, result) =>
            {
                comments.SetConnection(false);
                Report("Browseransicht ausgefallen. Starte die App neu.", result.ProcessFailedKind.ToString());
            };
            comments.Attach(core, address => IsAllowedRoom(address, watchedRoom));
            accountTimer.Tick += CheckAccount;
            accountTimer.Start();
            open.Enabled = true;
            status.Text = "Öffne deinen LIVE oder melde das Bot-Konto an.";
            liveTimer.Start();
            if (watchedRoom != null && monitor.Checked)
            {
                gifts.Watch(watchedRoom);
                core.Navigate(watchedRoom);
            }
            await RefreshAccount();
        }
        catch (Exception error)
        {
            if (IsDisposed) return;
            Report("WebView2 konnte nicht gestartet werden. Prüfe die installierte WebView2 Runtime.", error.GetType().Name);
            if (smokeTest) Close();
        }
    }

    private static bool VerifyErrorLog()
    {
        const string secret = "chat-key-must-not-appear";
        ErrorLog.Write("Starttest", "Absichtlicher Testfehler.", new IOException(secret));
        var entries = ErrorLog.Read();
        ErrorLog.Clear();
        return entries.Contains("Starttest | Absichtlicher Testfehler. | IOException") && !entries.Contains(secret) &&
            ErrorLog.Read() == "Keine Fehler protokolliert." &&
            RunningGame.ParseSteamTitle(@"""name"" ""Euro Truck Simulator 2""") == "Euro Truck Simulator 2" &&
            RunningGame.TitleFromExecutable(@"D:\GOG Games\Testspiel\game.exe", "Testspiel", "", "") == "Testspiel" &&
            RunningGame.TitleFromExecutable(@"D:\Games\EGS\Launcher.exe", "Launcher", "", "") == "" &&
            MusicCommands.IsCommand("  #Musikwunsch Motor Town", MusicCommands.DefaultWish, MusicCommands.DefaultAnswer) &&
            MusicCommands.Selection("#antwort 2", MusicCommands.DefaultAnswer).Groups[1].Value == "2" &&
            MusicCommands.Selection("#\u200B antwort\u00A02", MusicCommands.DefaultAnswer).Groups[1].Value == "2" &&
            MusicCommands.Selection("#Wahl 3", "#wahl").Groups[1].Value == "3" &&
            !MusicCommands.Selection("#Antowrt 1", MusicCommands.DefaultAnswer).Success &&
            !MusicCommands.Selection("#Antwort 4", MusicCommands.DefaultAnswer).Success &&
            !MusicCommands.Selection("#Antwort1", MusicCommands.DefaultAnswer).Success &&
            MusicCommands.IsCommand("#Antowrt 1", MusicCommands.DefaultWish, MusicCommands.DefaultAnswer) &&
            MusicCommands.IsCommand("#Antwort: 2", MusicCommands.DefaultWish, MusicCommands.DefaultAnswer) &&
            MusicCommands.IsCommand("#Antwort1", MusicCommands.DefaultWish, MusicCommands.DefaultAnswer) &&
            MusicCommands.IsCommand("Antwort 1", MusicCommands.DefaultWish, MusicCommands.DefaultAnswer) &&
            MusicCommands.IsCommand("#Antworten 1", MusicCommands.DefaultWish, MusicCommands.DefaultAnswer) &&
            MusicCommands.IsCommand("#Wahl2", "#Musik", "#Wahl2") &&
            !MusicCommands.IsCommand("#Andere 2", MusicCommands.DefaultWish, MusicCommands.DefaultAnswer) &&
            !MusicCommands.IsCommand("Wie geht ein Musikwunsch?", MusicCommands.DefaultWish, MusicCommands.DefaultAnswer) &&
            ReplyFingerprint("Hallo\u200B  Mello") == ReplyFingerprint("HalloMello") &&
            ChatReplies.GameReply("Was ist das denn für ein Spiel?", "Motor Town") == "Das Spiel heißt Motor Town." &&
            ChatReplies.GameReply("Was für Spiele spielst du?", "Euro Truck Simulator 2") == "Das Spiel heißt Euro Truck Simulator 2." &&
            ChatReplies.GameReply("Was zockst du gerade?", "Minecraft") == "Das Spiel heißt Minecraft." &&
            ChatReplies.GameReply("Wie heisst, das Spiel?", "Motor Town") == "Das Spiel heißt Motor Town." &&
            ChatReplies.GameReply("für für ein Spiele ist das", "Motor Town") == "Das Spiel heißt Motor Town." &&
            ChatReplies.GameReply("Wie heißt das Spiel?", "") == "Ich habe gerade keinen Spielnamen. Frag am besten den Streamer." &&
            ChatReplies.GameReply("Welches Lied läuft?", "Minecraft") == null &&
            YouTubeMusicControl.VideoId("https://music.youtube.com/watch?v=abcdefghijk") == "abcdefghijk" &&
            ChatReplies.Suggest("Moin!", "") != null &&
            ChatReplies.Suggest("Wie geht es dir?", "") == "Mir geht’s gut, danke! Und dir?" &&
            ChatReplies.Suggest("Na, wie geht’s dir heute?", "") == "Mir geht’s gut, danke! Und dir?" &&
            ChatReplies.Suggest("Alles gut bei dir?", "") == "Mir geht’s gut, danke! Und dir?" &&
            ChatReplies.Suggest("Wie heißt das Spiel?", "Minecraft") == "Das Spiel heißt Minecraft." &&
            ChatReplies.Suggest("Wie kann ich mir ein Lied wünschen?", "", true).Contains("#Musikwunsch") &&
            ChatReplies.Suggest("Wie mache ich Musik?", "", true).Contains("#Musikwunsch") &&
            ChatReplies.Suggest("Wie mache ich Musik?", "", false).Contains("deaktiviert") &&
            ChatReplies.FindSavedAnswer("Wo finde ich denn die Regeln?", new System.Collections.Generic.Dictionary<string, string> { { "Wo finde ich die Regeln", "Im Profil." } }) == "Im Profil." &&
            ChatReplies.FindSavedAnswer("Wo finde ich nicht die Regeln?", new System.Collections.Generic.Dictionary<string, string> { { "Wo finde ich die Regeln", "Im Profil." } }) == null &&
            ChatReplies.Suggest("Kann ich mir einen Song wünschen?", "", false).Contains("deaktiviert") &&
            ChatReplies.Suggest("Wo sehe ich meine Anfrage?", "") == null &&
            ChatReplies.GiftThanks("Alex", "Rose", 2) == "Danke, Alex, für 2 × Rose!" &&
            ChatReplies.Suggest("okay", "") == null &&
            SpotifyQueueControl.ParseTracks("{\"tracks\":{\"items\":[{\"uri\":\"spotify:track:1234567890123456789012\",\"name\":\"Test\"},{\"uri\":\"spotify:track:1234567890123456789012\",\"name\":\"Duplikat\"},{\"uri\":\"spotify:track:1234567890123456789013\",\"name\":\"Gesperrt\",\"is_playable\":false}]}}").Length == 1 &&
            ChatReplies.CleanAiReply(" KEINE_ANTWORT. ") == null &&
            ChatReplies.CleanAiReply(" Klar, gerne! ") == "Klar, gerne!" &&
            ChatReplies.CleanAiReply("Antwort: Wir spielen ETS2.") == "Wir spielen ETS2." &&
            ChatReplies.CleanAiReply("Vorher: Kommentar (Spiel: ETS2)") == null &&
            ChatReplies.CleanAiReply("Die Antwort wurde von Tach erhalten.") == null &&
            ChatReplies.CleanAiReply("{\"kommentar\":\"Welches Spiel?\"}") == null &&
            ChatReplies.CleanAiReply("Welches Spiel?", "Welches Spiel?") == null &&
            IsAllowedRoom("https://www.tiktok.com/@Creator/live?share=1", LiveAddress("@creator")) &&
            !IsAllowedRoom("https://www.tiktok.com/@other/live", LiveAddress("@creator")) &&
            !IsAllowedRoom("https://www.tiktok.com/@creator/live", null) &&
            LiveComments.CanReadChatInBackground(true, false) &&
            !LiveComments.CanReadChatInBackground(false, false) &&
            !LiveComments.CanReadChatInBackground(true, true) &&
            LiveComments.SpeechLine("✨ Jonas 💜", "Hallo zusammen") == "Jonas: Hallo zusammen" &&
            LiveComments.SpeechLine("✨💜", "Hallo") == "Hallo" &&
            FormatViewerReply("viewer_1", "Die Antwort ist: Das Spiel heißt ETS2.") == "@viewer_1 Das Spiel heißt ETS2." &&
            FormatViewerReply("", "Antwort") == null;
    }

    private async void CheckAccount(object sender, EventArgs args)
    {
        await RefreshAccount();
    }

    private bool sendingReply;
    private static readonly TimeSpan ReplyPause = TimeSpan.FromSeconds(5);
    private DateTime nextReplyTime;
    private readonly System.Collections.Generic.Dictionary<string, DateTime> recentBotReplies =
        new System.Collections.Generic.Dictionary<string, DateTime>(StringComparer.Ordinal);

    private static string ReplyFingerprint(string text) { return Regex.Replace(text, @"[\s\u200B\uFEFF]+", "").ToUpperInvariant(); }

    private bool IsOwnComment(string handle, string message)
    {
        var author = string.IsNullOrWhiteSpace(handle) ? null : "@" + handle.TrimStart('@');
        var ownAccount = author != null && (string.Equals(author, botHandle, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(author, configuredHandle, StringComparison.OrdinalIgnoreCase));
        var text = ReplyFingerprint(message);
        DateTime sentAt;
        var echo = recentBotReplies.TryGetValue(text, out sentAt) && DateTime.UtcNow - sentAt < TimeSpan.FromSeconds(30);
        if (ownAccount || echo)
        {
            if (ownAccount) recentBotReplies.Remove(text);
            return true;
        }
        return false;
    }

    private System.Threading.Tasks.Task<string> SendLiveReply(string reply, string viewer) { return SendLiveReply(reply, viewer, false); }

    private async System.Threading.Tasks.Task<string> SendLiveReply(string reply, string viewer, bool musicChoice)
    {
        const string fallback = "Antwortvorschlag bereit. ";
        if (!musicChoice)
        {
            reply = FormatViewerReply(viewer, reply);
            if (reply == null)
            {
                ErrorLog.Write("Chatantworten", "Antwort wurde nicht gesendet, weil TikToks eindeutiger Benutzername fehlt.");
                return fallback + "TikTok-Benutzername konnte nicht sicher erkannt werden; Antwort wurde nicht ohne Markierung gesendet.";
            }
        }
        var core = browser.CoreWebView2;
        var target = watchedRoom;
        if (core == null || !comments.ChatAvailable || !IsAllowedRoom(core.Source, target))
            return fallback + "Das gespeicherte LIVE ist nicht verbunden.";
        if (sendingReply || (!musicChoice && DateTime.UtcNow < nextReplyTime))
            return ChatReplies.PauseNotice;
        sendingReply = true;
        try
        {
            var cookies = await core.CookieManager.GetCookiesAsync("https://www.tiktok.com/");
            if (IsDisposed || !comments.ChatAvailable || target != watchedRoom || !IsAllowedRoom(core.Source, target))
                return fallback + "Das gespeicherte LIVE ist nicht verbunden.";
            var signedIn = false;
            foreach (var cookie in cookies)
                if ((cookie.Name == "sessionid" || cookie.Name == "sessionid_ss") && !string.IsNullOrEmpty(cookie.Value) &&
                    (cookie.IsSession || cookie.Expires.ToUniversalTime() > DateTime.UtcNow)) signedIn = true;
            if (!signedIn) return fallback + "Melde zuerst das Bot-Konto bei TikTok an.";
            if (configuredHandle != null && botHandle != null && !string.Equals(configuredHandle, botHandle, StringComparison.OrdinalIgnoreCase))
                return fallback + "Das angemeldete Konto weicht vom gespeicherten Bot-Konto ab.";

            var now = DateTime.UtcNow;
            foreach (var text in new System.Collections.Generic.List<string>(recentBotReplies.Keys))
                if (now - recentBotReplies[text] >= TimeSpan.FromSeconds(30)) recentBotReplies.Remove(text);
            recentBotReplies[ReplyFingerprint(reply)] = now;
            var json = new System.Web.Script.Serialization.JavaScriptSerializer();
            var result = await core.ExecuteScriptAsync(@"(() => {
                if ((location.origin + location.pathname.replace(/\/$/, '')).toLowerCase() !== " + json.Serialize(target.ToLowerInvariant()) + @") return 'room';
                const root = document.querySelector('[data-e2e=live-chat-container], [data-e2e=chat-room]');
                if (!root) return 'missing-chat';
                const editorSelector = '[data-e2e*=""chat"" i][contenteditable], [data-e2e*=""input"" i][contenteditable], ' +
                    '[contenteditable=""true""], [contenteditable][role=""textbox""], [contenteditable][maxlength=""150""], ' +
                    '[data-e2e*=""chat"" i] textarea, [data-e2e*=""input"" i] textarea, [data-e2e*=""chat"" i] input[type=""text""]';
                const sendSelector = '[data-e2e*=""send"" i], [aria-label*=""send"" i], [aria-label*=""senden"" i], ' +
                    '[title*=""send"" i], [title*=""senden"" i], button[type=""submit""]';
                const visible = node => node.getClientRects().length > 0 && getComputedStyle(node).visibility === 'visible';
                const isEditor = e => e.isContentEditable || e.matches('textarea, input[type=""text""]');
                const editorText = e => (('value' in e ? e.value : e.innerText) || '').replace(/[\u200B\uFEFF]/g, '');
                let editors = Array.from(root.querySelectorAll(editorSelector)).filter(e => isEditor(e) && visible(e));
                if (!editors.length) editors = Array.from(document.querySelectorAll(editorSelector + ', [role=""textbox""]'))
                    .filter(e => isEditor(e) && visible(e) && (e.matches('[data-e2e*=""chat"" i], [data-e2e*=""input"" i], [aria-label*=""chat"" i], [aria-label*=""comment"" i], [placeholder*=""chat"" i], [placeholder*=""comment"" i], [data-placeholder*=""chat"" i], [data-placeholder*=""comment"" i]') || e.closest('[data-e2e*=""chat"" i]')));
                if (editors.length > 1) return 'ambiguous';
                if (!editors.length) return 'missing-editor';
                let editor = editors[0];
                const findSend = anchor => {
                    const scopes = [];
                    const form = anchor.closest('form');
                    if (form && root.contains(form)) scopes.push(form);
                    for (let scope = anchor.parentElement, depth = 0; scope && root.contains(scope) && depth < 8; scope = scope.parentElement, depth++)
                        scopes.push(scope);
                    scopes.push(root);
                    for (const scope of scopes) {
                        const buttons = Array.from(scope.querySelectorAll(sendSelector)).filter(visible);
                        const candidates = buttons.filter(node => !buttons.some(other => other !== node && node.contains(other)));
                        if (candidates.length === 1) return candidates[0];
                    }
                    return null;
                };

                if (editorText(editor).trim()) return 'draft';
                editor.focus({ preventScroll: true });
                let reply = " + json.Serialize(reply) + @";
                if (reply.includes('\n') && editor.getAttribute('aria-multiline') === 'false') reply = reply.replace(/\n/g, ' ');
                if (document.activeElement !== editor) return 'focus';
                const normalize = text => text.replace(/\s+/g, ' ').trim();
                if (editor.isContentEditable) {
                    if (!document.execCommand('insertText', false, reply)) return 'insert';
                } else {
                    const prototype = editor.tagName === 'TEXTAREA' ? HTMLTextAreaElement.prototype : HTMLInputElement.prototype;
                    Object.getOwnPropertyDescriptor(prototype, 'value').set.call(editor, reply);
                    editor.dispatchEvent(new InputEvent('input', { bubbles: true, inputType: 'insertText', data: reply }));
                }
                if (normalize(editorText(editor)) !== normalize(reply)) return 'insert';
                editor = document.activeElement;
                if (!editor || !isEditor(editor) || normalize(editorText(editor)) !== normalize(reply)) return 'insert';
                const send = findSend(editor);
                if (!send) return 'enter';
                if (send.disabled || send.getAttribute('aria-disabled') === 'true') return 'disabled';
                send.click();
                return 'clicked';
            })()");
            if (result != "\"enter\"" && result != "\"clicked\"") recentBotReplies.Remove(ReplyFingerprint(reply));
            if (result == "\"enter\"" || result == "\"clicked\"")
            {
                var confirmation = await ConfirmReplySent(core, target, reply);
                if (confirmation == "draft")
                {
                    // TikTok can leave the draft in the editor after a DOM click. Refocus
                    // the exact editor first; CDP Enter otherwise may target the page body.
                    if (await FocusReplyEditor(core, target, reply))
                    {
                        await PressReplyEnter(core, target);
                        confirmation = await ConfirmReplySent(core, target, reply);
                    }
                }
                if (confirmation == "draft")
                {
                    var clicked = await ClickReplySendButton(core, target, reply);
                    if (clicked == "\"clicked\"") confirmation = await ConfirmReplySent(core, target, reply);
                }
                if (confirmation != "sent" && confirmation != "cleared")
                {
                    recentBotReplies.Remove(ReplyFingerprint(reply));
                    ErrorLog.Write("Chatantworten", "TikTok hat den Versand nicht bestätigt (send-unconfirmed, Status: " + confirmation + ", erster Versuch: " + result.Trim('"') + ").");
                    return fallback + "TikTok hat die Antwort nicht angenommen. Details stehen im Fehlerlog.";
                }
                result = "\"submitted\"";
            }
            if (result == "\"submitted\"")
            {
                nextReplyTime = DateTime.UtcNow.Add(ReplyPause);
                return "Antwort an TikTok übergeben. Die Veröffentlichung siehst du im LIVE-Chat.";
            }
            switch (result)
            {
                case "\"room\"":
                    return fallback + "Das gespeicherte LIVE ist nicht verbunden.";
                case "\"draft\"":
                    return fallback + "Im TikTok-Chatfeld steht bereits ein Entwurf.";
                case "\"missing-chat\"":
                case "\"missing-editor\"":
                case "\"missing-button\"":
                case "\"ambiguous\"":
                case "\"focus\"":
                case "\"insert\"":
                case "\"disabled\"":
                    ErrorLog.Write("Chatantworten", "TikTok-Sendeversuch nicht möglich (" + result.Trim('"') + ").");
                    return fallback + "TikTok-Sendefeld nicht verfügbar. Details stehen im Fehlerlog.";
                default:
                    ErrorLog.Write("Chatantworten", "TikTok-Sendeversuch lieferte keinen verwertbaren Status.");
                    return fallback + "TikTok-Sendeversuch fehlgeschlagen.";
            }
        }
        catch (InvalidOperationException error)
        {
            if (!IsDisposed) ErrorLog.Write("Chatantworten", "TikTok-Sendeversuch fehlgeschlagen.", error);
            return fallback + "TikTok-Sendeversuch fehlgeschlagen.";
        }
        finally { sendingReply = false; }
    }

    internal static string FormatViewerReply(string handle, string reply)
    {
        if (string.IsNullOrWhiteSpace(handle) ||
            !Regex.IsMatch(handle.Trim().TrimStart('@'), @"\A[a-zA-Z0-9_.]{1,64}\z") ||
            string.IsNullOrWhiteSpace(reply)) return null;
        var cleanReply = Regex.Replace(reply.Trim(), @"\A(?:ja[, ]+)?(?:die\s+)?antwort\s+(?:ist|lautet)(?:\s+hier)?\s*[:,]?\s*", "", RegexOptions.IgnoreCase);
        cleanReply = Regex.Replace(cleanReply, @"\Aantwort\s*:\s*", "", RegexOptions.IgnoreCase).Trim();
        if (cleanReply.Length == 0) return null;
        return "@" + handle.Trim().TrimStart('@') + " " + cleanReply;
    }

    private async System.Threading.Tasks.Task<string> ConfirmReplySent(Microsoft.Web.WebView2.Core.CoreWebView2 core, string target, string reply)
    {
        var json = new System.Web.Script.Serialization.JavaScriptSerializer();
        var script = @"(() => {
            if ((location.origin + location.pathname.replace(/\/$/, '')).toLowerCase() !== " + json.Serialize(target.ToLowerInvariant()) + @") return 'room';
            const root = document.querySelector('[data-e2e=live-chat-container], [data-e2e=chat-room]');
            if (!root) return 'waiting';
            const normalize = text => (text || '').replace(/[\u200B\uFEFF]/g, '').replace(/\s+/g, ' ').trim();
            const expected = normalize(" + json.Serialize(reply) + @");
            const rows = Array.from(root.querySelectorAll('[data-e2e=chat-message]'));
            if (rows.some(row => normalize(row.innerText).endsWith(expected))) return 'sent';
            const editorSelector = '[data-e2e*=""chat"" i][contenteditable], [data-e2e*=""input"" i][contenteditable], [contenteditable=""true""], [contenteditable][role=""textbox""], [contenteditable][maxlength=""150""], [data-e2e*=""chat"" i] textarea, [data-e2e*=""input"" i] textarea, [data-e2e*=""chat"" i] input[type=""text""]';
            let editors = Array.from(root.querySelectorAll(editorSelector))
                .filter(node => (node.isContentEditable || node.matches('textarea, input[type=""text""]')) && node.getClientRects().length > 0 && getComputedStyle(node).visibility === 'visible');
            if (!editors.length) editors = Array.from(document.querySelectorAll(editorSelector + ', [role=""textbox""]'))
                .filter(node => (node.isContentEditable || node.matches('textarea, input[type=""text""]')) && node.getClientRects().length > 0 && getComputedStyle(node).visibility === 'visible' &&
                    (node.matches('[data-e2e*=""chat"" i], [data-e2e*=""input"" i], [aria-label*=""chat"" i], [aria-label*=""comment"" i], [placeholder*=""chat"" i], [placeholder*=""comment"" i], [data-placeholder*=""chat"" i], [data-placeholder*=""comment"" i]') || node.closest('[data-e2e*=""chat"" i]')));
            if (editors.length !== 1) return 'waiting';
            const current = normalize('value' in editors[0] ? editors[0].value : editors[0].innerText);
            if (!current) return 'cleared';
            return current === expected ? 'draft' : 'changed';
        })()";
        for (var attempt = 0; attempt < 10; attempt++)
        {
            if (IsDisposed || target != watchedRoom || !comments.ChatAvailable || !IsAllowedRoom(core.Source, target)) return "room";
            var result = await core.ExecuteScriptAsync(script);
            if (result == "\"sent\"") return "sent";
            if (result == "\"cleared\"") return "cleared";
            if (result == "\"changed\"" || result == "\"room\"") return result.Trim('"');
            await System.Threading.Tasks.Task.Delay(250);
        }
        return "draft";
    }

    private async System.Threading.Tasks.Task<bool> FocusReplyEditor(Microsoft.Web.WebView2.Core.CoreWebView2 core, string target, string reply)
    {
        if (IsDisposed || target != watchedRoom || !comments.ChatAvailable || !IsAllowedRoom(core.Source, target)) return false;
        var json = new System.Web.Script.Serialization.JavaScriptSerializer();
        var script = @"(() => {
            if ((location.origin + location.pathname.replace(/\/$/, '')).toLowerCase() !== " + json.Serialize(target.ToLowerInvariant()) + @") return 'room';
            const root = document.querySelector('[data-e2e=live-chat-container], [data-e2e=chat-room]');
            if (!root) return 'missing-chat';
            const selector = '[data-e2e*=""chat"" i][contenteditable], [data-e2e*=""input"" i][contenteditable], [contenteditable=""true""], [contenteditable][role=""textbox""], [contenteditable][maxlength=""150""], [data-e2e*=""chat"" i] textarea, [data-e2e*=""input"" i] textarea, [data-e2e*=""chat"" i] input[type=""text""]';
            const visible = node => node.getClientRects().length > 0 && getComputedStyle(node).visibility === 'visible';
            let editors = Array.from(root.querySelectorAll(selector)).filter(node => (node.isContentEditable || node.matches('textarea, input[type=""text""]')) && visible(node));
            if (!editors.length) editors = Array.from(document.querySelectorAll(selector + ', [role=""textbox""]'))
                .filter(node => (node.isContentEditable || node.matches('textarea, input[type=""text""]')) && visible(node) && (node.closest('[data-e2e*=""chat"" i]') || node.matches('[aria-label*=""chat"" i], [placeholder*=""chat"" i], [data-placeholder*=""chat"" i]')));
            if (editors.length !== 1) return 'ambiguous';
            const editor = editors[0];
            const normalize = text => (text || '').replace(/[\u200B\uFEFF]/g, '').replace(/\s+/g, ' ').trim();
            const value = () => normalize('value' in editor ? editor.value : editor.innerText);
            if (value() !== normalize(" + json.Serialize(reply) + @")) return 'changed';
            editor.focus({ preventScroll: true });
            if (editor.isContentEditable) {
                const range = document.createRange(); range.selectNodeContents(editor); range.collapse(false);
                const selection = window.getSelection(); selection.removeAllRanges(); selection.addRange(range);
            } else editor.setSelectionRange(editor.value.length, editor.value.length);
            return document.activeElement === editor ? 'focused' : 'focus-failed';
        })()";
        return await core.ExecuteScriptAsync(script) == "\"focused\"";
    }

    private async System.Threading.Tasks.Task<string> ClickReplySendButton(Microsoft.Web.WebView2.Core.CoreWebView2 core, string target, string reply)
    {
        var json = new System.Web.Script.Serialization.JavaScriptSerializer();
        var script = @"(() => {
            if ((location.origin + location.pathname.replace(/\/$/, '')).toLowerCase() !== " + json.Serialize(target.ToLowerInvariant()) + @") return 'room';
            const root = document.querySelector('[data-e2e=live-chat-container], [data-e2e=chat-room]');
            if (!root) return 'missing-chat';
            const visible = node => node.getClientRects().length > 0 && getComputedStyle(node).visibility === 'visible';
            const editorSelector = '[data-e2e*=""chat"" i][contenteditable], [data-e2e*=""input"" i][contenteditable], [contenteditable=""true""], [contenteditable][role=""textbox""], [contenteditable][maxlength=""150""], [data-e2e*=""chat"" i] textarea, [data-e2e*=""input"" i] textarea, [data-e2e*=""chat"" i] input[type=""text""]';
            let editors = Array.from(root.querySelectorAll(editorSelector))
                .filter(node => (node.isContentEditable || node.matches('textarea, input[type=""text""]')) && visible(node));
            if (!editors.length) editors = Array.from(document.querySelectorAll(editorSelector + ', [role=""textbox""]'))
                .filter(node => (node.isContentEditable || node.matches('textarea, input[type=""text""]')) && visible(node) &&
                    (node.matches('[data-e2e*=""chat"" i], [data-e2e*=""input"" i], [aria-label*=""chat"" i], [aria-label*=""comment"" i], [placeholder*=""chat"" i], [placeholder*=""comment"" i], [data-placeholder*=""chat"" i], [data-placeholder*=""comment"" i]') || node.closest('[data-e2e*=""chat"" i]')));
            if (editors.length !== 1) return 'missing-editor';
            const editor = editors[0];
            const normalize = text => (text || '').replace(/[\u200B\uFEFF]/g, '').replace(/\s+/g, ' ').trim();
            if (normalize('value' in editor ? editor.value : editor.innerText) !== normalize(" + json.Serialize(reply) + @")) return 'draft-changed';
            const selector = '[data-e2e*=""send"" i], [aria-label*=""send"" i], [aria-label*=""senden"" i], [title*=""send"" i], [title*=""senden"" i], button[type=""submit""]';
            const scopes = [];
            const form = editor.closest('form');
            if (form && root.contains(form)) scopes.push(form);
            for (let scope = editor.parentElement, depth = 0; scope && root.contains(scope) && depth < 8; scope = scope.parentElement, depth++) scopes.push(scope);
            scopes.push(root);
            for (const scope of scopes) {
                const buttons = Array.from(scope.querySelectorAll(selector)).filter(visible);
                const candidates = buttons.filter(node => !buttons.some(other => other !== node && node.contains(other)));
                if (candidates.length !== 1) continue;
                const send = candidates[0];
                if (send.disabled || send.getAttribute('aria-disabled') === 'true') return 'disabled';
                send.click();
                return 'clicked';
            }
            return 'missing-button';
        })()";
        return await core.ExecuteScriptAsync(script);
    }

    private async System.Threading.Tasks.Task<bool> PressReplyEnter(Microsoft.Web.WebView2.Core.CoreWebView2 core, string target)
    {
        if (IsDisposed || target != watchedRoom || !comments.ChatAvailable || !IsAllowedRoom(core.Source, target)) return false;
        const string enter = "\"key\":\"Enter\",\"code\":\"Enter\",\"windowsVirtualKeyCode\":13";
        await core.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent", "{\"type\":\"keyDown\",\"text\":\"\\r\"," + enter + "}");
        await core.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent", "{\"type\":\"keyUp\"," + enter + "}");
        return true;
    }

    private async System.Threading.Tasks.Task<string> MuteLiveViewer(SpamProtection.SpamCandidate candidate)
    {
        const string unavailable = "Mute nicht möglich; TikTok-Menü oder Moderatorrechte nicht erkannt.";
        var core = browser.CoreWebView2;
        var target = watchedRoom;
        if (candidate == null || core == null || !comments.ChatAvailable || !IsAllowedRoom(core.Source, target))
            return "LIVE nicht verbunden; nur protokolliert.";
        try
        {
            var json = new System.Web.Script.Serialization.JavaScriptSerializer();
            var openScript = @"(() => {
                if ((location.origin + location.pathname.replace(/\/$/, '')).toLowerCase() !== " + json.Serialize(target.ToLowerInvariant()) + @") return 'room';
                const root = document.querySelector('[data-e2e=live-chat-container], [data-e2e=chat-room]');
                if (!root) return 'missing-chat';
                const wanted = " + json.Serialize(candidate.Handle.ToLowerInvariant()) + @";
                const rows = Array.from(root.querySelectorAll('[data-e2e=chat-message]')).reverse();
                const row = rows.find(item => {
                    const owner = item.querySelector('[data-e2e=message-owner-name]');
                    if (!owner) return false;
                    const raw = owner.getAttribute('data-unique-id') || item.getAttribute('data-unique-id') || '';
                    let fromLink = '';
                    const link = owner.closest('a[href]') || owner.querySelector('a[href]');
                    try { if (link) fromLink = new URL(link.href, location.href).pathname.match(/^\/@([\w.]{1,64})\/?$/)?.[1] || ''; } catch {}
                    return (raw.replace(/^@/, '').toLowerCase() === wanted) || fromLink.toLowerCase() === wanted;
                });
                if (!row) return 'comment-not-visible';
                const owner = row.querySelector('[data-e2e=message-owner-name]');
                if (!owner) return 'comment-not-visible';
                const link = owner.closest('a[href]') || owner.querySelector('a[href]');
                if (link) link.addEventListener('click', event => event.preventDefault(), {once:true});
                const button = owner.closest('button,[role=button]') || owner;
                button.dispatchEvent(new MouseEvent('click', {bubbles:true, cancelable:true, view:window}));
                return 'opened';
            })()";
            var opened = await core.ExecuteScriptAsync(openScript);
            if (opened != "\"opened\"") return opened == "\"comment-not-visible\""
                ? "Kommentar des Kontos nicht mehr sichtbar; nur protokolliert." : unavailable;
            await System.Threading.Tasks.Task.Delay(350);
            var durationScript = @"(() => {
                const visible = node => node.getClientRects().length > 0 && getComputedStyle(node).visibility === 'visible';
                const normalize = node => ((node.getAttribute('aria-label') || node.getAttribute('title') || node.innerText || node.textContent || '') + '')
                    .replace(/\s+/g, ' ').trim().toLowerCase();
                const items = Array.from(document.querySelectorAll('button,[role=menuitem],[role=button],[data-e2e*=""mute"" i],[data-e2e*=""stumm"" i]')).filter(visible);
                const wanted = " + json.Serialize(candidate.MuteDurationSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture)) + @";
                const durationMatch = text => {
                    if (wanted === '0') return /(?:this|current|whole|entire|dieses|gesamte)\s+(?:live|livestream)|(?:live|livestream)\s+(?:session|stream|dauer)/i.test(text);
                    const match = text.match(/(\d+)\s*(seconds?|secs?|sekunden?|sek|s\b|minutes?|mins?|minuten?|min\b)/i);
                    if (!match) return false;
                    const number = parseInt(match[1], 10);
                    const seconds = /second|sec|sek|s\b/i.test(match[2]);
                    const expectedSeconds = wanted === '5' || wanted === '30';
                    const expected = wanted === '5' ? 5 : wanted === '30' ? 30 : wanted === '60' ? 1 : 5;
                    return seconds === expectedSeconds && number === expected;
                };
                const duration = items.filter(item => durationMatch(normalize(item)));
                if (duration.length === 1) { duration[0].click(); return 'duration-clicked'; }
                if (duration.length > 1) return 'ambiguous-duration';
                const mute = items.filter(item => /^(?:mute|mute user|mute account|stumm|stumm schalten|stummschalten|nutzer stummschalten|konto stummschalten)$/i.test(normalize(item)));
                if (mute.length === 1) { mute[0].click(); return 'mute-opened'; }
                if (mute.length > 1) return 'ambiguous-mute';
                return 'mute-option-missing';
            })()";
            var action = await core.ExecuteScriptAsync(durationScript);
            if (action == "\"duration-clicked\"")
                return "Stummschaltung über TikTok ausgelöst (" + DurationLabel(candidate.MuteDurationSeconds) + ").";
            if (action == "\"mute-opened\"")
            {
                await System.Threading.Tasks.Task.Delay(300);
                var selected = await core.ExecuteScriptAsync(durationScript);
                if (selected == "\"duration-clicked\"")
                    return "Stummschaltung über TikTok ausgelöst (" + DurationLabel(candidate.MuteDurationSeconds) + ").";
                return "TikTok-Mute-Menü geöffnet, aber die gewünschte Dauer war nicht eindeutig; keine weitere Aktion ausgeführt.";
            }
            return action == "\"ambiguous-duration\"" || action == "\"ambiguous-mute\""
                ? "Mehrere TikTok-Moderationsoptionen gefunden; aus Sicherheitsgründen nicht gestummschaltet."
                : unavailable;
        }
        catch (Exception error)
        {
            ErrorLog.Write("Spam-Schutz", "TikTok konnte den Nutzer nicht stummschalten.", error);
            return "TikTok-Stummschaltung fehlgeschlagen; im Fehlerlog protokolliert.";
        }
    }

    private static string DurationLabel(int seconds)
    {
        if (seconds == 0) return "dieses LIVE";
        if (seconds < 60) return seconds + " Sekunden";
        return seconds / 60 + " Minuten";
    }

    private bool VerifyHeaderActions()
    {
        var restart = Controls.Find("HeaderRestart", true)[0];
        var bell = Controls.Find("HeaderNotifications", true)[0];
        return restart.Parent == bell.Parent && restart.Top == bell.Top &&
            restart.Height == bell.Height && bell.Left - restart.Right >= 8 &&
            bell.Right <= bell.Parent.ClientSize.Width;
    }

    private bool VerifyLoginButton()
    {
        SetLoginStatus(null);
        if (login.Enabled) return false;
        SetLoginStatus(true);
        if (login.Enabled || login.Text != "Angemeldet") return false;
        SetLoginStatus(false);
        return login.Enabled && login.Text == "Bot-Konto anmelden";
    }

    private void SetLoginStatus(bool? signedIn)
    {
        login.Text = signedIn == true ? "Angemeldet" : signedIn == false ? "Bot-Konto anmelden" : "Status wird geprüft …";
        login.AccessibleName = signedIn == true ? "Bot-Konto angemeldet" : login.Text;
        login.Enabled = signedIn == false;
    }

    private async System.Threading.Tasks.Task<bool?> RefreshAccount()
    {
        var core = browser.CoreWebView2;
        if (checkingAccount || core == null) return null;
        checkingAccount = true;
        try
        {
            var cookies = await core.CookieManager.GetCookiesAsync("https://www.tiktok.com/");
            var signedIn = false;
            foreach (var cookie in cookies)
                if ((cookie.Name == "sessionid" || cookie.Name == "sessionid_ss") && !string.IsNullOrEmpty(cookie.Value) &&
                    (cookie.IsSession || cookie.Expires.ToUniversalTime() > DateTime.UtcNow))
                    signedIn = true;
            var result = await core.ExecuteScriptAsync(
                @"(() => {
                    if (location.origin !== 'https://www.tiktok.com') return null;
                    const link = document.querySelector('[data-e2e=""profile-icon""] a[href^=""/@""], a[data-e2e=""profile-icon""][href^=""/@""], a[data-e2e=""profile-link""][href^=""/@""]');
                    return link ? link.getAttribute('href').split(/[/?#]/)[1] : null;
                })()");
            if (IsDisposed) return null;
            var handle = Regex.Match(result, @"\A""(@[a-zA-Z0-9_.]{1,64})""\z");
            botHandle = handle.Success ? handle.Groups[1].Value : null;
            if (signedIn || botHandle != null)
            {
                SetLoginStatus(true);
                accountState.Text = "Bot-Konto angemeldet";
                account.Text = accountState.Text + (botHandle == null ? "" : " · " + botHandle);
                if (botHandle != null && configuredHandle != null && !string.Equals(botHandle, configuredHandle, StringComparison.OrdinalIgnoreCase))
                    account.Text += " · Gespeichertes Konto: " + configuredHandle;
                missingAccountLogged = false;
                return true;
            }
            else
            {
                SetLoginStatus(false);
                accountState.Text = "Bot-Konto nicht angemeldet";
                account.Text = configuredHandle == null ? accountState.Text :
                    "Bot-Konto: " + configuredHandle + " gespeichert · Anmeldung konnte nicht bestätigt werden";
                if (configuredHandle != null && !missingAccountLogged)
                {
                    WriteLog("Bot-Konto", "TikTok zeigte keinen Kontonamen zur Bestätigung der Anmeldung.");
                    missingAccountLogged = true;
                }
                return false;
            }
        }
        catch (InvalidOperationException error)
        {
            if (!IsDisposed)
            {
                SetLoginStatus(null);
                ErrorLog.Write("Bot-Konto", "TikTok-Sitzung konnte nicht geprüft werden.", error);
            }
        }
        finally { checkingAccount = false; }
        return null;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            gifts.Dispose();
            accountTimer.Dispose();
            liveTimer.Dispose();
        }
        base.Dispose(disposing);
    }

    private void Report(string message, string details)
    {
        status.Text = message;
        WriteLog(message, details);
    }

    private void WriteLog(string message, string details)
    {
        ErrorLog.Write("TikTok / Verbindung", message + " " + details);
    }
}
