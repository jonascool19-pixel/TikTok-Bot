using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Speech.Synthesis;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;

internal sealed class LiveComments : UserControl
{
    private readonly ListBox history = new ListBox { Dock = DockStyle.Fill, AccessibleName = "LIVE-Kommentare" };
    private readonly CheckBox read = new CheckBox { Text = "Kommentare vorlesen", AutoSize = true };
    private readonly ComboBox voice = new ThemeComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 240, AccessibleName = "Stimme" };
    private readonly ComboBox style = new ThemeComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 135, AccessibleName = "Stimmeffekt" };
    private readonly NumericUpDown volume = new NumericUpDown { Value = 75, Maximum = 100, Width = 55, AccessibleName = "Lautstärke" };
    private readonly NumericUpDown speed = new NumericUpDown { Value = 100, Minimum = 50, Maximum = 200, Increment = 10, Width = 60, AccessibleName = "Sprechtempo in Prozent" };
    private readonly Button saveVoice = new Button { Text = "Stimme speichern", AutoSize = true };
    private readonly Label savedVoice = new Label { Dock = DockStyle.Bottom, Height = 28, Text = "Stimmänderungen werden automatisch gespeichert." };
    private readonly Timer timer = new Timer { Interval = 2500 };
    private readonly JavaScriptSerializer json = new JavaScriptSerializer();
    private readonly Label status = new Label { Dock = DockStyle.Bottom, Height = 26, Text = "Öffne einen TikTok-LIVE." };
    private SpeechSynthesizer speech;
    private CoreWebView2 browser;
    private Func<string, bool> isAllowedRoom;
    private int generation;
    private bool polling;
    private readonly Dictionary<string, DateTime> recentAutomationComments = new Dictionary<string, DateTime>(StringComparer.Ordinal);
    private bool streamEnded;
    private bool speaking;
    private System.Threading.CancellationTokenSource characterSpeech;
    private int localVoiceCount;
    private readonly Queue<string> pending = new Queue<string>();
    internal event Func<string, string, string, System.Threading.Tasks.Task<bool>> ViewerComment;
    internal Func<string, string, bool> IsOwnComment;
    internal Func<string, bool> ShouldReadComment;
    internal event Action<string, string> ViewerActivity;
    internal event Action<string> AudienceChanged;
    internal bool ChatAvailable { get; private set; }
    internal event Action<bool> ConnectionChanged;
    internal event Action<bool> VoiceSettingsSaved;

    internal void SetConnection(bool connected)
    {
        if (ChatAvailable == connected) return;
        ChatAvailable = connected;
        if (ConnectionChanged != null) ConnectionChanged(connected);
    }

    private const string ReadComments = @"
