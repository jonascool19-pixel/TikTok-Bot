# TikTok-Bot für Windows

Desktop-App für TikTok LIVE auf Windows x64. Öffne einen LIVE per `@Name` oder vollständigem LIVE-Link. Das Bot-Konto meldest du in der TikTok-Ansicht an. WebView2 speichert die Sitzung lokal.

## Installation und Updates

Lade das [aktuelle Windows-Setup](https://github.com/jonascool19-pixel/TikTok-Bot/releases/latest/download/TikTok-Bot-Setup.exe) herunter und starte die EXE direkt. Das Setup installiert den Bot für den aktuellen Benutzer, auf Wunsch mit Desktop-Symbol. Das Setup enthält die Microsoft Edge WebView2 Runtime und installiert sie bei Bedarf. Die lokale KI und die deutschen Stimmen sind ebenfalls enthalten.

Im Reiter **Updates** sucht die App nach veröffentlichten Windows-Versionen dieses Repositorys, prüft das heruntergeladene Setup per SHA-256 und startet die Installation im bestehenden Ordner. Das TikTok-Profil, das gespeicherte Bot-Konto und das LIVE-Ziel liegen separat unter `%LOCALAPPDATA%\TikTok-Bot\WindowsPrototype`.

## Chat, Stimme und Musik

- **Kommentare und Stimme** zeigt LIVE-Kommentare an und kann sie mit lokalen deutschen Stimmen vorlesen. Der eingebettete LIVE-Ton ist standardmäßig stumm.
- Unter **Einstellungen → Wörter nicht vorlesen** kannst du Wörter oder Texte sperren. Eine Regel für `Hund` trifft auf das einzelne Wort zu, nicht auf `Hundert`. Du kannst Regeln hinzufügen, bearbeiten und löschen.
- **Einstellungen → Spam-Schutz** beobachtet standardmäßig Wiederholungen pro Konto. Anzahl, Zeitfenster, eigene Spam-Wörter und Ausnahmen sind einstellbar. Optional kann der Bot über das TikTok-Moderationsmenü zeitweise stummschalten, wenn sein Konto dort Moderatorrechte hat.
- **Chatantworten** erstellt bei aktiviertem LIVE-Modus Antwortvorschläge. Das Modell entscheidet anhand des Kommentars, ob eine Antwort sinnvoll ist. Zum Ausprobieren kannst du auch eine Nachricht eingeben. Den Vorschlag sendest du im TikTok-Chat.
- **Musik** nimmt auf Wunsch `#Musikwunsch Künstler – Titel` an und durchsucht die über **Dateien hinzufügen** geladene lokale Bibliothek. Ein eindeutiger Treffer landet in der Warteschlange. Bei mehreren Treffern kannst du die vorgeschlagene Chatnachricht kopieren. Der Zuschauer kann mit einer Zahl antworten, sofern TikTok den @Namen liefert. Bei eingeschalteter automatischer Wiedergabe startet ein Treffer, wenn gerade kein lokaler Titel läuft. Der Hinweistext für Musikwünsche steht zum Kopieren bereit.
- Spotify-Suche und -Steuerung öffnen bzw. steuern Spotify Desktop separat.

## Build

Unter **Chatantworten** kannst du die mitgelieferte lokale KI aktivieren. Das Modell ist im Setup enthalten und berücksichtigt bis zu sechs vorherige LIVE-Kommentare im Arbeitsspeicher.

Der Reiter **Fehlerlog** zeigt lokale Fehler aus TikTok, Chatantworten, Audio, Spotify und Updates. Über **Protokoll kopieren** kannst du die Einträge zur Diagnose weitergeben. Die App protokolliert Fehlerbeschreibung, Zeitpunkt und Fehlercode. Chattexte, Zugangsdaten und vollständige Dateipfade werden dabei nicht aus Ausnahmen übernommen.

GitHub Actions baut manuell anhand eines Tags `windows-vX.Y.Z`. Der Lauf prüft Setup, Update über eine bestehende Installation, App-Start, Desktop-Verknüpfung und lokale Sprachausgabe. Nach erfolgreicher Prüfung veröffentlicht derselbe manuell gestartete Lauf das vollständige Setup, ein Datei-Update, dessen Dateiliste und Prüfsummen sowie `windows-update.json` als GitHub-Release und Actions-Artefakt. Alte Installationen lesen weiterhin die unveränderten Setup-Felder aus `windows-update.json`; sie laden das vollständige Setup. Neue Installationen verwenden das kleinere Datei-Update, wenn dessen Versionsbasis genau passt. Bei übersprungenen Versionen oder geänderter Update-Hilfe bleibt das vollständige Setup der Rückfallweg. Einzelheiten stehen im [Workflow](.github/workflows/windows.yml).

### Code-Signierung des Windows-Setups

Der manuelle Build funktioniert auch ohne Zertifikat und erstellt dann wie bisher ein nicht signiertes Setup. Windows kann dabei eine Sicherheitswarnung anzeigen. Wenn beide GitHub-Actions-Secrets `WINDOWS_SIGNING_CERTIFICATE_BASE64` (PFX-Datei als Base64) und `WINDOWS_SIGNING_CERTIFICATE_PASSWORD` (PFX-Passwort) gesetzt sind, signiert der Build die App-Dateien und das Setup. Sende oder committe Zertifikat und Passwort niemals im Klartext. Auch ein signiertes neues Setup kann zunächst eine SmartScreen-Reputationswarnung zeigen.
