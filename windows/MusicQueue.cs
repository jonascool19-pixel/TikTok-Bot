using System;
using System.Diagnostics;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using System.Windows.Media;
using System.Threading.Tasks;

internal sealed class MusicQueue : UserControl
{
    private readonly MediaPlayer player = new MediaPlayer();
    private readonly ListBox queue = new ListBox { Dock = DockStyle.Fill, AccessibleName = "Musikwarteschlange" };
    private readonly Label status = new Label { Dock = DockStyle.Bottom, Height = 28, Text = "Keine Wiedergabe" };
    private bool playing;
    private readonly ConnectionButton spotifyCheck = new ConnectionButton { Text = "Spotify prüfen", AutoSize = true };
    private readonly Label spotifyStatus = new Label { Dock = DockStyle.Bottom, Height = 27, Text = "Spotify Desktop" };
    private readonly ListBox requests = new ListBox { Dock = DockStyle.Fill, AccessibleName = "Musikwünsche" };
    private readonly CheckBox collect = new CheckBox { Text = "#Musikwunsch aus LIVE-Chat übernehmen", AutoSize = true };
    private readonly ComboBox wishSource = new ThemeComboBox { Width = 185, DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "Quelle für LIVE-Musikwünsche" };
    private readonly YouTubeMusicControl youtubeMusic;
    private readonly SpotifyQueueControl spotifyQueueControl;
    private readonly Queue<RemoteWish> remotePending = new Queue<RemoteWish>();
    private int wishSession;
    private bool processingRemote;
    private readonly CheckBox autoPlay = new CheckBox { Text = "Musikwünsche lokal automatisch abspielen", AutoSize = true };
    private readonly List<FileInfo> library = new List<FileInfo>();
    private readonly Action<bool> saved;
    private readonly string directory;
    private readonly string requestPath;
    private readonly string sourcePath;
    private readonly string volumePath;
    private readonly NumericUpDown volume = new NumericUpDown { Maximum = 100, Value = 35, Width = 55, AccessibleName = "Musiklautstärke" };
    private readonly Dictionary<string, Choice> choices = new Dictionary<string, Choice>(StringComparer.OrdinalIgnoreCase);
    private readonly TextBox prompt = new TextBox { Dock = DockStyle.Bottom, ReadOnly = true, Multiline = true, Height = 26, AccessibleName = "Nachricht für den LIVE-Chat" };
    private readonly Timer reminders = new Timer { Interval = 900000 };
    private readonly Func<bool> chatAvailable;
    private readonly MusicCommands commands;
    private string Hint { get { return "Du kannst dir Musik wünschen: " + commands.Wish + " Künstler – Titel"; } }
    internal bool RequestsEnabled { get { return collect.Checked; } }
    internal event Action<string> WishAdded;
    internal Func<string, Task<string>> SendChoice;

