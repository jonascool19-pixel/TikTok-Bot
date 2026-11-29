using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using System.Windows.Forms;

internal sealed class SpamProtection : UserControl
{
    private readonly RadioButton observeMode = new RadioButton { Text = "Nur beobachten", AutoSize = true, Checked = true };
    private readonly RadioButton muteMode = new RadioButton { Text = "Spam automatisch stummschalten", AutoSize = true };
    private readonly NumericUpDown repeatCount = new NumericUpDown { Minimum = 2, Maximum = 20, Value = 3, Width = 65, AccessibleName = "Wiederholungen bis Spam" };
    private readonly NumericUpDown windowSeconds = new NumericUpDown { Minimum = 1, Maximum = 300, Value = 10, Width = 75, AccessibleName = "Spam-Zeitfenster in Sekunden" };
    private readonly ComboBox muteDuration = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 150, AccessibleName = "Stummschaltdauer" };
    private readonly TextBox keyword = new TextBox { Width = 180, MaxLength = 100, AccessibleName = "Spam-Schlüsselwort" };
    private readonly ListBox keywords = new ListBox { Width = 220, Height = 80, AccessibleName = "Eigene Spam-Wörter" };
    private readonly TextBox excludedHandle = new TextBox { Width = 180, MaxLength = 64, AccessibleName = "Ausgenommenes Konto" };
    private readonly ListBox exclusions = new ListBox { Width = 220, Height = 80, AccessibleName = "Ausgenommene Konten, zum Beispiel Mods" };
    private readonly ListBox history = new ListBox { Dock = DockStyle.Fill, AccessibleName = "Spam-Schutz-Ereignisse" };
    private readonly Label status = new Label { Dock = DockStyle.Bottom, Height = 26 };
    private readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = 131072 };
    private readonly string settingsPath;
    private readonly string historyPath;
    private readonly Action<bool> saved;
    private readonly Dictionary<string, List<MessageSample>> recent = new Dictionary<string, List<MessageSample>>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> alerted = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
    private Settings settings = new Settings();
    private bool loading;

    internal event Action ModeChanged;
    internal event Action<string> SpamDetected;
    internal bool AutoMuteEnabled { get { return muteMode.Checked; } }
    internal bool ObserveOnly { get { return observeMode.Checked; } }

    internal SpamProtection(string directory, Action<bool> saved)
    {
        this.saved = saved;
        settingsPath = Path.Combine(directory, "spam-protection.json");
        historyPath = Path.Combine(directory, "spam-events.json");
        LoadSettings();
        LoadHistory();

        var title = new Label { Dock = DockStyle.Top, Height = 38, Font = AppTheme.HeadingFont, Text = "Spam-Schutz für den LIVE-Chat" };
        var help = new Label
        {
            Dock = DockStyle.Top,
            Height = 60,
            Text = "Standardmäßig beobachtet der Bot nur. Er erkennt gleiche oder fast gleiche Nachrichten eines Kontos im Zeitfenster. Eigene Spam-Wörter senken die nötige Wiederholungszahl um eins, lösen allein aber keine Stummschaltung aus. Automatisches Stummschalten funktioniert nur, wenn das Bot-Konto im LIVE Moderatorrechte hat. Ausnahmen sind zum Beispiel deine Mods."
        };

        var modes = new GroupBox { Text = "Aktion", Dock = DockStyle.Top, Height = 58, Padding = new Padding(8, 4, 8, 4) };
        var modeRow = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = false, WrapContents = false };
        modeRow.Controls.AddRange(new Control[] { observeMode, muteMode });
        modes.Controls.Add(modeRow);

        var thresholds = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(0, 4, 0, 6) };
        thresholds.Controls.AddRange(new Control[] {
            new Label { Text = "Gleiche Nachrichten", AutoSize = true, Margin = new Padding(3, 7, 3, 0) }, repeatCount,
            new Label { Text = "innerhalb von Sekunden", AutoSize = true, Margin = new Padding(8, 7, 3, 0) }, windowSeconds,
            new Label { Text = "Stummschaltdauer", AutoSize = true, Margin = new Padding(8, 7, 3, 0) }, muteDuration
        });
        var wordRow = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(0, 4, 0, 4) };
        wordRow.Controls.AddRange(new Control[] { new Label { Text = "Spam-Wort oder Phrase", AutoSize = true, Margin = new Padding(3, 7, 3, 0) }, keyword });
        AddButton(wordRow, "Wort hinzufügen", AddKeyword);
        AddButton(wordRow, "Wort entfernen", RemoveKeyword);

        var exclusionRow = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(0, 4, 0, 8) };
        exclusionRow.Controls.AddRange(new Control[] { new Label { Text = "Ausnahme @Name", AutoSize = true, Margin = new Padding(3, 7, 3, 0) }, excludedHandle });
        AddButton(exclusionRow, "Ausnahme hinzufügen", AddExclusion);
        AddButton(exclusionRow, "Ausnahme entfernen", RemoveExclusion);

        var lists = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = true };
        var keywordPanel = new Panel { Width = 250, Height = 108 };
        keywordPanel.Controls.Add(keywords);
        keywordPanel.Controls.Add(new Label { Text = "Spam-Wörter", Dock = DockStyle.Top, Height = 24 });
        keywords.Dock = DockStyle.Bottom;
        var exclusionPanel = new Panel { Width = 250, Height = 108 };
        exclusionPanel.Controls.Add(exclusions);
        exclusionPanel.Controls.Add(new Label { Text = "Ausnahmen", Dock = DockStyle.Top, Height = 24 });
        exclusions.Dock = DockStyle.Bottom;
        lists.Controls.AddRange(new Control[] { keywordPanel, exclusionPanel });

        var historyTools = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(0, 8, 0, 4) };
        historyTools.Controls.Add(new Label { Text = "Erkannte Spam-Fälle und Moderationsversuche", AutoSize = true, Margin = new Padding(3, 7, 8, 0) });
        AddButton(historyTools, "Protokoll löschen", ClearHistory);

        Controls.AddRange(new Control[] { history, status, historyTools, lists, exclusionRow, wordRow, thresholds, modes, help, title });
        observeMode.Checked = !settings.AutoMute;
        muteMode.Checked = settings.AutoMute;
        repeatCount.Value = Math.Max(repeatCount.Minimum, Math.Min(repeatCount.Maximum, settings.RepeatCount));
        windowSeconds.Value = Math.Max(windowSeconds.Minimum, Math.Min(windowSeconds.Maximum, settings.WindowSeconds));
        muteDuration.Items.AddRange(new object[] { DurationItem(5), DurationItem(30), DurationItem(60), DurationItem(300), DurationItem(0) });
        muteDuration.SelectedItem = muteDuration.Items.Cast<DurationChoice>().First(choice => choice.Seconds == settings.MuteDurationSeconds);
        RefreshLists();
        loading = false;

        observeMode.CheckedChanged += SettingsChanged;
        muteMode.CheckedChanged += SettingsChanged;
        repeatCount.ValueChanged += SettingsChanged;
        windowSeconds.ValueChanged += SettingsChanged;
        muteDuration.SelectedIndexChanged += SettingsChanged;
        keywords.SelectedIndexChanged += delegate { keyword.Text = keywords.SelectedItem as string ?? ""; };
        exclusions.SelectedIndexChanged += delegate { excludedHandle.Text = exclusions.SelectedItem as string ?? ""; };
        status.Text = "Einstellung gespeichert. Neue Fälle erscheinen hier.";
        loading = false;
    }

    internal SpamCandidate Evaluate(string handle, string name, string message, DateTime now)
    {
        var normalizedHandle = NormalizeHandle(handle);
        if (normalizedHandle.Length == 0 || string.IsNullOrWhiteSpace(message)) return null;
        if (settings.ExcludedHandles.Contains(normalizedHandle, StringComparer.OrdinalIgnoreCase)) return null;
        var text = NormalizeMessage(message);
        if (text.Length == 0) return null;

        List<MessageSample> messages;
        if (!recent.TryGetValue(normalizedHandle, out messages))
        {
            if (recent.Count >= 500)
            {
                var oldest = recent.OrderBy(pair => pair.Value.Count == 0 ? DateTime.MinValue : pair.Value[pair.Value.Count - 1].At).First().Key;
                recent.Remove(oldest);
                alerted.Remove(oldest);
            }
            messages = new List<MessageSample>();
            recent[normalizedHandle] = messages;
        }

        var cutoff = now.AddSeconds(-settings.WindowSeconds);
        messages.RemoveAll(item => item.At < cutoff);
        messages.Add(new MessageSample { Text = text, At = now });
        if (messages.Count > 40) messages.RemoveRange(0, messages.Count - 40);

        var keywordHit = settings.Keywords.Any(term => ContainsTerm(text, NormalizeMessage(term)));
        var needed = keywordHit ? Math.Max(2, settings.RepeatCount - 1) : settings.RepeatCount;
        var matches = messages.Count(item => Similar(text, item.Text));
        if (matches < needed) return null;

        DateTime last;
        if (alerted.TryGetValue(normalizedHandle, out last) && now - last < TimeSpan.FromSeconds(Math.Max(20, settings.WindowSeconds * 2))) return null;
        alerted[normalizedHandle] = now;
        var candidate = new SpamCandidate
        {
            Handle = normalizedHandle,
            Name = string.IsNullOrWhiteSpace(name) ? normalizedHandle : name.Trim(),
            Sample = message.Trim().Length > 120 ? message.Trim().Substring(0, 120) : message.Trim(),
            Count = matches,
            WindowSeconds = settings.WindowSeconds,
            MuteDurationSeconds = settings.MuteDurationSeconds,
            KeywordTriggered = keywordHit
        };
        AddHistory("Verdacht", candidate, "Beobachtung" );
        if (SpamDetected != null) SpamDetected("Spam-Verdacht bei @" + candidate.Handle + " (" + matches + " Nachrichten / " + settings.WindowSeconds + " s)");
        return candidate;
    }

    internal void RecordMuteResult(SpamCandidate candidate, string result)
    {
        if (candidate == null) return;
        AddHistory("Auto-Stumm", candidate, result ?? "Nicht bestätigt");
    }

    internal static string NormalizeHandle(string value)
    {
        return (value ?? "").Trim().TrimStart('@').ToLowerInvariant();
    }

    internal static string NormalizeMessage(string value)
    {
        var text = value ?? "";
        try { text = text.Normalize(NormalizationForm.FormKC); }
        catch (ArgumentException) { }
        text = text.Replace("\u200B", "").Replace("\uFEFF", "").ToLowerInvariant();
        var builder = new StringBuilder(text.Length);
        foreach (var c in text)
            builder.Append(char.IsLetterOrDigit(c) || c == '_' ? c : ' ');
        return Regex.Replace(builder.ToString(), @"\s+", " ").Trim();
    }

    internal static bool Similar(string first, string second)
    {
        if (first == second) return true;
        if (first.Length < 8 || second.Length < 8) return false;
        if (Math.Abs(first.Length - second.Length) > Math.Max(2, Math.Max(first.Length, second.Length) / 10)) return false;
        if (first.Length > 160 || second.Length > 160) return false;
        var previous = new int[second.Length + 1];
        var current = new int[second.Length + 1];
        for (var j = 0; j <= second.Length; j++) previous[j] = j;
        for (var i = 1; i <= first.Length; i++)
        {
            current[0] = i;
            var rowMinimum = current[0];
            for (var j = 1; j <= second.Length; j++)
            {
                var cost = first[i - 1] == second[j - 1] ? 0 : 1;
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + cost);
                rowMinimum = Math.Min(rowMinimum, current[j]);
            }
            if (rowMinimum > 3) return false;
            var swap = previous; previous = current; current = swap;
        }
        return previous[second.Length] <= Math.Min(3, Math.Max(1, Math.Max(first.Length, second.Length) / 12));
    }

    internal static bool VerifyDetection()
    {
        var now = DateTime.UtcNow;
        var settings = new Settings { RepeatCount = 3, WindowSeconds = 10, Keywords = new List<string> { "spam phrase" }, ExcludedHandles = new List<string> { "moduser" } };
        var detector = new Detector(settings);
        return detector.Check("viewer", "same hello", now) == 0 &&
            detector.Check("viewer", "same hello!", now.AddSeconds(2)) == 0 &&
            detector.Check("viewer", "same hello", now.AddSeconds(4)) == 3 &&
            detector.Check("viewer2", "SPAM PHRASE", now) == 0 &&
            detector.Check("viewer2", "spam phrase!", now.AddSeconds(2)) == 2 &&
            detector.Check("moduser", "same hello", now) == 0;
    }

    private void LoadSettings()
    {
        loading = true;
        try
        {
            if (!File.Exists(settingsPath)) return;
            var loaded = json.Deserialize<Settings>(File.ReadAllText(settingsPath));
            if (loaded == null || loaded.RepeatCount < 2 || loaded.RepeatCount > 20 || loaded.WindowSeconds < 1 || loaded.WindowSeconds > 300 ||
                (loaded.MuteDurationSeconds != 5 && loaded.MuteDurationSeconds != 30 && loaded.MuteDurationSeconds != 60 && loaded.MuteDurationSeconds != 300 && loaded.MuteDurationSeconds != 0) ||
                (loaded.Keywords ?? new List<string>()).Count > 100 || (loaded.ExcludedHandles ?? new List<string>()).Count > 100)
                throw new InvalidDataException();
            settings = loaded;
            settings.Keywords = (loaded.Keywords ?? new List<string>()).Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => value.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            settings.ExcludedHandles = (loaded.ExcludedHandles ?? new List<string>()).Select(NormalizeHandle).Where(value => value.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (Exception error)
        {
            ErrorLog.Write("Spam-Schutz", "Einstellungen konnten nicht geladen werden.", error);
            status.Text = "Spam-Schutz-Einstellungen konnten nicht geladen werden.";
        }
    }

    private void LoadHistory()
    {
        try
        {
            if (!File.Exists(historyPath)) return;
            var loaded = json.Deserialize<List<string>>(File.ReadAllText(historyPath));
            if (loaded == null) return;
            foreach (var entry in loaded.Skip(Math.Max(0, loaded.Count - 200)).Take(200)) history.Items.Add(entry);
        }
        catch (Exception error) { ErrorLog.Write("Spam-Schutz", "Ereignisprotokoll konnte nicht geladen werden.", error); }
    }

    private void SettingsChanged(object sender, EventArgs args)
    {
        if (loading) return;
        settings.AutoMute = muteMode.Checked;
        settings.RepeatCount = (int)repeatCount.Value;
        settings.WindowSeconds = (int)windowSeconds.Value;
        var choice = muteDuration.SelectedItem as DurationChoice;
        if (choice != null) settings.MuteDurationSeconds = choice.Seconds;
        SaveSettings();
        if (ModeChanged != null) ModeChanged();
    }

    private void SaveSettings()
    {
        if (!ChatReplies.Persist(settingsPath, json.Serialize(settings), saved))
        {
            status.Text = "Spam-Schutz-Einstellungen konnten nicht gespeichert werden.";
            return;
        }
        status.Text = "Einstellung gespeichert.";
    }

    private void AddKeyword()
    {
        var value = keyword.Text.Trim();
        if (value.Length == 0) { status.Text = "Gib ein Wort oder eine Phrase ein."; return; }
        if (settings.Keywords.Any(item => string.Equals(item, value, StringComparison.OrdinalIgnoreCase))) { status.Text = "Dieses Spam-Wort steht schon in der Liste."; return; }
        if (settings.Keywords.Count >= 100) { status.Text = "Die Liste enthält bereits 100 Wörter."; return; }
        settings.Keywords.Add(value);
        RefreshLists();
        SaveSettings();
    }

    private void RemoveKeyword()
    {
        var value = keywords.SelectedItem as string;
        if (value == null) { status.Text = "Wähle zuerst ein Spam-Wort aus."; return; }
        settings.Keywords.Remove(value);
        RefreshLists();
        SaveSettings();
    }

    private void AddExclusion()
    {
        var value = NormalizeHandle(excludedHandle.Text);
        if (!Regex.IsMatch(value, @"\A[a-zA-Z0-9_.]{1,64}\z")) { status.Text = "Gib einen gültigen @Namen ein."; return; }
        if (settings.ExcludedHandles.Contains(value, StringComparer.OrdinalIgnoreCase)) { status.Text = "Dieses Konto steht schon in den Ausnahmen."; return; }
        if (settings.ExcludedHandles.Count >= 100) { status.Text = "Die Ausnahmeliste enthält bereits 100 Konten."; return; }
        settings.ExcludedHandles.Add(value);
        RefreshLists();
        SaveSettings();
    }

    private void RemoveExclusion()
    {
        var value = exclusions.SelectedItem as string;
        if (value == null) { status.Text = "Wähle zuerst ein Konto aus."; return; }
        settings.ExcludedHandles.Remove(value);
        RefreshLists();
        SaveSettings();
    }

    private void ClearHistory()
    {
        history.Items.Clear();
        PersistHistory();
        status.Text = "Spam-Protokoll gelöscht.";
    }

    private void RefreshLists()
    {
        keywords.Items.Clear();
        keywords.Items.AddRange(settings.Keywords.Cast<object>().ToArray());
        exclusions.Items.Clear();
        exclusions.Items.AddRange(settings.ExcludedHandles.Select(value => "@" + value).Cast<object>().ToArray());
    }

    private void AddHistory(string type, SpamCandidate candidate, string action)
    {
        var line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " | " + type + " | @" + candidate.Handle + " | " +
            candidate.Count + "× in " + candidate.WindowSeconds + " s | " + action + " | " + candidate.Sample;
        if (history.Items.Count >= 200) history.Items.RemoveAt(0);
        history.Items.Add(line);
        history.TopIndex = history.Items.Count - 1;
        PersistHistory();
    }

    private void PersistHistory()
    {
        try
        {
            var folder = Path.GetDirectoryName(historyPath);
            Directory.CreateDirectory(folder);
            var staging = historyPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(staging, json.Serialize(history.Items.Cast<string>().ToArray()));
            if (File.Exists(historyPath)) File.Replace(staging, historyPath, null);
            else File.Move(staging, historyPath);
        }
        catch (Exception error) { ErrorLog.Write("Spam-Schutz", "Ereignisprotokoll konnte nicht gespeichert werden.", error); }
    }

    private static bool ContainsTerm(string text, string term)
    {
        return term.Length > 0 && text.IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private static DurationChoice DurationItem(int seconds)
    {
        var choices = new[] { new DurationChoice(5, "5 Sekunden"), new DurationChoice(30, "30 Sekunden"),
            new DurationChoice(60, "1 Minute"), new DurationChoice(300, "5 Minuten"), new DurationChoice(0, "Dieses LIVE") };
        return choices.FirstOrDefault(choice => choice.Seconds == seconds) ?? choices[1];
    }

    private static void AddButton(Control parent, string text, Action action)
    {
        var button = new Button { Text = text, AutoSize = true };
        button.Click += delegate { action(); };
        parent.Controls.Add(button);
    }

    private sealed class Settings
    {
        internal Settings()
        {
            RepeatCount = 3;
            WindowSeconds = 10;
            MuteDurationSeconds = 30;
            Keywords = new List<string>();
            ExcludedHandles = new List<string>();
        }
        public bool AutoMute { get; set; }
        public int RepeatCount { get; set; }
        public int WindowSeconds { get; set; }
        public int MuteDurationSeconds { get; set; }
        public List<string> Keywords { get; set; }
        public List<string> ExcludedHandles { get; set; }
    }

    internal sealed class SpamCandidate
    {
        internal string Handle;
        internal string Name;
        internal string Sample;
        internal int Count;
        internal int WindowSeconds;
        internal int MuteDurationSeconds;
        internal bool KeywordTriggered;
    }

    private sealed class MessageSample { internal string Text; internal DateTime At; }
    private sealed class DurationChoice
    {
        internal readonly int Seconds;
        private readonly string label;
        internal DurationChoice(int seconds, string label) { Seconds = seconds; this.label = label; }
        public override string ToString() { return label; }
    }

    private sealed class Detector
    {
        private readonly Settings settings;
        private readonly Dictionary<string, List<MessageSample>> messages = new Dictionary<string, List<MessageSample>>(StringComparer.OrdinalIgnoreCase);
        internal Detector(Settings settings) { this.settings = settings; }
        internal int Check(string handle, string message, DateTime now)
        {
            if (settings.ExcludedHandles.Contains(handle, StringComparer.OrdinalIgnoreCase)) return 0;
            List<MessageSample> list;
            if (!messages.TryGetValue(handle, out list)) messages[handle] = list = new List<MessageSample>();
            list.RemoveAll(item => item.At < now.AddSeconds(-settings.WindowSeconds));
            var text = NormalizeMessage(message);
            list.Add(new MessageSample { Text = text, At = now });
            var matches = list.Count(item => Similar(text, item.Text));
            var keyword = settings.Keywords.Any(term => ContainsTerm(text, NormalizeMessage(term)));
            return matches >= (keyword ? Math.Max(2, settings.RepeatCount - 1) : settings.RepeatCount) ? matches : 0;
        }
    }
}
