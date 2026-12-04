# Public TV – Jellyfin plugin

[Deutsch weiter unten](#deutsch)

> **No content included.** This plugin ships no streams or media. Its built-in template only points to the
> official, free-to-air livestreams of German public broadcasters; everything else comes from sources you add
> yourself. Use it with legal sources only.

Free-to-air public TV channels **and your own sources** as one clean, sortable Live TV lineup for Jellyfin 12.4+.

* **Template channel list** (applied once on first start): official livestreams of the German public broadcasters
  (Das Erste, ZDF, ZDFneo, ZDFinfo, 3sat, arte, ONE, phoenix, tagesschau24, KiKA, ARD alpha and the regional
  channels NDR, Radio Bremen, WDR, BR, HR, MDR, rbb, SWR, SR; DW English hidden by default). Every channel exists
  exactly once, HD preferred. Only URLs published by the broadcasters themselves (ARD Mediathek API, ARD/ZDF CDNs).
* **Your own sources**: M3U playlist (optional HTTP Basic/Digest auth), Xtream Codes compatible server
  (`player_api.php`), TVHeadend (`/playlist/channels.m3u`, `/xmltv/channels`).
* **Everything is editable** in the dashboard: add/delete channels, name, stream URL, fallback URLs, logo, EPG id,
  fixed channel number, group, category, visibility; drag & drop sorting (mouse and touch); search and filters.
  Plugin updates never overwrite your list.
* **Programme guide (XMLTV)** built from the official ARD and ZDF programme APIs and from the XMLTV of your sources.
* **Duplicate detection**: channels with the same normalized name ("Das Erste HD" = "Das Erste") form a group;
  only one of them is visible at a time, you choose which.
* **Channel check** (scheduled task, default daily 05:15, configurable): every channel is probed for real data
  (HLS playlist → best variant → newest segment, or MPEG-TS sync bytes). Dead channels are **hidden automatically
  from tuner and guide** and shown again as soon as they work. Per-channel override "show anyway". Fallback URLs
  are activated automatically. See [Dead channels](#dead-channels) for when a channel counts as dead.
* **Best quality**: for HLS master playlists the plugin hands Jellyfin only the best variant (up to a maximum
  height) with the main audio track – no accidental 360p.
* **Bulk editing** for large lineups – see [Bulk editing](#bulk-editing).
* **Import/export** of the channel list as JSON or M3U.
* Bilingual config page (English/German), neutral or black/gold theme, configurable display name.

## Dead channels

A channel is checked

* by the scheduled **channel check** (all channels),
* **right after a source is added, saved or refreshed** (only the channels of that source, in the background –
  the config page does not wait),
* **when playback fails**: if the plugin's stream endpoint (source proxy `/PublicTv/src/…` or quality proxy
  `/PublicTv/stream/…`) cannot open the channel, that channel is checked immediately (at most once per minute
  per channel). Channels that Jellyfin plays directly (quality proxy switched off) are only covered by the other
  two triggers, because the plugin never sees those requests.

| Result | Counts as |
|---|---|
| HTTP 404 / 410, host does not exist (DNS "not found") | **dead at once** (one failure is enough) |
| HTTP 401 / 403 of a source channel while the source login works and none of its channels is playing | **dead at once** |
| HTTP 401 / 403 otherwise (login broken, provider connection limit, own channels/CDNs) | temporary |
| timeout, connection aborted/refused, HTTP 5xx/429/509, temporary DNS error, broken segment | temporary: dead after N consecutive failures (setting, default 2) |
| stream delivers data | OK – failure counter reset, a hidden channel is shown again |

When a channel turns dead, the plugin removes it from Jellyfin's channel list (and therefore the guide)
**immediately** and queues a guide refresh; it does not wait for Jellyfin's "Refresh Guide" task, which takes
many minutes with large lineups (a running refresh is never interrupted, the next one follows when it ends).

**Load limits:** all checks share one queue: at most *parallel checks* (1–8, default 4) at the same time and at
most 1–2 per source (default 1, providers often allow few connections). Sources are served round robin, so a
newly added source is checked right away even while a source with thousands of channels is still being checked.
Checks of a source pause while one of its channels is playing through the plugin. Each channel has a timeout
(default 20 s). The config page shows per source "check running (N left)" and "N dead hidden".

## Choosing channels when adding a source

**Load & select channels** loads the source first (checks the login, fetches the list, saves nothing and registers
nothing in Jellyfin) and shows the channels per detected country with counts (e.g. DE 2,140 · UK 1,830 · US 3,200 ·
other), expandable down to the groups/categories. Only the ticked countries/groups are taken over – the others are
never stored, checked or created in Jellyfin, and the immediate check only covers the selected ones. The selection is
stored with the source and applied at every refresh: new channels of a ticked country (including new groups) are
taken over, everything else is skipped. *Edit* on a source opens the same dialog (from the last refresh, no new login
needed); un-ticking removes those channels. Without this step all channels are taken over (as before).

## Duplicates and variants

Channels with the same normalized name (HD/FHD/4K/HEVC/SD and bracket notes ignored) form a duplicate group. The
list shows **one row per group**: the main channel (the visible one). "+3 variants" opens the other channels of the
group with source, quality and status and the action **use as main channel** (the variant takes over position,
channel number, logo and EPG assignment; this choice is remembered).

**Automatic replacement:** when the main channel is found dead, the variants of its group are checked (only then –
large lists stay cheap; best quality first, urgently if the death was noticed during playback). The best working
variant (highest quality up to the maximum resolution setting) becomes the main channel and keeps logo, number,
position and EPG assignment. When the original works again it does **not** switch back automatically – unless it
was chosen manually as main channel (such channels are re-checked by the scheduled channel check). Main channels
that were already dead before are caught up at server start and after each channel check.
Bulk actions on a group row apply to the whole group ("enable" shows one channel of the group).

## Separator rows

Many providers put header rows into their lists ("☰☰☰☰ UK┃ MOTOR SPORTS ☰☰☰☰", "##### DE #####",
"----- SPORT -----", "★★★ HIGHLIGHTS ★★★"). A name counts as separator row if it has no letters/digits, consists
mostly of frame characters, has frame characters at both ends (2+ each) or a run of 3+ at the start or end. Normal
punctuation (`( ) [ ] & ' ! ? , . + : /`) never counts as frame character, so `|UK| BBC`, `RTE ONE +1` or
`PPV EVENT 2 |` stay channels. Separator rows are never taken over (existing ones disappear at the next source
refresh), never checked, never grouped as duplicates and not counted in the source selection. The status filter
**separator rows** lists them read-only.

## Bulk editing

Above the channel list there is a filter bar:

* **Text** (part of the name, case-insensitive; "Regex" switches to a regular expression),
* **Sources**, **groups** (M3U `group-title` / Xtream category, or your own group) and **countries** as multi-select
  lists with counts, search, *all*, *none* and *invert* (e.g. tick DE, AT, CH, UK, invert, then "disable all matches"),
* countries are detected from name prefixes such as `UK|`, `UK:`, `UK┃`, `[UK]`, `|UK|`, `USA|` or from the group
  title (`UK | Sports`, `GERMANY`, …) and shown with names; `GB` and `EN` (English-language channels) count as `UK`,
  `KU` as Kuwait (`KW`); **status** (active, disabled, dead, duplicates).

The list shows the number of matches (duplicate groups count once) and is paged (200 per page), so it stays fast with tens of thousands of
channels. **Enable/disable all matches** acts on everything the filter shows. Or select channels with the checkboxes (shift-click selects a range) or **select all matches**, then:
**disable**, **enable**, **set group**, **move to top/end**. Each action is one request; above 50 channels it asks
for confirmation, and the last bulk action can be **undone** (visibility, group and order as before). Drag & drop
sorting is only available without filter (within the current page).

**Save as rule** stores the current text/source/group/country filter: channels that a later source refresh adds
and that match a rule start **disabled** (e.g. "country UK"). Existing channels are not changed by a rule; when
saving, the page offers to disable the current matches as well. Rules are listed below the channel list and can
be deleted.

**Several windows/admins:** saving sends only what you changed (field by field, with the value the page was loaded
with). A field is only refused if someone else changed the same field of the same channel meanwhile; everything else
is saved. Check results, dead/ok flags, automatic replacements and changes to other channels never block saving.
Undo only touches the channels of the last bulk action.

Disabled channels are neither in Jellyfin's channel list/guide nor part of the channel check (no requests to the
provider); bulk-disabled channels are removed from Jellyfin's channel list immediately.

## Legal note

Use only sources you are legally entitled to receive (e.g. the public broadcasters' free livestreams, your own
TVHeadend server, a subscription you own). This plugin does not ship, find or promote any other streams.
Most public broadcaster streams are geo-restricted to Germany (some to Germany/Austria/Switzerland).
This repository contains no TV content; it only references the broadcasters' own public livestream URLs.
Channel logos are trademarks of the respective broadcasters. The built-in template loads them from
Wikimedia Commons; they are not part of this repository and not covered by its license.

## Installation

Requirements: Jellyfin **12.4** or newer (.NET 10).

### From the plugin repository (recommended)

1. *Dashboard → Plugins → Repositories* (*Catalog → ⚙*) → add a repository:
   * Name: `Public TV`
   * URL: `https://raw.githubusercontent.com/wsimon1982/jellyfin-plugin-publictv/main/manifest.json`
2. *Dashboard → Plugins → Catalog* → **Public TV** → Install, then restart Jellyfin.

Updates appear in the catalog automatically.

### Manual

1. Download `publictv_<version>.zip` from the [releases](https://github.com/wsimon1982/jellyfin-plugin-publictv/releases) (or build it, see below).
2. Stop Jellyfin, create `<config>/plugins/PublicTv_1.0.3.1/` and copy `Jellyfin.Plugin.PublicTv.dll` from the zip
   into it (when updating, remove the old `PublicTv_*` folder; your channel list and sources are kept).
3. Start Jellyfin.

### After installation

The plugin applies the template, registers an **M3U tuner** and an **XMLTV guide provider**
(Dashboard → Live TV) and refreshes the guide. Open *Dashboard → Plugins → Public TV* to edit the lineup.

## How it works

| Endpoint | Access | Purpose |
|---|---|---|
| `/PublicTv/playlist.m3u` | anonymous; source channels only with the access key | M3U for Jellyfin's tuner |
| `/PublicTv/guide.xml` | anonymous; source channels only with the access key | XMLTV guide |
| `/PublicTv/stream/{id}.m3u8` | anonymous | reduced HLS playlist of a catalog/custom channel |
| `/PublicTv/src/{id}.ts|m3u8` | access key | proxy for source channels (credentials stay on the server) |
| `/PublicTv/state`, `/channels`, `/sources`, `/import`, … | administrators | config page API |

Jellyfin fetches these endpoints itself via `http://127.0.0.1:<port>/<baseurl>` (override in the settings if
Jellyfin listens elsewhere).

**EPG ids**: `ard:<id>` (e.g. `ard:daserste`, `ard:ndr`), `zdf:<service>` (`zdf:ZDF`, `zdf:ZDFneo`, `zdf:ZDFinfo`),
`src:<sourceId>:<xmltv id>` for source guides (set automatically). The ZDF guide uses the public web token that
zdf.de itself uses; it is read from the website at runtime.

### Security model

* Source URL, user name, password and EPG URL are stored **AES-256-GCM encrypted** in the plugin configuration.
  The key lives separately in `<config>/plugins/configurations/PublicTv/secret.key` (mode 600). They are never
  returned to the browser (password fields are write-only) and never logged.
  This protects against accidental disclosure (screenshots, config exports, logs); it does **not** protect against
  someone with full access to the Jellyfin config directory.
* Source channels never expose upstream URLs: the M3U points to the plugin proxy, which adds the credentials.
  HLS sub-playlists and segments are routed through the proxy with encrypted tokens.
* The proxy requires a random access key that only Jellyfin's tuner configuration knows. Jellyfin writes the
  tuner/guide URL (including this key) to its own log; the key only allows streaming through the proxy and
  never reveals the source credentials.
* Exports contain no credentials and no source stream URLs.

## Uninstall / rollback

1. Config page → **Remove from Jellyfin** (deletes the tuner and guide provider and disables auto-registration).
2. Stop Jellyfin, delete `<config>/plugins/PublicTv_*` (and optionally
   `<config>/plugins/configurations/Jellyfin.Plugin.PublicTv.xml` and `<config>/plugins/configurations/PublicTv/`).
3. Start Jellyfin. Live TV channels of the plugin disappear with the next guide refresh.

## Build & test

```bash
dotnet build src/Jellyfin.Plugin.PublicTv/Jellyfin.Plugin.PublicTv.csproj -c Release
dotnet test Jellyfin.Plugin.PublicTv.sln
python3 tools/package.py src/Jellyfin.Plugin.PublicTv/bin/Release/net10.0/Jellyfin.Plugin.PublicTv.dll https://example.com/publictv_1.0.3.1.zip
```

`tools/mock_sources.py` starts local dummy sources (M3U, Xtream Codes API, TVHeadend; user `demo`, password
`demo`) with generated test-pattern streams, dead channels and XMLTV – for testing without any real provider.
`/m3u/broken.m3u` is a source with one working, four dead (404/410) and one flaky (503) channel,
`/m3u/big.m3u` a source with 12,000 channels with country prefixes, `/m3u/countries.m3u` a small source for rule
tests (`/control/extra?n=N` adds new channels).

## Changelog

* **1.0.3.1** – built-in channel logos load from Wikimedia Commons only; saving the channel list is a field-wise merge (background checks and replacements never cause
  "changed meanwhile"); dead main channels from before 1.0.3.0 get their replacement; separator rows of providers are
  ignored (not taken over, checked or grouped).
* **1.0.3.0** – one row per duplicate group with variants, automatic replacement of dead main channels, multi-select
  filters with country names, "enable/disable all matches", bulk actions on whole groups.
* **1.0.2.0** – country/group selection when adding or editing a source (preview, nothing stored before saving,
  applied to new channels on refresh); bulk editing: filter bar (text/regex, source, group, country, status), paging, select all /
  shift-click, bulk disable/enable/group/move with confirmation and undo, saved rules for new channels; disabled
  channels are not checked and are removed from Jellyfin's channel list right away.
* **1.0.1.0** – dead channels disappear quickly: immediate check of a source's channels after adding/saving/
  refreshing it, 404/410/unknown host (and 401/403 with a working login) count as dead at once, failed playback
  triggers a check of that channel, shared check queue (max. 8 overall, 1–2 per source), dead channels are
  removed from Jellyfin's channel list right away, per-source check status on the config page.
* **1.0.0.0** – first release.

## License

GPL-3.0-only (Jellyfin.Controller/Jellyfin.Model, which this plugin links against, are GPL-3.0-only). See `LICENSE`.

---

<a id="deutsch"></a>
# Public TV – Jellyfin-Plugin (Deutsch)

Frei empfangbare öffentlich-rechtliche Sender **und eigene Quellen** als eine aufgeräumte, sortierbare
Live-TV-Senderliste für Jellyfin 12.4+.

* **Vorlage** (nur beim ersten Start eingespielt): offizielle Livestreams von Das Erste, ZDF, ZDFneo, ZDFinfo,
  3sat, arte, ONE, phoenix, tagesschau24, KiKA, ARD alpha und den Dritten (NDR, Radio Bremen, WDR, BR, HR, MDR,
  rbb, SWR, SR; DW English ausgeblendet). Jeder Sender genau einmal, HD bevorzugt, nur Sender-eigene URLs.
* **Eigene Quellen**: M3U (optional mit Benutzer/Passwort), Xtream-Codes-kompatibler Server, TVHeadend.
* **Alles bearbeitbar**: Sender hinzufügen/löschen, Name, Stream-URL, Ersatz-URLs, Logo, EPG-ID, feste
  Kanalnummer, Gruppe, Kategorie, sichtbar; Sortieren per Drag & Drop (auch Touch), Suche, Filter.
  Plugin-Updates überschreiben deine Liste nie („Fehlende Vorlagen-Sender ergänzen“ und „Auf Standard
  zurücksetzen“ nur auf Knopfdruck).
* **Programmführer** aus den offiziellen ARD- und ZDF-Programmschnittstellen sowie aus dem XMLTV der Quellen.
* **Duplikat-Erkennung**: gleicher Name (ohne HD/FHD usw.) → nur einer sichtbar, wählbar welcher.
* **Senderprüfung** (geplante Aufgabe, Standard täglich 05:15, Intervall einstellbar): prüft echte Daten (HLS bis
  zum Segment bzw. MPEG-TS-Bytes). Tote Sender werden **automatisch aus Tuner und Programmführer ausgeblendet**
  und wieder eingeblendet, sobald sie laufen. Pro Sender „trotzdem anzeigen“. Ersatz-URLs werden automatisch
  aktiviert.
* **Tote Sender verschwinden schnell:** Geprüft wird zusätzlich **sofort nach dem Hinzufügen, Speichern oder
  Aktualisieren einer Quelle** (nur deren Sender, im Hintergrund) und **wenn die Wiedergabe scheitert** (Stream-
  Endpunkt des Plugins kann den Sender nicht öffnen → Einzelprüfung, höchstens 1× pro Minute je Sender; direkt
  abgespielte Sender bei ausgeschaltetem Qualitäts-Proxy sieht das Plugin nicht).
  HTTP 404/410 und unbekannter Host (DNS) → **sofort tot**; 401/403 eines Quellen-Senders → sofort tot, wenn die
  Anmeldung der Quelle funktioniert und gerade kein Sender der Quelle läuft (sonst vorübergehend, z. B.
  Verbindungslimit des Anbieters). Zeitüberschreitung, Verbindungsabbruch, 5xx/429/509, kaputtes Segment →
  vorübergehend, tot erst nach N Fehlschlägen in Folge (Standard 2). Erfolg blendet den Sender wieder ein.
  Ein toter Sender wird **sofort aus Jellyfins Senderliste entfernt** (nicht erst nach dem minutenlangen
  „Programmführer aktualisieren“ bei großen Listen); danach folgt eine Programmführer-Aktualisierung.
* **Lastgrenzen:** gemeinsame Prüf-Warteschlange, höchstens *Parallele Prüfungen* (1–8, Standard 4) gleichzeitig,
  je Quelle 1–2 (Standard 1); Quellen kommen abwechselnd dran, eine neue Quelle wartet also nicht auf eine große
  mit tausenden Sendern. Prüfungen einer Quelle pausieren, solange einer ihrer Sender über das Plugin läuft.
  Timeout je Sender (Standard 20 s). Die Konfigseite zeigt je Quelle „Prüfung läuft (N offen)“ und „N tot
  ausgeblendet“.
* **Beste Qualität**: aus HLS-Master-Playlists bekommt Jellyfin nur die beste Variante mit Hauptton.
* **Senderauswahl beim Hinzufügen einer Quelle:** „Laden & Sender auswählen“ lädt die Quelle (Login-Prüfung,
  Liste holen, nichts speichern, nichts in Jellyfin eintragen) und zeigt die erkannten Länder mit Senderanzahl
  (z. B. DE 2.140 · UK 1.830 · US 3.200 · Sonstige), aufklappbar bis zu den Gruppen/Kategorien. Übernommen werden
  nur die angehakten – die anderen werden weder gespeichert noch geprüft noch in Jellyfin angelegt; die
  Sofortprüfung läuft nur über die gewählten. Die Auswahl wird an der Quelle gespeichert und bei jedem Aktualisieren
  angewandt (neue Sender eines angehakten Landes inkl. neuer Gruppen kommen dazu, der Rest nicht). „Bearbeiten“
  öffnet denselben Dialog; Abwählen entfernt die Sender. Ohne diesen Schritt wird wie bisher alles übernommen.
* **Duplikate/Varianten:** gleichnamige Sender (HD/FHD/4K/HEVC/SD und Klammerzusätze egal) bilden eine Gruppe; die
  Liste zeigt **eine Zeile pro Gruppe** (den Hauptsender). „+3 Varianten“ klappt die übrigen mit Quelle, Qualität
  und Status auf, mit „als Hauptsender verwenden“ (übernimmt Position, Nummer, Logo, EPG; die Wahl wird gemerkt).
  **Automatischer Ersatz:** Ist der Hauptsender tot, werden (nur dann) die Varianten geprüft – beste Qualität zuerst,
  bei Wiedergabefehler vorrangig – und die beste funktionierende (höchste Auflösung bis zur eingestellten Grenze)
  wird Hauptsender mit Logo, Nummer, Position und EPG-Zuordnung des alten. Läuft der alte wieder, wird nicht
  zurückgetauscht – außer er war manuell gewählt (solche prüft die geplante Senderprüfung mit). Schon vorher tote
  Hauptsender werden beim Serverstart und nach jeder Senderprüfung nachgeholt. Massenaktionen auf
  eine Gruppenzeile wirken auf die ganze Gruppe („aktivieren“ zeigt einen Sender der Gruppe).
* **Trennzeilen** der Anbieter („☰☰☰☰ UK┃ MOTOR SPORTS ☰☰☰☰“, „##### DE #####“, „----- SPORT -----“, „★★★ …“:
  keine Buchstaben/Ziffern, überwiegend Rahmenzeichen, Rahmen an beiden Enden oder 3+ Rahmenzeichen am Anfang/Ende;
  normale Satzzeichen wie `( ) [ ] & + : /` zählen nie) sind keine Sender: werden nicht übernommen (vorhandene
  verschwinden beim nächsten Quellen-Abruf), nicht geprüft, nicht gruppiert und in der Quellen-Auswahl nicht
  mitgezählt. Statusfilter „Trennzeilen“ zeigt sie zum Ansehen.
* **Massenbearbeitung:** Filterleiste über der Senderliste – Text (Teil des Namens, Groß/klein egal, Schalter
  „Regex“), Quellen, Gruppen und Länder als Mehrfachauswahl mit Anzahl, Suchfeld, Alle/Keine/Umkehren (z. B. DE, AT,
  CH, UK anhaken, „Umkehren“, dann „Alle Treffer deaktivieren“), Länder mit Klarnamen (erkannt aus Präfixen wie
  `UK|`, `UK:`, `UK┃`, `[UK]`, `USA|` oder aus der Gruppe; `GB` und `EN` (englischsprachig) = `UK`, `KU` = Kuwait),
  Status (aktiv, deaktiviert, tot, Duplikate). Trefferzahl zählt Duplikatgruppen einmal; „Alle Treffer aktivieren/
  deaktivieren“ wirkt auf alles, was der Filter zeigt. Trefferzahl, Seiten à 200 Sender (flüssig auch bei zehntausenden),
  Checkboxen, Shift-Klick für Bereiche, „Alle Treffer auswählen“. Aktionen: deaktivieren, aktivieren, in Gruppe,
  an Anfang/ans Ende – jeweils ein Aufruf, ab 50 Sendern mit Rückfrage, letzte Massenaktion rückgängig machbar.
  Sortieren per Drag & Drop nur ohne Filter (innerhalb der Seite).
* **Regeln:** „Als Regel speichern“ merkt sich Text/Quelle/Gruppe/Land; neue Sender, die beim Quellen-Abruf
  dazukommen und passen, starten deaktiviert (z. B. „Land UK“). Bestehende Sender ändert eine Regel nicht (beim
  Speichern wird angeboten, die aktuellen Treffer gleich mit zu deaktivieren). Regeln stehen unter der Senderliste
  und sind löschbar.
* **Mehrere Fenster/Admins:** Speichern schickt nur die eigenen Änderungen (feldweise, mit dem Stand beim Laden).
  Abgelehnt wird nur ein Feld, das jemand anderes am selben Sender inzwischen geändert hat; alles andere wird
  übernommen. Prüfergebnisse, tot/ok, automatischer Ersatz und Änderungen an anderen Sendern blockieren nie.
  „Rückgängig“ betrifft nur die Sender der letzten Massenaktion.
* **Deaktivierte Sender** stehen weder in Jellyfins Senderliste/Programmführer noch in der Senderprüfung; per
  Massenaktion deaktivierte verschwinden sofort aus Jellyfins Senderliste.
* **Import/Export** als JSON oder M3U; Konfigseite Deutsch/Englisch, Design neutral oder Schwarz/Gold,
  Anzeigename frei wählbar.

**Rechtlicher Hinweis:** Das Plugin enthält keine Inhalte und keine Streams; die Vorlage verweist nur auf die
offiziellen, frei empfangbaren Livestreams der öffentlich-rechtlichen Sender. Nur Quellen nutzen, für die du
Empfangsrechte hast (freie ÖR-Livestreams, eigener TVHeadend, eigenes Abo). Die meisten ÖR-Streams sind auf
Deutschland (teils DACH) beschränkt. Senderlogos sind Marken der jeweiligen Sender; die Vorlage lädt sie von
Wikimedia Commons, sie sind nicht Teil dieses Repos und nicht von dessen Lizenz erfasst.

**Installation über das Plugin-Repository (empfohlen):** *Dashboard → Plugins → Repositories* → Repository
hinzufügen, Name `Public TV`, URL `https://raw.githubusercontent.com/wsimon1982/jellyfin-plugin-publictv/main/manifest.json`; danach im Katalog **Public TV** installieren und Jellyfin neu starten.

**Manuelle Installation:** ZIP aus den [Releases](https://github.com/wsimon1982/jellyfin-plugin-publictv/releases) laden, Jellyfin stoppen, `Jellyfin.Plugin.PublicTv.dll` nach `<config>/plugins/PublicTv_1.0.3.1/`
kopieren (beim Update den alten Ordner `PublicTv_*` entfernen; Senderliste und Quellen bleiben), Jellyfin starten. Tuner und Programmführer werden automatisch eingetragen; Bearbeitung unter
*Dashboard → Plugins → Public TV*.

**Sicherheit:** Quellen-URL, Benutzer, Passwort und EPG-URL liegen AES-256-GCM-verschlüsselt in der
Plugin-Konfiguration (Schlüssel getrennt, Rechte 600), werden nie an den Browser zurückgegeben und nie geloggt.
Streams von Quellen laufen über einen Plugin-Proxy mit Zugriffsschlüssel; in der M3U stehen keine Zugangsdaten.
Exporte enthalten keine Zugangsdaten.

**Rückweg:** Konfigseite → „Aus Jellyfin austragen“, Jellyfin stoppen, `<config>/plugins/PublicTv_*` löschen
(optional auch `configurations/Jellyfin.Plugin.PublicTv.xml` und `configurations/PublicTv/`), Jellyfin starten.

**Änderungen:** 1.0.3.1 – Senderlogos der Vorlage nur noch von Wikimedia Commons, Speichern feldweise (keine „inzwischen geändert“-Sperre mehr durch Prüfungen/Ersatz),
Ersatz für schon vorher tote Hauptsender, Trennzeilen der Anbieter werden ignoriert. 1.0.3.0 – eine Zeile pro Duplikatgruppe mit Varianten, automatischer Ersatz toter Hauptsender,
Mehrfachauswahl-Filter mit Ländernamen, „Alle Treffer aktivieren/deaktivieren“. 1.0.2.0 – Länder-/Gruppenauswahl beim Hinzufügen/Bearbeiten einer Quelle, Massenbearbeitung (Filterleiste, Seiten, Auswahl, Massenaktionen mit Rückfrage und
Rückgängig, Regeln für neue Sender; deaktivierte Sender werden nicht geprüft). 1.0.1.0 – tote Sender verschwinden schnell (Sofortprüfung neuer/geänderter Quellen, 404/410/DNS
sofort tot, Prüfung bei Wiedergabefehler, Prüf-Warteschlange mit Lastgrenzen, Sofort-Entfernung aus Jellyfins
Senderliste, Prüfstatus je Quelle). 1.0.0.0 – erste Version.

**Lizenz:** GPL-3.0-only.
