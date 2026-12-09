# Plex Bridge für Jellyfin

Plex Bridge bringt Filme und Serien von Plex Media Server in die normalen Bibliotheken von Jellyfin. Auf dem Fernseher, Handy oder im Browser meldest du dich mit deinem Jellyfin-Konto an. Jellyfin streamt vom Plex-Server und transcodiert bei Bedarf. Der Wiedergabefortschritt bleibt in Jellyfin.

## Installieren

1. Kopiere die Manifest-URL des GitHub-Repositories.

   ```text
   https://github.com/edlixstudios/jellyfin-x-plex/releases/latest/download/manifest.json
   ```

2. Öffne in Jellyfin ab Version 12.0 **Dashboard → Plugins → Repositories**. Füge die URL als Repository hinzu.
3. Öffne den **Katalog**, installiere **Plex Bridge** und starte den Jellyfin-Server neu.
4. Öffne **Dashboard → Plugins → Plex Bridge** und klicke **Plex verbinden**. Öffne die angezeigte Plex-Anmeldung in einem zweiten Tab und bestätige die Verknüpfung.
5. Kehre zum Dashboard zurück, wähle deine Film- und Serienbibliotheken und klicke **Auswahl speichern und importieren**. Nach dem Scan erscheinen sie unter **Meine Medien**.

Jellyfin benutzt die gleiche Repository-URL für spätere Updates. Voraussetzung ist, dass der Jellyfin-Server Plex Media Server direkt über eine von Plex gemeldete HTTPS-Adresse unter `plex.direct` erreicht. Plex Relay, öffentliche Plex-Streamingangebote und Musik sind nicht enthalten. Bei mehreren Plex-Versionen wählt die erste Plugin-Version eine vollständige Videodatei pro Titel aus.

## Zugriff und Betrieb

- Das Plugin verbindet genau ein Plex-Konto. Die Jellyfin-Bibliotheksfreigaben gelten auch für importierte Plex-Bibliotheken. Ein Jellyfin-Benutzer mit Zugriff auf alle Bibliotheken erhält deshalb auch Zugriff auf die Plex-Importe.
- Der automatische Import läuft alle sechs Stunden. **Jetzt synchronisieren** aktualisiert die Auswahl sofort. Wenn Plex vorübergehend nicht erreichbar ist, bleibt der letzte verfügbare Katalog sichtbar.
- Plex-Tokens, Bibliotheksdaten und die Schlüssel zur Token-Verschlüsselung liegen unter `plugins/configurations/plex-bridge` im Jellyfin-Konfigurationsverzeichnis. Dieses Verzeichnis gehört zu einer Sicherung der Jellyfin-Konfiguration.
- **Plex trennen** löscht die lokale Anmeldung und entfernt die vom Plugin erzeugten Bibliotheken. Die Plex-Mediendateien liegen weiter auf dem Plex-Server.

## Bauen und prüfen

```bash
dotnet build Jellyfin.Plugin.PlexBridge -c Release
python3 -m unittest discover -s tests -p 'test_*.py'
python3 tests/integration.py
```

Der Integrationstest verwendet Docker, FFmpeg und OpenSSL. Er startet standardmäßig Jellyfin 12.4 (mit `JELLYFIN_TEST_VERSION=12.0` auch Jellyfin 12.0) und einen TLS-Testserver, installiert das ZIP über den Katalog und spielt ein Update ein. Dafür sind keine persönlichen Plex-Zugangsdaten erforderlich. Mit installiertem Chrome und dem Node-Modul `playwright` prüft `PLEX_BRIDGE_BROWSER_TEST=1 python3 tests/integration.py` zusätzlich die Dashboard-Seite und Wiedergabe in Jellyfin Web.

Ein stabiler Versions-Tag im Format `v0.1.0.0` löst die Veröffentlichung durch GitHub Actions aus. Der Workflow übernimmt die bisherigen Versionen aus dem letzten stabilen Manifest. Jeder ZIP-Link zeigt auf ein konkretes Release, und die Katalog-URL bleibt bei einem Update gleich.