    internal MusicQueue(Func<bool> chatAvailable, string directory, Action<bool> saved, MusicCommands commands)
    {
        this.commands = commands;
        this.directory = directory;
        this.saved = saved;
        requestPath = Path.Combine(directory, "music-wish-list.json");
        sourcePath = Path.Combine(directory, "music-wish-source.txt");
        volumePath = Path.Combine(directory, "music-volume.txt");
        collect.Text = commands.Wish + " aus LIVE-Chat übernehmen";
        commands.Changed += delegate { collect.Text = commands.Wish + " aus LIVE-Chat übernehmen"; ResetChoices(); };
        this.chatAvailable = chatAvailable;
        youtubeMusic = new YouTubeMusicControl(directory) { Dock = DockStyle.Fill };
        wishSource.Items.AddRange(new object[] { "Lokale Dateien", "Spotify", "YouTube Music" });
        wishSource.SelectedIndex = 0;
        try
        {
            if (File.Exists(sourcePath))
            {
                var savedSource = File.ReadAllText(sourcePath).Trim();
                if (savedSource == "YouTube") savedSource = "YouTube Music";
                if (wishSource.Items.Contains(savedSource)) wishSource.SelectedItem = savedSource;
            }
            else
            {
                var legacy = Path.Combine(directory, "spotify-live-wishes.txt");
                bool wasSpotify;
                if (File.Exists(legacy) && bool.TryParse(File.ReadAllText(legacy), out wasSpotify) && wasSpotify)
                    wishSource.SelectedItem = "Spotify";
            }
        }
        catch (IOException error) { ErrorLog.Write("Musik", "Musikquelle konnte nicht geladen werden.", error); }
        catch (UnauthorizedAccessException error) { ErrorLog.Write("Musik", "Musikquelle konnte nicht geladen werden.", error); }
        wishSource.SelectionChangeCommitted += delegate
        {
            ResetChoices();
            ChatReplies.Persist(sourcePath, (string)wishSource.SelectedItem, saved);
        };
        spotifyQueueControl = new SpotifyQueueControl(directory, saved) { Dock = DockStyle.Fill };
        var tools = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(6) };
        AddButton(tools, "Dateien hinzufügen", AddFiles);
        AddButton(tools, "Abspielen", delegate { if (!playing) Next(); });
        AddButton(tools, "Überspringen", Next);
        AddButton(tools, "Stopp", Stop);
        AddButton(tools, "Auswahl entfernen", delegate
        {
            if (queue.SelectedIndex >= 0) queue.Items.RemoveAt(queue.SelectedIndex);
        });
        try
        {
            int value;
            if (File.Exists(volumePath) && int.TryParse(File.ReadAllText(volumePath), out value) && value >= 0 && value <= 100)
                volume.Value = value;
        }
        catch (IOException error) { ErrorLog.Write("Musik", "Lautstärke konnte nicht geladen werden.", error); }
        catch (UnauthorizedAccessException error) { ErrorLog.Write("Musik", "Lautstärke konnte nicht geladen werden.", error); }
        LoadRequests();
        tools.Controls.Add(new Label { Text = "Lautstärke %", AutoSize = true });
        tools.Controls.Add(volume);
        player.Volume = (double)volume.Value / 100;
        volume.ValueChanged += delegate
        {
            player.Volume = (double)volume.Value / 100;
            ChatReplies.Persist(volumePath, ((int)volume.Value).ToString(), saved);
        };
        player.MediaEnded += delegate { if (playing) Next(); };
        player.MediaFailed += (sender, error) =>
        {
            if (!playing) return;
            Stop();
            status.Text = "Datei konnte nicht abgespielt werden. Wähle Abspielen für den nächsten Titel.";
            ErrorLog.Write("Musik", "Lokale Datei konnte nicht abgespielt werden.", error.ErrorException);
        };
        queue.DisplayMember = "Name";
        var spotify = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, Padding = new Padding(6) };
        spotify.Controls.Add(spotifyCheck);
        spotifyCheck.Click += delegate { ControlSpotify(spotify, "Status"); };
        AddButton(spotify, "Spotify: Wiedergabe / Pause", () => ControlSpotify(spotify, "Toggle"));
        AddButton(spotify, "Vorheriger Titel", () => ControlSpotify(spotify, "Previous"));
        AddButton(spotify, "Nächster Titel", () => ControlSpotify(spotify, "Next"));
        var searchTools = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(6) };
        var query = new TextBox { Width = 220, MaxLength = 150, AccessibleName = "Titel oder Interpret" };
        searchTools.Controls.Add(query);
        AddButton(searchTools, "Auf Spotify suchen", () => Search(query.Text));
        AddButton(searchTools, "Wunsch im Bot speichern", delegate
        {
            if (!AddWish(query.Text)) return;
            query.Clear();
            query.Focus();
        });
        query.KeyDown += (sender, args) =>
        {
            if (args.KeyCode != Keys.Enter) return;
            args.SuppressKeyPress = true;
            if (AddWish(query.Text)) query.Clear();
        };
        AddButton(searchTools, "Wunsch öffnen", () => Search(requests.SelectedItem as string));
        AddButton(searchTools, "Wunsch entfernen", () => RemoveWish(requests.SelectedItem as string));
        AddButton(searchTools, "Chattext kopieren", delegate { if (prompt.Text.Length > 0) Clipboard.SetText(prompt.Text); });
        requests.DoubleClick += delegate { Search(requests.SelectedItem as string); };
        var sources = new AppTabs();
        var local = new TabPage("Lokale Dateien");
        local.Controls.AddRange(new Control[] { queue, status, tools });
        var remote = new TabPage("Spotify und Musikwünsche");
        remote.Controls.AddRange(new Control[] { requests, searchTools, spotify, spotifyStatus });
        var youtubeMusicTab = new TabPage("YouTube Music");
        youtubeMusicTab.Controls.Add(youtubeMusic);
        var spotifyQueue = new TabPage("Spotify-Warteschlange");
        spotifyQueue.Controls.Add(spotifyQueueControl);
        AddButton(searchTools, "Wunsch in Spotify-Warteschlange", async delegate
        {
            var title = requests.SelectedItem as string;
            if (title == null) return;
            sources.SelectedTab = spotifyQueue;
            var uri = SpotifyQueueControl.TrackUri(title);
            if (uri != null) await spotifyQueueControl.Enqueue(uri);
            else await spotifyQueueControl.ShowSearch(title);
        });
        sources.AddPages(local, remote, spotifyQueue, youtubeMusicTab,
            DesktopTab("Apple Music", "AppleMusic"), DesktopTab("Deezer", "Deezer"), DesktopTab("Amazon Music", "AmazonMusic"));
        var wishOptions = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(6) };
        wishOptions.Controls.AddRange(new Control[] { collect, new Label { Text = "Musikquelle", AutoSize = true }, wishSource, autoPlay });
        Controls.AddRange(new Control[] { sources, prompt, wishOptions });
        prompt.TextChanged += delegate { prompt.Height = Math.Max(26, Math.Min(4, prompt.Lines.Length) * Font.Height + 8); };
        collect.CheckedChanged += delegate
        {
            ResetChoices();
            reminders.Enabled = collect.Checked;
        };
        reminders.Tick += delegate { if (this.chatAvailable() && !choices.Values.Any(c => c.Expires > DateTime.UtcNow)) prompt.Text = Hint; };
    }

    internal void BindSettings(Action<string, CheckBox> bind)
    {
        bind("collect-music-requests", collect);
        bind("autoplay-music-requests", autoPlay);
    }

    internal void PersistSettings()
    {
        ChatReplies.Persist(Path.Combine(directory, "collect-music-requests.txt"), collect.Checked.ToString(), saved);
        ChatReplies.Persist(Path.Combine(directory, "autoplay-music-requests.txt"), autoPlay.Checked.ToString(), saved);
        ChatReplies.Persist(sourcePath, wishSource.SelectedItem as string ?? "Lokale Dateien", saved);
        ChatReplies.Persist(volumePath, ((int)volume.Value).ToString(), saved);
        PersistRequests();
    }

    private void LoadRequests()
    {
        try
        {
            if (!File.Exists(requestPath)) return;
            var stored = new System.Web.Script.Serialization.JavaScriptSerializer().Deserialize<string[]>(File.ReadAllText(requestPath));
            if (stored == null) throw new InvalidDataException();
            foreach (var title in stored.Where(item => !string.IsNullOrWhiteSpace(item)).Select(item => item.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Take(100))
                requests.Items.Add(title);
        }
        catch (Exception error) { ErrorLog.Write("Musik", "Gespeicherte Musikwünsche konnten nicht geladen werden.", error); }
    }

    private void PersistRequests()
    {
        ChatReplies.Persist(requestPath,
            new System.Web.Script.Serialization.JavaScriptSerializer().Serialize(requests.Items.Cast<string>().ToArray()),
            saved);
    }

    internal async Task<bool> ConsiderRequest(string handle, string name, string message)
    {
        if (!collect.Checked) return commands.IsCommand(message);
        var handleKey = string.IsNullOrEmpty(handle) ? "" : "@" + handle;
        var nameKey = string.IsNullOrWhiteSpace(name) ? "" : "name:" + name.Trim();
        var selection = MusicCommands.Selection(message, commands.Answer);
        if (selection.Success)
        {

            var key = handleKey.Length > 0 ? handleKey : nameKey;
            Choice choice;
            if (choices.TryGetValue(key, out choice) && choice.Expires > DateTime.UtcNow)
            {
                var index = selection.Groups[1].Value[0] - '1';
                if (index < (choice.Remote != null ? choice.Remote.Length : choice.Tracks.Length))
                {
                    choices.Remove(key);
                    if (choice.Remote != null) QueueRemote(handle, nameKey, choice.Remote[index].Id, choice.Remote[index]);
                    else QueueRequest(choice.Tracks[index]);
                }
                return true;
            }
            return true;
        }
        var match = MusicCommands.Match(message, MusicCommands.WishPattern(commands.Wish) + @"\s+(.{2,150})\z");
        if (!match.Success) return commands.IsCommand(message);
        var title = match.Groups[1].Value.Trim();
        if (title.Length < 2) return true;
        if (AddWish(title, false) == false && requests.Items.Count >= 100) return true;
        var source = wishSource.SelectedItem as string;
        if (source != "Lokale Dateien")
        {
            choices.Remove(handleKey.Length > 0 ? handleKey : nameKey);
            QueueRemote(handle, nameKey, title);
            return true;
        }
        var terms = Regex.Split(title.ToLowerInvariant(), @"[^\p{L}\p{N}]+").Where(s => s.Length > 0).ToArray();
        if (terms.Length == 0) return true;
        var tracks = library.Where(file => File.Exists(file.FullName) &&
            terms.All(term => Path.GetFileNameWithoutExtension(file.Name).IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0))
            .OrderBy(file => file.Name, StringComparer.OrdinalIgnoreCase).Take(3).ToArray();
        choices.Remove(handleKey.Length > 0 ? handleKey : nameKey);
        foreach (var expired in choices.Where(pair => pair.Value.Expires <= DateTime.UtcNow).Select(pair => pair.Key).ToArray())
            choices.Remove(expired);
        if (tracks.Length == 1) QueueRequest(tracks[0]);
        else if (tracks.Length > 1)
        {
            var options = tracks.Select(file => new MusicMatch(null, Path.GetFileNameWithoutExtension(file.Name))).ToArray();
            await OfferChoice(handle, nameKey, options, wishSession, tracks);
        }
        else prompt.Text = "Kein lokaler Treffer für „" + title + "“.";
        return true;
    }

    internal void ResetChoices()
    {
        choices.Clear();
        remotePending.Clear();
        wishSession++;
        prompt.Text = collect.Checked ? Hint : "";
    }



    private sealed class RemoteWish
    {
        internal string Source, Handle, NameKey, Query;
        internal MusicMatch Selected;
    }

    private async void QueueRemote(string handle, string nameKey, string query, MusicMatch selected = null)
    {
        if (remotePending.Count >= 20) { prompt.Text = "Musikwunschliste ausgelastet. Bitte warte kurz."; return; }
        remotePending.Enqueue(new RemoteWish { Source = (string)wishSource.SelectedItem, Handle = handle, NameKey = nameKey, Query = query, Selected = selected });
        if (processingRemote) return;
        processingRemote = true;
        try
        {
            while (remotePending.Count > 0 && !IsDisposed)
            {
                var wish = remotePending.Dequeue();
                var session = wishSession;
                if (!chatAvailable()) continue;
                var source = wish.Source;
                var id = wish.Selected == null
                    ? (source == "Spotify" ? SpotifyQueueControl.TrackUri(wish.Query) :
                        wish.Query.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? YouTubeMusicControl.VideoId(wish.Query) : null)
                    : wish.Selected.Id;
                if (id == null)
                {
                    MusicMatch[] tracks;
                    if (source == "Spotify")
                    {
                        var matches = await spotifyQueueControl.Search(wish.Query);
                        tracks = matches == null ? null : matches.Take(3).Select(track => new MusicMatch(track.Uri, track.ToString())).ToArray();
                    }
                    else tracks = await youtubeMusic.Search(wish.Query);
                    if (!WishIsCurrent(session)) continue;
                    if (tracks == null || tracks.Length == 0)
                    {
                        prompt.Text = tracks == null ? source + "-Suche derzeit nicht verfügbar." : "Keine Treffer auf " + source + ".";
                        continue;
                    }
                    if (tracks.Length > 1)
                    {
                        await OfferChoice(wish.Handle, wish.NameKey, tracks, session);
                        continue;
                    }
                    id = tracks[0].Id;
                }
                if (!WishIsCurrent(session)) continue;
                var added = source == "YouTube Music" ? await youtubeMusic.QueueLiveWish(id) : await spotifyQueueControl.Enqueue(id);
                if (WishIsCurrent(session))
                    prompt.Text = added ? "Titel in die Warteschlange von " + source + " aufgenommen."
                        : "Titel konnte nicht eingereiht werden. Prüfe die Verbindung zu " + source + ".";
            }
        }
        finally { processingRemote = false; }
    }

    private bool WishIsCurrent(int session)
    {
        return !IsDisposed && session == wishSession && chatAvailable();
    }

    private async Task OfferChoice(string handle, string nameKey, MusicMatch[] options, int session, FileInfo[] localTracks = null)
    {
        foreach (var expired in choices.Where(pair => pair.Value.Expires <= DateTime.UtcNow).Select(pair => pair.Key).ToArray())
            choices.Remove(expired);
        if (choices.Count >= 100) { prompt.Text = "Zu viele offene Musikwünsche."; return; }
        var key = string.IsNullOrEmpty(handle) ? nameKey : "@" + handle;
        if (key.Length == 0) { prompt.Text = "TikTok hat keinen Absender für diesen Musikwunsch angezeigt."; return; }
        choices[key] = new Choice { Remote = localTracks == null ? options : null, Tracks = localTracks, Expires = DateTime.UtcNow.AddMinutes(3) };
        var addressee = string.IsNullOrEmpty(handle) ? nameKey.Substring(5) : "@" + handle;
        var header = string.IsNullOrEmpty(handle) ? LimitChatText(addressee, 42) : addressee;
        var optionPrefix = commands.Answer + " ";
        if (150 - header.Length - options.Length * (optionPrefix.Length + 7) < options.Length * 8)
        {
            header += " " + commands.Answer;
            optionPrefix = "";
        }
        var max = (150 - header.Length - options.Length * (optionPrefix.Length + 7)) / options.Length;
        var lines = options.Select((item, index) =>
            optionPrefix + (index + 1) + " = " + LimitChatText(Regex.Replace(item.Title, @"\s+", " ").Trim(), max)).ToArray();
        var question = header + Environment.NewLine + string.Join(Environment.NewLine, lines);
        prompt.Text = question;
        if (SendChoice == null) return;
        var delivery = await SendChoice(header + " | " + string.Join(" | ", lines));
        if (WishIsCurrent(session) && prompt.Text == question && delivery != null) spotifyStatus.Text = delivery;
    }

    private static string LimitChatText(string text, int max)
    {
        if (text.Length <= max) return text;
        return text.Substring(0, max - (char.IsHighSurrogate(text[max - 2]) ? 2 : 1)) + "…";
    }

    private bool AddWish(string text, bool manual = true, Label feedback = null)
    {
        var message = feedback ?? spotifyStatus;
        var title = text.Trim();
        if (title.Length < 2)
        {
            if (manual) message.Text = "Gib einen Titel oder Künstler ein.";
            return false;
        }
        if (requests.Items.Cast<string>().Any(existing => string.Equals(existing, title, StringComparison.OrdinalIgnoreCase)))
        {
            if (manual) message.Text = "Dieser Wunsch steht bereits in der Liste.";
            return false;
        }
        if (requests.Items.Count >= 100)
        {
            if (manual) message.Text = "Die Wunschliste ist voll.";
            return false;
        }
        var index = requests.Items.Add(title);
        PersistRequests();
        if (WishAdded != null) WishAdded(title);
        if (manual)
        {
            requests.SelectedIndex = index;
            message.Text = "Wunsch in der Bot-Liste gespeichert.";
        }
        return true;
    }

    private bool RemoveWish(string title)
    {
        if (title == null) return false;
        requests.Items.Remove(title);
        PersistRequests();
        return true;
    }

    private void QueueRequest(FileInfo file)
    {
        if (queue.Items.Count < 100) queue.Items.Add(file);
        if (autoPlay.Checked && !playing) Next();
    }

    private sealed class Choice
    {
        internal FileInfo[] Tracks;
        internal MusicMatch[] Remote;
        internal DateTime Expires;
    }

    internal static async Task<bool> VerifyChoices(string directory)
    {
        using (var settings = new MusicCommands(directory, delegate { }))
        using (var music = new MusicQueue(() => true, directory, delegate { }, settings))
        {
            music.collect.Checked = true;
            var first = new FileInfo(Path.Combine(directory, "A.mp3"));
            var second = new FileInfo(Path.Combine(directory, "B.mp3"));
            var until = DateTime.UtcNow.AddMinutes(1);
            music.choices["@erste"] = new Choice { Tracks = new[] { first }, Expires = until };
            music.choices["@zweite"] = new Choice { Tracks = new[] { second }, Expires = until };
            music.choices["name:Anzeigename"] = new Choice { Tracks = new[] { second }, Expires = until };
            if (!await music.ConsiderRequest("erste", "Anzeigename", "#Antowrt 1") ||
                !await music.ConsiderRequest("dritte", "Anzeigename", "#Antwort 1") ||
                !await music.ConsiderRequest("zweite", "Anzeigename", "#Antwort 3") ||
                music.queue.Items.Count != 0 || music.choices.Count != 3) return false;
            return await music.ConsiderRequest("zweite", "Anzeigename", "#antwort 1") &&
                await music.ConsiderRequest("erste", "Anzeigename", "#Antwort 1") &&
                music.choices.Count == 1 && music.queue.Items.Count == 2 &&
                ReferenceEquals(music.queue.Items[0], second) && ReferenceEquals(music.queue.Items[1], first);
        }
    }

    internal static bool VerifySettingsPersistence(string directory)
    {
        Action<string, CheckBox> bind = (name, field) =>
        {
            var path = Path.Combine(directory, name + ".txt");
            bool value;
            if (File.Exists(path) && bool.TryParse(File.ReadAllText(path), out value)) field.Checked = value;
            field.CheckedChanged += delegate { ChatReplies.Persist(path, field.Checked.ToString(), delegate { }); };
        };
        using (var commands = new MusicCommands(directory, delegate { }))
        {
            using (var first = new MusicQueue(() => true, directory, delegate { }, commands))
            {
                first.BindSettings(bind);
                first.collect.Checked = true;
                first.autoPlay.Checked = true;
                first.wishSource.SelectedItem = "YouTube Music";
                first.volume.Value = 41;
                first.AddWish("Einstellungstest", false);
                first.PersistSettings();
            }
            using (var reopened = new MusicQueue(() => true, directory, delegate { }, commands))
            {
                reopened.BindSettings(bind);
                return reopened.collect.Checked && reopened.autoPlay.Checked &&
                    (string)reopened.wishSource.SelectedItem == "YouTube Music" && reopened.volume.Value == 41 &&
                    reopened.requests.Items.Contains("Einstellungstest");
            }
        }
    }

    private void Search(string title)
    {
        if (string.IsNullOrWhiteSpace(title)) return;
        try
        {
            var url = "spotify:search:" + Uri.EscapeDataString(title.Trim());
            using (var window = Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })) { }
            spotifyStatus.Text = "Suche an Spotify Desktop übergeben.";
        }
        catch (System.ComponentModel.Win32Exception error)
        {
            spotifyStatus.Text = "Spotify Desktop konnte nicht geöffnet werden. Prüfe die Installation.";
            ErrorLog.Write("Spotify", spotifyStatus.Text, error);
        }
    }

    private void ControlSpotify(Control buttons, string action) { ControlDesktop(buttons, "Spotify", "Spotify", spotifyStatus, action); }

    private TabPage DesktopTab(string name, string provider)
    {
        var tab = new TabPage(name);
        var bar = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(8) };
        var feedback = new Label { Dock = DockStyle.Top, Height = 40, Text = "Starte " + name + " und spiele dort einen Titel an." };
        AddButton(bar, "Desktop-App prüfen", () => ControlDesktop(bar, name, provider, feedback, "Status"));
        AddButton(bar, "Wiedergabe / Pause", () => ControlDesktop(bar, name, provider, feedback, "Toggle"));
        AddButton(bar, "Vorheriger Titel", () => ControlDesktop(bar, name, provider, feedback, "Previous"));
        AddButton(bar, "Nächster Titel", () => ControlDesktop(bar, name, provider, feedback, "Next"));
        var note = new Label { Dock = DockStyle.Top, Height = 45, Text = "Warteschlange und Titelsuche steuerst du in " + name + "." };
        tab.Controls.AddRange(new Control[] { note, feedback, bar });
        return tab;
    }

    private async void ControlDesktop(Control buttons, string name, string provider, Label feedback, string action)
    {
        buttons.Enabled = false;
        try
        {
            var script = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "SpotifyControl.ps1");
            var shell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
            var result = await Task.Run(() =>
            {
                using (var process = Process.Start(new ProcessStartInfo(shell, "-NoProfile -NonInteractive -File \"" + script + "\" -Action " + action + " -Provider " + provider)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true
                }))
                {
                    if (process.WaitForExit(8000)) return process.ExitCode;
                    process.Kill();
                    return 4;
                }
            });
            if (IsDisposed) return;
            if (provider == "Spotify") spotifyCheck.SetConnected(result == 0 || (result == 3 && action != "Status"), "Spotify prüfen", "Spotify verbunden");
            switch (result)
            {
                case 0: feedback.Text = action == "Status" ? name + " Desktop verbunden." : name + " hat den Befehl angenommen."; break;
                case 2: feedback.Text = "Starte " + name + " und spiele dort einen Titel an."; break;
                case 3: feedback.Text = name + " unterstützt diesen Befehl für den aktuellen Titel nicht."; break;
                default: feedback.Text = "Windows-Mediensteuerung nicht verfügbar."; break;
            }
            if (result != 0) ErrorLog.Write(name, feedback.Text + " (Status " + result + ")");
        }
        catch (System.ComponentModel.Win32Exception error)
        {
            if (!IsDisposed)
            {
                feedback.Text = "Windows-Mediensteuerung nicht verfügbar.";
                if (provider == "Spotify") spotifyCheck.SetConnected(false, "Spotify prüfen", "Spotify verbunden");
            }
            ErrorLog.Write(name, "Windows-Mediensteuerung konnte nicht gestartet werden.", error);
        }
        finally { if (!IsDisposed) buttons.Enabled = true; }
    }

    private static void AddButton(Control tools, string caption, Action action)
    {
        var button = new Button { Text = caption, AutoSize = true };
        button.Click += delegate { action(); };
        tools.Controls.Add(button);
    }

    private void AddFiles()
    {
        using (var picker = new OpenFileDialog { Multiselect = true, Filter = "Audio|*.mp3;*.wav;*.wma;*.m4a;*.aac" })
        {
            if (picker.ShowDialog(this) != DialogResult.OK) return;
            foreach (var path in picker.FileNames)
            {
                var file = new FileInfo(path);
                if (!library.Any(item => string.Equals(item.FullName, file.FullName, StringComparison.OrdinalIgnoreCase))) library.Add(file);
                queue.Items.Add(file);
            }
        }
    }

    private void Next()
    {
        Stop();
        if (queue.Items.Count == 0) return;
        var track = (FileInfo)queue.Items[0];
        queue.Items.RemoveAt(0);
        if (!track.Exists)
        {
            status.Text = "Datei nicht gefunden: " + track.Name;
            ErrorLog.Write("Musik", "Lokale Audiodatei wurde nicht gefunden.");
            return;
        }
        player.Open(new Uri(track.FullName));
        player.Play();
        playing = true;
        status.Text = "Läuft: " + track.Name;
    }

    private void Stop()
    {
        playing = false;
        player.Close();
        status.Text = "Keine Wiedergabe";
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { player.Close(); reminders.Dispose(); }
        base.Dispose(disposing);
    }
}