(() => {
    const rowSelector = '[data-e2e=""chat-message""], [data-e2e*=""chat-message"" i]';
    const exactRoot = document.querySelector('[data-e2e=""live-chat-container""], [data-e2e=""chat-room""]');
    const root = exactRoot || Array.from(document.querySelectorAll('[data-e2e*=""chat"" i], [role=""log""]'))
        .find(node => node.querySelector(rowSelector + ', [role=""listitem""]')) || null;
    if (!root) return {available:false, comments:[]};
    const previous = window.__ttbChatRows;
    const state = previous && previous.path === location.pathname ? previous :
        {path: location.pathname, root: null, seen: new WeakMap(), fingerprints: new Set(), order: [], initialized: false};
    state.root = root;
    window.__ttbChatRows = state;
    const comments = [];
    let rows = Array.from(root.querySelectorAll(rowSelector));
    if (!rows.length) rows = Array.from(root.querySelectorAll('[role=""listitem""]'));
    let parsedRows = 0;
    for (const row of rows.slice(-100)) {
        const name = row.querySelector('[data-e2e=""message-owner-name""], [data-e2e*=""owner-name"" i], [data-e2e*=""user-name"" i], [data-e2e*=""username"" i]');
        const textSelector = '.break-words, [data-e2e*=""message-content"" i], [data-e2e*=""chat-text"" i]';
        let parts = Array.from(row.querySelectorAll(textSelector)).filter(part => !name || !part.contains(name));
        if (!parts.length) parts = Array.from(row.querySelectorAll('span, p, [dir=""auto""]')).filter(part => !name || !part.contains(name));
        const text = parts.filter(part => !parts.some(parent => parent !== part && parent.contains(part)))
            .map(part => part.innerText || part.textContent).join(' ');
        if (!text) continue;
        const authorLink = (name && name.closest('a[href]')) || Array.from(row.querySelectorAll('a[href]'))
            .find(link => /\/@[\w.]{1,64}(?:\/|$)/.test(link.getAttribute('href') || ''));
        const nameText = name && (name.innerText || name.textContent) || authorLink && (authorLink.innerText || authorLink.textContent);
        if (!nameText) continue;
        const validHandle = value => {
            const candidate = (value || '').trim().replace(/^@/, '');
            return /^[\w.]{1,64}$/.test(candidate) ? candidate : '';
        };
        const handleFromLink = href => {
            try {
                const profile = new URL(href, location.href);
                if (profile.origin !== location.origin && profile.origin !== 'https://www.tiktok.com') return '';
                const match = profile.pathname.match(/^\/@([\w.]{1,64})(?:\/|$)/);
                return match ? validHandle(match[1]) : '';
            } catch { return ''; }
        };
        let handle = '';
        // TikTok has moved data-unique-id between the owner label, its wrappers,
        // and the chat row over time. Walk the author branch before searching the row.
        for (let node = name || authorLink; node && !handle; node = node.parentElement) {
            handle = validHandle(node.getAttribute('data-unique-id'));
            if (node === row) break;
        }
        for (let node = row.parentElement, depth = 0; node && node !== root && !handle && depth < 4; node = node.parentElement, depth++)
            handle = validHandle(node.getAttribute('data-unique-id'));
        if (!handle) {
            for (const owner of row.querySelectorAll('[data-unique-id]')) {
                if (!name || owner.contains(name) || name.contains(owner)) {
                    handle = validHandle(owner.getAttribute('data-unique-id'));
                    if (handle) break;
                }
            }
        }
        // Prefer links that actually wrap the displayed author name; other links
        // in a chat row may point to a mentioned user instead of the commenter.
        if (!handle) {
            const links = [];
            const ownerLink = name && name.closest('a[href]');
            if (ownerLink) links.push(ownerLink);
            for (const link of row.querySelectorAll('a[href]'))
                if (name && (link.contains(name) || name.contains(link)) && !links.includes(link)) links.push(link);
            for (const link of links) {
                handle = handleFromLink(link.href || link.getAttribute('href'));
                if (handle) break;
            }
        }
        const entry = { Name: nameText.trim().slice(0,80), Text: text.trim().slice(0,300), Handle: handle };
        if (!entry.Name || !entry.Text) continue;
        parsedRows++;
        const key = JSON.stringify(entry);
        const messageId = row.getAttribute('data-message-id') || row.getAttribute('data-msgid') || row.getAttribute('data-id');
        const fingerprint = location.pathname + '|' + (messageId ? 'id:' + messageId + '|' : 'text:') +
            JSON.stringify([handle.toLowerCase(), entry.Name.toLowerCase(), entry.Text.replace(/\s+/g, ' ').trim()]);
        if (!state.fingerprints.has(fingerprint)) {
            entry.IsNew = state.initialized;
            comments.push(entry);
            state.fingerprints.add(fingerprint);
            state.order.push(fingerprint);
            if (state.order.length > 2000) state.fingerprints.delete(state.order.shift());
        }
        state.seen.set(row, key);
    }
    state.initialized = true;
    return {available:true, rowCount:rows.length, parsedRows, comments};
})()";

    private readonly CheckBox readGifts = new CheckBox { Text = "Geschenke ansagen und danken", AutoSize = true };
    internal LiveComments()
    {
        var toolbar = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(6) };
        var test = new Button { Text = "Stimme testen", AutoSize = true };
        var testGift = new Button { Text = "Geschenkansage testen", AutoSize = true };
        testGift.Click += delegate { Speak(GiftAnnouncement("Alex", "Rose")); };
        style.Items.AddRange(new object[] { "Original", "Cartoon · hoch", "Cartoon · tief" });
        style.SelectedIndex = 0;
        toolbar.Controls.AddRange(new Control[] { read, voice, style, new Label { Text = "Lautstärke %", AutoSize = true }, volume,
            new Label { Text = "Tempo %", AutoSize = true }, speed, test, saveVoice, readGifts, testGift });
        Controls.AddRange(new Control[] { history, status, savedVoice, toolbar });
        timer.Tick += Poll;
        read.CheckedChanged += delegate { if (!read.Checked) StopSpeech(); };
        test.Click += delegate { Speak("Das ist ein Test der Sprachausgabe."); };

        try
        {
            speech = new SpeechSynthesizer();
            foreach (var installed in speech.GetInstalledVoices())
                if (installed.Enabled) voice.Items.Add(installed.VoiceInfo.Name);
            if (voice.Items.Count > 0) voice.SelectedIndex = 0;
            speech.SpeakCompleted += delegate
            {
                if (IsHandleCreated && !IsDisposed) BeginInvoke((Action)SpeechCompleted);
            };
        }
        catch (InvalidOperationException) { }
        localVoiceCount = voice.Items.Count;
        foreach (var name in LocalVoices.Names) voice.Items.Add(name + " · Deutsch (lokal)");
        if (voice.SelectedIndex < 0) voice.SelectedIndex = 0;
        voice.SelectedIndexChanged += delegate
        {
            if (voice.SelectedIndex < localVoiceCount) return;
            StopSpeech();
        };
    }

    internal void Attach(CoreWebView2 core, Func<string, bool> allowRoom)
    {
        browser = core;
        isAllowedRoom = allowRoom;
        browser.NavigationStarting += delegate
        {
            SetConnection(false);
            generation++;
            history.Items.Clear();
            StopSpeech();
        };
        timer.Start();
    }

    public sealed class VoicePreferences
    {
        public string Voice { get; set; }
        public string Effect { get; set; }
        public decimal Volume { get; set; }
        public decimal Speed { get; set; }
        public bool ReadComments { get; set; }
        public bool ReadGifts { get; set; }
    }

    internal void LoadVoicePreferences(string directory)
    {
        var path = Path.Combine(directory, "voice-settings.json");
        try
        {
            if (File.Exists(path))
            {
                var saved = json.Deserialize<VoicePreferences>(File.ReadAllText(path));
                if (saved != null)
                {
                    if (voice.Items.Contains(saved.Voice ?? "")) voice.SelectedItem = saved.Voice;
                    if (style.Items.Contains(saved.Effect ?? "")) style.SelectedItem = saved.Effect;
                    if (saved.Volume >= volume.Minimum && saved.Volume <= volume.Maximum) volume.Value = saved.Volume;
                    if (saved.Speed >= speed.Minimum && saved.Speed <= speed.Maximum) speed.Value = saved.Speed;
                    read.Checked = saved.ReadComments;
                    readGifts.Checked = saved.ReadGifts;
                    savedVoice.Text = "Stimmeinstellungen geladen.";
                }
            }
        }
        catch (IOException error) { ErrorLog.Write("Audio", "Stimmeinstellungen konnten nicht geladen werden.", error); }
        catch (UnauthorizedAccessException error) { ErrorLog.Write("Audio", "Stimmeinstellungen konnten nicht geladen werden.", error); }
        catch (ArgumentException error) { ErrorLog.Write("Audio", "Stimmeinstellungen sind ungültig.", error); }
        catch (InvalidOperationException error) { ErrorLog.Write("Audio", "Stimmeinstellungen sind ungültig.", error); }

        EventHandler save = delegate
        {
            var preferences = new VoicePreferences
            {
                Voice = voice.SelectedItem as string, Effect = style.SelectedItem as string,
                Volume = volume.Value, Speed = speed.Value, ReadComments = read.Checked, ReadGifts = readGifts.Checked
            };
            try
            {
                Directory.CreateDirectory(directory);
                var staging = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllText(staging, json.Serialize(preferences));
                if (File.Exists(path)) File.Replace(staging, path, null);
                else File.Move(staging, path);
                savedVoice.Text = "Stimmeinstellungen gespeichert.";
                if (VoiceSettingsSaved != null) VoiceSettingsSaved(true);
            }
            catch (IOException error) { ReportVoiceSaveError(error); }
            catch (UnauthorizedAccessException error) { ReportVoiceSaveError(error); }
        };
        voice.SelectedIndexChanged += save;
        style.SelectedIndexChanged += save;
        volume.ValueChanged += save;
        speed.ValueChanged += save;
        read.CheckedChanged += save;
        readGifts.CheckedChanged += save;
        saveVoice.Click += save;
    }

    private void ReportVoiceSaveError(Exception error)
    {
        savedVoice.Text = "Stimmeinstellungen konnten nicht gespeichert werden.";
        ErrorLog.Write("Audio", savedVoice.Text, error);
        if (VoiceSettingsSaved != null) VoiceSettingsSaved(false);
    }

    internal static bool VerifyVoicePreferences(string directory)
    {
        using (var first = new LiveComments())
        using (var second = new LiveComments())
        {
            first.LoadVoicePreferences(directory);
            first.voice.SelectedIndex = first.voice.Items.Count - 2;
            first.style.SelectedIndex = 2;
            first.volume.Value = 42;
            first.speed.Value = 130;
            first.read.Checked = true;
            first.readGifts.Checked = true;
            first.saveVoice.PerformClick();
            second.LoadVoicePreferences(directory);
            return Equals(first.voice.SelectedItem, second.voice.SelectedItem) &&
                second.style.SelectedIndex == 2 && second.volume.Value == 42 && second.speed.Value == 130 && second.read.Checked && second.readGifts.Checked;
        }
    }

    internal static async System.Threading.Tasks.Task<bool> VerifyReader(CoreWebView2 core)
    {
        var serializer = new JavaScriptSerializer();
        var initial = serializer.Deserialize<ChatPollResult>(await core.ExecuteScriptAsync(ReadComments));
        await core.ExecuteScriptAsync("const row = document.querySelector('[data-e2e=chat-message]').cloneNode(true);" +
            "row.querySelector('.break-words').textContent = 'Wie heißt das Spiel?';" +
            "row.setAttribute('data-unique-id', 'test.viewer');" +
            "row.insertAdjacentHTML('beforeend', '<a class=\"break-words align-middle\" href=\"/@mentioned\">mit Mod</a>');" +
            "document.querySelector('[data-e2e=chat-room]').appendChild(row);" +
            "const root = document.querySelector('[data-e2e=chat-room]');" +
            "const wrapped = document.createElement('div'); wrapped.setAttribute('data-unique-id','wrapped.viewer');" +
            "wrapped.innerHTML = '<div data-e2e=\"chat-message\"><a href=\"#\"><b data-e2e=\"message-owner-name\">Wrapped</b></a><span class=\"break-words align-middle\">Erste Frage</span></div>'; root.appendChild(wrapped);" +
            "const linked = document.createElement('div');" +
            "linked.innerHTML = '<div data-e2e=\"chat-message\"><a href=\"https://www.tiktok.com/@linked.viewer/video/123\"><b data-e2e=\"message-owner-name\">Linked</b></a><span class=\"break-words align-middle\">Zweite Frage</span></div>'; root.appendChild(linked);");
        await core.ExecuteScriptAsync("const fallback = document.createElement('div');" +
            "fallback.innerHTML = '<div data-e2e=\"Chat-Message\"><b data-e2e=\"user-name\">Fallback</b><p class=\"break-words\">Text ohne align-middle</p></div>';" +
            "document.querySelector('[data-e2e=chat-room]').appendChild(fallback);");
        var added = serializer.Deserialize<ChatPollResult>(await core.ExecuteScriptAsync(ReadComments));
        var repeated = serializer.Deserialize<ChatPollResult>(await core.ExecuteScriptAsync(ReadComments));
        await core.ExecuteScriptAsync("const root = document.querySelector('[data-e2e=chat-room]'); root.replaceWith(root.cloneNode(true));");
        var remounted = serializer.Deserialize<ChatPollResult>(await core.ExecuteScriptAsync(ReadComments));
        return initial != null && initial.available && initial.comments.Count == 1 && !initial.comments[0].IsNew &&
            added != null && added.available && added.comments.Count == 4 &&
            added.comments[0].Name == "Zuschauer" && added.comments[0].Handle == "test.viewer" && added.comments[0].Text == "Wie heißt das Spiel? mit Mod" && added.comments[0].IsNew &&
            added.comments[1].Name == "Wrapped" && added.comments[1].Handle == "wrapped.viewer" && added.comments[1].IsNew &&
            added.comments[2].Name == "Linked" && added.comments[2].Handle == "linked.viewer" && added.comments[2].IsNew &&
            added.comments[3].Name == "Fallback" && added.comments[3].Text == "Text ohne align-middle" && added.comments[3].IsNew &&
            repeated != null && repeated.available && repeated.comments.Count == 0 && remounted != null && remounted.comments.Count == 0 &&
            GiftAnnouncement("Alex", "Rose") == "Alex hat ein Geschenk geschickt: Rose. Danke, Alex, für Rose!";
    }

    private async void Poll(object sender, EventArgs args)
    {
        if (polling || browser == null) return;
        if (!isAllowedRoom(browser.Source))
        {
            SetConnection(false);
            status.Text = "Bot wartet auf das gespeicherte LIVE-Konto.";
            return;
        }

        polling = true;
        var current = generation;
        try
        {
            var result = await browser.ExecuteScriptAsync(ReadComments);
            if (IsDisposed || current != generation || !isAllowedRoom(browser.Source)) return;
            var offlineResult = await browser.ExecuteScriptAsync(@"!!document.querySelector('[data-e2e=""live-ended""], [data-e2e=""live-offline""]')");
            var audienceResult = await browser.ExecuteScriptAsync(@"(() => {
                const known = document.querySelector('[data-e2e=live-viewer-count], [data-e2e=live-view-count], [data-e2e=live-room-viewer-count], [data-e2e=viewer-count]');
                if (known?.textContent.trim()) return known.textContent.trim().slice(0, 48);
                const header = document.querySelector('[data-e2e=live-room-header], [data-e2e=live-player], [data-e2e=live-player-container]');
                for (const item of header?.querySelectorAll('[aria-label], [title]') ?? []) {
                    const label = (item.getAttribute('aria-label') || item.title || '').trim();
                    if (/^\d[\d.,\s]*(?:tsd\.?|k|mio\.?|m)?\s*(?:zuschauer(?:\*?in(?:nen)?)?|viewers?)$/i.test(label)) return label.slice(0, 48);
                }
                return null;
            })()");
            if (IsDisposed || current != generation || !isAllowedRoom(browser.Source)) return;
            var explicitlyOffline = streamEnded || String.Equals(offlineResult, "true", StringComparison.OrdinalIgnoreCase);
            var audience = json.Deserialize<string>(audienceResult);
            var chat = json.Deserialize<ChatPollResult>(result);
            var comments = chat == null ? null : chat.comments;
            var chatAvailable = CanReadChatInBackground(chat != null && chat.available, explicitlyOffline);
            SetConnection(chatAvailable);
            if (AudienceChanged != null) AudienceChanged(string.IsNullOrWhiteSpace(audience) ? null : audience);
            status.Text = explicitlyOffline ? "Das LIVE ist beendet oder offline." :
                chat == null || !chat.available ? "TikTok-Chatbereich nicht erkannt. Lade die LIVE-Seite neu." :
                chat.rowCount == 0 ? "Chatbereich erkannt. Warte auf Nachrichten …" :
                chat.parsedRows == 0 ? "Chatnachrichten erkannt, aber Textformat wird nicht unterstützt." :
                "LIVE-Chat wird mitgelesen.";
            if (!chatAvailable) return;
            foreach (var comment in comments)
            {
                var line = comment.Name + ": " + comment.Text;
                if (history.Items.Count == 200) history.Items.RemoveAt(0);
                history.Items.Add(line);
                history.TopIndex = history.Items.Count - 1;
                if (!comment.IsNew) continue;
                var suppress = IsOwnComment != null && IsOwnComment(comment.Handle, comment.Text);
                if (!suppress && !string.IsNullOrWhiteSpace(comment.Handle))
                    suppress = await ProcessAutomationComment(comment.Handle, comment.Name, comment.Text);
                if (!suppress && read.Checked && (ShouldReadComment == null || ShouldReadComment(comment.Text)))
                    Speak(SpeechLine(comment.Name, comment.Text));
            }
        }
        catch (InvalidOperationException error) { ReportPollError(current, "LIVE-Chat vorübergehend nicht verfügbar.", error); }
        catch (ArgumentException error) { ReportPollError(current, "LIVE-Chat konnte nicht gelesen werden.", error); }
        finally { polling = false; }
    }

    internal async System.Threading.Tasks.Task<bool> ProcessAutomationComment(string handle, string name, string text)
    {
        if (string.IsNullOrWhiteSpace(handle) || !Regex.IsMatch(handle, @"\A[a-zA-Z0-9_.]{1,64}\z") ||
            string.IsNullOrWhiteSpace(name) || name.Length > 80 || string.IsNullOrWhiteSpace(text) || text.Length > 300)
            return false;
        var key = handle.ToLowerInvariant() + "|" + Regex.Replace(text, @"\s+", " ").Trim().ToLowerInvariant();
        var now = DateTime.UtcNow;
        foreach (var old in new List<string>(recentAutomationComments.Keys))
            if (now - recentAutomationComments[old] > TimeSpan.FromSeconds(15)) recentAutomationComments.Remove(old);
        if (recentAutomationComments.ContainsKey(key)) return true;
        recentAutomationComments[key] = now;
        if (recentAutomationComments.Count > 1000) recentAutomationComments.Clear();
        if (IsOwnComment != null && IsOwnComment(handle, text)) return true;
        if (ViewerActivity != null) ViewerActivity(handle, name);
        var onViewer = ViewerComment;
        return onViewer != null && await onViewer(handle, name, text);
    }

    private void ReportPollError(int current, string message, Exception error)
    {
        if (IsDisposed || current != generation) return;
        SetConnection(false);
        ReportError("LIVE-Chat", message, error);
    }

    internal void SetLiveEnded(bool ended)
    {
        streamEnded = ended;
        if (ended) SetConnection(false);
    }

    internal static bool CanReadChatInBackground(bool chatRootAvailable, bool explicitlyOffline)
    {
        return chatRootAvailable && !explicitlyOffline;
    }

    internal static string SpeechLine(string name, string text)
    {
        var spokenName = Regex.Replace(name ?? "", @"[^\p{L}\p{N}\s]", " ");
        spokenName = Regex.Replace(spokenName, @"\s+", " ").Trim();
        return string.IsNullOrWhiteSpace(spokenName) ? (text ?? "") : spokenName + ": " + (text ?? "");
    }

    internal static string GiftAnnouncement(string name, string title, int count = 1)
    {
        return name + " hat ein Geschenk geschickt: " + (count > 1 ? count + " mal " : "") + title + ". " + ChatReplies.GiftThanks(name, title, Math.Max(1, count));
    }

    internal void AnnounceGift(string name, string title, int count)
    {
        var announcement = GiftAnnouncement(name, title, count);
        if (history.Items.Count == 200) history.Items.RemoveAt(0);
        history.Items.Add(announcement);
        history.TopIndex = history.Items.Count - 1;
        if (readGifts.Checked) Speak(announcement, true);
    }

    private void Speak(string text, bool gift = false)
    {
        if (voice.SelectedItem == null) return;
        if (gift)
        {
            if (pendingGifts.Count >= 20) { ErrorLog.Write("Geschenke", "Die Sprachausgabe für Geschenke ist ausgelastet."); return; }
            pendingGifts.Enqueue(text);
        }
        else
        {
            if (pending.Count == 5) pending.Dequeue();
            pending.Enqueue(text);
        }
        if (!speaking) SpeechCompleted();
    }

    private readonly Queue<string> pendingGifts = new Queue<string>();

    private async void SpeechCompleted()
    {
        speaking = false;
        if ((pendingGifts.Count == 0 && pending.Count == 0) || IsDisposed) return;
        if (voice.SelectedIndex >= localVoiceCount)
        {
            var text = pendingGifts.Count > 0 ? pendingGifts.Dequeue() : pending.Dequeue();
            var cancellation = new System.Threading.CancellationTokenSource();
            characterSpeech = cancellation;
            speaking = true;
            try { await LocalVoices.Speak(voice.SelectedIndex - localVoiceCount, text, (int)volume.Value, (int)speed.Value, cancellation.Token); }
            catch (OperationCanceledException) { }
            catch (Exception error)
            {
                if (!IsDisposed && !cancellation.IsCancellationRequested) ReportError("Audio", "Lokale Stimme nicht verfügbar.", error);
            }
            finally
            {
                characterSpeech = null;
                cancellation.Dispose();
                if (!IsDisposed) SpeechCompleted();
            }
            return;
        }
        try
        {
            speech.SelectVoice((string)voice.SelectedItem);
            speech.Volume = (int)volume.Value;
            speech.Rate = (int)Math.Round(10 * Math.Log((double)speed.Value / 100, 2));
            var text = pendingGifts.Count > 0 ? pendingGifts.Dequeue() : pending.Dequeue();
            if (style.SelectedIndex == 0) speech.SpeakAsync(text);
            else
            {
                var pitch = style.SelectedIndex == 1 ? "high" : "low";
                var rate = style.SelectedIndex == 1 ? "fast" : "slow";
                speech.SpeakSsmlAsync("<speak version='1.0' xmlns='http://www.w3.org/2001/10/synthesis' xml:lang='" +
                    speech.Voice.Culture.Name + "'><prosody pitch='" + pitch + "' rate='" + rate + "'>" +
                    System.Security.SecurityElement.Escape(text) + "</prosody></speak>");
            }
            speaking = true;
        }
        catch (InvalidOperationException error) { ReportError("Audio", "Sprachausgabe nicht verfügbar.", error); }
        catch (ArgumentException error) { ReportError("Audio", "Die ausgewählte Stimme ist nicht verfügbar.", error); }
    }

    private void ReportError(string area, string message, Exception error)
    {
        status.Text = message;
        ErrorLog.Write(area, message, error);
    }

    private void StopSpeech()
    {
        pending.Clear();
        pendingGifts.Clear();
        if (characterSpeech != null) characterSpeech.Cancel();
        else if (speaking && speech != null) speech.SpeakAsyncCancelAll();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            timer.Dispose();
            if (characterSpeech != null) characterSpeech.Cancel();
            if (speech != null) speech.Dispose();
        }
        base.Dispose(disposing);
    }

    private sealed class Comment
    {
        public string Name { get; set; }
        public string Text { get; set; }
        public string Handle { get; set; }
        public bool IsNew { get; set; }
    }

    private sealed class ChatPollResult
    {
        public bool available { get; set; }
        public int rowCount { get; set; }
        public int parsedRows { get; set; }
        public List<Comment> comments { get; set; }
    }
}
