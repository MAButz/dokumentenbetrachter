# Dokumentenbetrachter

Ein schlanker Betrachter für PDF- und Word-Dokumente (DOCX) für **Windows** und **Android**, gebaut mit .NET 10 und
[Avalonia UI](https://avaloniaui.net/).

## Über das Projekt

Vorbild ist der GNOME-Dokumentenbetrachter ([Evince](https://gitlab.gnome.org/GNOME/evince)),
den es nur für Linux gibt. Dieses Projekt bringt dessen Idee – ein schneller, aufgeräumter
Betrachter ohne Ballast – mit einer gemeinsamen Codebasis auf Windows und Android. Es ist eine
Neuimplementierung nach dem Aufbau von Evince (Dokumentschicht, Seitenansicht, Oberfläche),
kein Port des Quelltexts: Die Oberfläche ist in Avalonia geschrieben, das Rendern übernimmt
[PDFium](https://pdfium.googlesource.com/pdfium/), die PDF-Bibliothek aus Chromium.

Unterstützt werden PDF-Dateien und Word-Dokumente (.docx). Word-Dateien werden nicht nach PDF
umgewandelt, sondern von einem eigenen Backend direkt gelesen, umbrochen und gezeichnet. Die
Dokumentschicht ist so angelegt, dass weitere Formate als eigenes Backend ergänzt werden können.

## Funktionen

- Fortlaufende Seitenansicht mit Zoom, Einpassen (Breite / ganze Seite) und Drehen
- Seitenleiste mit Vorschaubildern und Inhaltsverzeichnis; Einträge springen an die genaue Stelle
- Links im Dokument: Sprünge innerhalb des PDFs, Web- und Mail-Adressen (auch wenn sie nur als Text dastehen)
- Suche mit Treffermarkierung
- Text markieren und kopieren (Maus; auf Android langer Druck und Anfasser)
- PDF-Formulare ausfüllen (Textfelder, Kontrollkästchen, Auswahllisten) und speichern
- Drucken (Windows: eigener Dialog mit Seitenvorschau; Android: System-Druckdienst)
- Teilen (Windows-Teilen-Dialog bzw. Android-Share-Sheet)
- Passwortgeschützte PDFs, „Öffnen mit“ aus anderen Apps
- Eigenschaften des Dokuments: Metadaten, PDF-Version, Seitengröße, Sicherheit, verwendete Schriftarten
- Digitale Signaturen prüfen: Bei signierten PDFs erscheint oben links ein Schild, gefärbt nach dem Ergebnis
  (grün gültig, orange unverändert, aber Unterzeichner nicht bestätigt, rot ungültig). Ein Klick darauf öffnet
  am rechten Rand die Einzelheiten je Signatur –
  Inhalt unverändert oder nicht, Unterzeichner, Zeitpunkt, Aussteller, Vertrauen in das Zertifikat
- Word-Dokumente (.docx) ansehen: Absätze und Formatvorlagen, Listen, Tabellen, Bilder, Links,
  Inhaltsverzeichnis aus den Überschriften; Suche, Text markieren und Drucken wie bei PDF
- Menü passend zum Gerät: auf dem Handy als Blatt vom unteren Rand, am PC als Liste
- Helles und dunkles Design nach Systemeinstellung

## Installieren

Fertige Pakete stehen unter **Releases**:

- **Windows (x64):** ZIP entpacken und `Dokumentenbetrachter.exe` starten. Es ist keine
  .NET-Installation nötig.
- **Android:** die APK-Datei auf dem Gerät öffnen und die Installation aus unbekannter
  Quelle erlauben. Die APK ist mit einem Entwicklungsschlüssel signiert, nicht für den
  Play Store. Um PDFs standardmäßig mit der App zu öffnen: Menü ⋮ → „Als Standard-App …“.
  Android kennt dafür keinen Schalter; die App zeigt, welche App gerade zuständig ist, und
  führt zum passenden Schritt (Auswahldialog bzw. Einstellungen der anderen App).

## Bedienung in Kürze

| Aktion | Windows | Android |
| --- | --- | --- |
| Öffnen (PDF, DOCX) | Menü ⋮ oder Strg+O | Menü ⋮ oder „Öffnen mit“ |
| Zoomen | Strg+Mausrad, Strg+Plus/Minus | Zwei-Finger-Zoom |
| Suchen | Strg+F | Lupe |
| Text markieren | Ziehen, Doppelklick, Strg+A | Langer Druck, Anfasser ziehen |
| Kopieren | Strg+C | „Kopieren“ in der Leiste unten |
| Formularfeld ausfüllen | Feld anklicken | Feld antippen |
| Drucken, Teilen, Speichern | Menü ⋮ (Strg+P, Strg+S) | Menü ⋮ |

## Selbst bauen

Voraussetzungen: .NET 10 SDK, für Android zusätzlich der Workload `android`
(`dotnet workload install android`).

```
dotnet run --project Dokumentenbetrachter.Desktop
dotnet build Dokumentenbetrachter.Android -t:Install
```

Release-Pakete:

```
dotnet publish Dokumentenbetrachter.Desktop -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true
dotnet publish Dokumentenbetrachter.Android -c Release
```

Die Versionsnummer steht in `Directory.Build.props`.

## Aufbau

| Projekt | Inhalt |
| --- | --- |
| `Dokumentenbetrachter` | Gemeinsamer Code: Dokumentschicht (`Documents`: PDF-Backend auf PDFium, eigenes DOCX-Backend), Seitenansicht (`Controls/DocumentView`), Oberfläche |
| `Dokumentenbetrachter.Desktop` | Start für Windows (auch Linux/macOS, dort ohne Drucken/Teilen), Windows-Druckdialog |
| `Dokumentenbetrachter.Android` | Start für Android, Druckdienst, Teilen, „Öffnen mit“ |

Weitere Dateiformate lassen sich als Backend über `IDocument` und `DocumentFactory` ergänzen.

## Bekannte Grenzen

- Keine Anmerkungen, keine Doppelseitenansicht
- Word: nur .docx (kein altes .doc), nur ansehen. Der Umbruch ist ein eigener und kann von Word abweichen
  (Zeilen- und Seitenwechsel an anderer Stelle). Nicht dargestellt werden Kopf- und Fußzeilen, Fußnoten,
  Kommentare, Formen/Diagramme, frei platzierte Bilder (sie stehen in der Zeile) und mehrspaltiger Satz.
  Fehlt eine Schrift auf dem Gerät, wird eine ähnliche genommen
- Windows druckt Seiten als Bild mit höchstens 300 dpi
- Signaturen: Zertifikate werden gegen den Zertifikatspeicher des Geräts geprüft, ohne Internetabfrage –
  also keine Sperrprüfung (CRL/OCSP) und keine eigene Liste qualifizierter Vertrauensdienste (EU Trusted List).
  Signieren selbst ist nicht möglich; eine gespeicherte Kopie mit ausgefüllten Feldern verliert die Signaturen
- Text markieren setzt eine Textebene im PDF voraus (gescannte Seiten ohne OCR haben keine)

## Lizenz

MIT-Lizenz, siehe [LICENSE](LICENSE).

## Verwendete Komponenten

- Avalonia UI – MIT-Lizenz
- PDFium (Binärpakete von [bblanchon/pdfium-binaries](https://github.com/bblanchon/pdfium-binaries)) – BSD-3-Clause / Apache-2.0
- SkiaSharp (zeichnet die Word-Seiten) – MIT-Lizenz
- System.Security.Cryptography.Pkcs aus .NET (Signaturprüfung) – MIT-Lizenz
- CommunityToolkit.Mvvm – MIT-Lizenz
