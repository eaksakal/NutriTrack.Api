# KI-Erfassung über eine Warteschlange – Design

Stand: 2026-12-20

## Absicht

Heute wartet die KI-Erfassung synchron auf die Antwort, bis zu 45–90 s pro Anbieter. Bis dahin muss die App
offen bleiben. Ist keine KI erreichbar, ist die Eingabe verloren, oder man muss sie später noch einmal tippen.

Ziel: Text eingeben, abschicken, App zu. Der Server merkt sich den Text und wertet ihn aus, sobald eine KI
erreichbar ist. Das Ergebnis landet als „ungeprüfte“ Einträge direkt in den Mahlzeiten auf der Startseite.
Dort geht der Nutzer drüber: bestätigen, einzeln korrigieren oder der KI eine Rückmeldung schreiben, die
den Auftrag neu rechnen lässt.

## Ziele

- Die Eingabe ist sofort gespeichert. Es gibt keine Wartezeit, und die App kann geschlossen werden.
- Ist keine KI erreichbar, wird es automatisch später erneut versucht. Nichts geht verloren, auch nicht bei
  Neustart, Deploy oder Autoheal.
- Ergebnisse erscheinen in der Mahlzeitenliste des Zieltags, sichtbar als „prüfen“ markiert.
- Ungeprüfte Einträge **zählen sofort** in die Tages- und Periodensummen (Entscheidung des Nutzers).
- Rückmeldung an die KI pro Eingabe („war die große Portion“, „Haferdrink statt Milch“). Der Auftrag läuft
  erneut über die Warteschlange und ersetzt seine bisherigen Einträge.

## Nicht-Ziele

- Keine Push-Benachrichtigung, wenn ein Auftrag fertig ist.
- Keine Offline-Erfassung im Browser: Das Abschicken selbst braucht Verbindung zum Server.
- Keine neue Infrastruktur (kein Redis, kein separater Worker-Container, kein Hangfire).

## Anti-Ziele

- Eingaben, die stillschweigend verschwinden. Ein endgültig gescheiterter Auftrag muss sichtbar bleiben,
  bis der Nutzer ihn verwirft oder neu anstößt.
- Doppelte Einträge, wenn ein Auftrag nach einem Absturz oder Retry erneut läuft.
- Eine Rückfrage der KI, die irgendwo hängt, ohne dass der Nutzer sie sieht.

## Rahmenbedingungen

- .NET 10 Minimal API mit SQLite (WAL, ein Schreiber, busy_timeout 30 s). Hintergrundarbeit läuft als
  `BackgroundService` im bestehenden Prozess. Schreibvorgänge müssen kurz bleiben, der KI-Aufruf also
  außerhalb einer Transaktion.
- Bestehende Anbieterkette (ollama → openrouter → gemini) samt Timeouts, `AiMealAssistant.ParseAsync`,
  `AiFailureRecorder` und `AiRateLimiter` werden wiederverwendet, nicht neu gebaut.
- Der Gesprächsverlauf ist auf `MAX_MESSAGES = 10` begrenzt, Nachrichten auf 2000 Zeichen.

## Ansätze

| Ansatz | Bewertung |
|---|---|
| **Warteschlange in der Datenbank + `BackgroundService`** (gewählt) | Überlebt Neustarts, läuft ohne offene App und ohne neue Infrastruktur. |
| Warteschlange im Browser (localStorage / Service Worker) | Verworfen: Sie läuft nur bei offener App, und iOS hat keine Background Sync. Genau das soll wegfallen. |
| Warteschlange nur im Arbeitsspeicher (`Channel<T>`) | Verworfen: Offene Aufträge gingen bei jedem Deploy, Neustart oder Autoheal verloren. |

Der Nutzer hat der Richtung zugestimmt.

## Entwurf

### Datenmodell

Neue Entität **`AiMealJob`**:

| Feld | Bedeutung |
|---|---|
| `Id`, `UserId` | |
| `Date` (DateOnly) | Zieltag, den das Overlay mitgibt (wie heute `date`) |
| `Time` (TimeOnly) | Zeitpunkt der Eingabe, wird zur `Time` der erzeugten Einträge |
| `MessagesJson` | Gesprächsverlauf (`ChatMessage[]`, role/text), max. 10 |
| `Status` | `Pending`, `Processing`, `Done`, `NeedsInput`, `Failed` |
| `Attempts`, `NextAttemptAt`, `LastError` | für Wiederholungen |
| `Notice` | Hinweis der KI (z. B. Liste gekappt) |
| `CreatedAt`, `UpdatedAt` | |

**`MealEntry`** bekommt zwei Felder:

- `AiJobId` (Guid?, FK, `OnDelete: SetNull`)
- `NeedsReview` (bool, Standard `false`)

Bestehende Einträge bleiben unverändert (`false`/`null`). Dazu gehört eine EF-Migration.

### Ablauf

1. **Abschicken:** `POST /api/ai/jobs { date, text }` legt einen `Pending`-Auftrag an und antwortet sofort
   mit `202`. Das Overlay schließt sich mit „Gespeichert – wird ausgewertet“.
2. **Worker:** Ein `BackgroundService` holt fällige Aufträge (`Pending` und `NextAttemptAt <= jetzt`) einzeln
   nacheinander. Er setzt `Processing` und ruft `AiMealAssistant.ParseAsync` außerhalb einer Transaktion auf.
   Danach schreibt er das Ergebnis in **einer** kurzen Transaktion.
   - Er wacht alle 15 s auf und zusätzlich sofort per Signal, wenn ein Auftrag eingereiht wird.
   - Beim Start setzt er hängengebliebene `Processing`-Aufträge zurück auf `Pending`.
3. **Ergebnis „Items“:**
   - Zuerst werden alle bisherigen Einträge mit dieser `AiJobId` gelöscht. Damit sind Retry und Feedback
     idempotent.
   - Danach wird pro Posten ein `MealEntry` angelegt, mit `NeedsReview = true`, `AiJobId`, `Date` und `Time`
     des Auftrags sowie dem `MealType` der KI:
     - `history` → gleiche Logik wie `/repeat`, also derselbe FoodItem
     - `openfoodfacts` → Kandidat 0
     - sonst `estimate`
     - Die Find-or-create-Logik aus `MealEndpoints` wird dafür in einen Service gezogen, der von Endpoint
       und Worker gemeinsam genutzt wird.
   - Zum Schluss hängt der Worker eine Assistenten-Nachricht mit einer Zusammenfassung an den Verlauf an
     („Erfasst: Brötchen 120 g, Butter 10 g …“), damit spätere Rückmeldungen Kontext haben. Status: `Done`.
4. **Ergebnis „Rückfrage“:** Für den Hintergrundmodus bekommt der Prompt die Anweisung, lieber zu schätzen
   als zu fragen. Fragt die KI trotzdem, wird die Frage als Assistenten-Nachricht gespeichert und der Status
   auf `NeedsInput` gesetzt. Die Startseite zeigt die Frage, und die Antwort des Nutzers läuft wie Feedback.
5. **Fehler:** Wiederholung mit Backoff (1, 5, 15, 30 min, danach stündlich).
   - Bei Quota/429 wird mindestens 30 min gewartet.
   - Nach 24 h ohne Erfolg wird der Auftrag `Failed`.
   - Jeder Fehlschlag wird wie heute über `AiFailureRecorder` protokolliert.
   - Ist kein Anbieter konfiguriert, bleibt der Auftrag `Pending` und wird nicht als Fehlschlag gezählt.
6. **Feedback:** `POST /api/ai/jobs/{id}/feedback { text }` hängt eine Nutzer-Nachricht an, kürzt den
   Verlauf auf 10 und setzt `Pending` mit `Attempts = 0`. Beim nächsten Lauf werden die alten Einträge
   ersetzt (Schritt 3). Manuelle Änderungen an Einträgen dieses Auftrags gehen dabei verloren. Darauf weist
   der Hinweistext am Feedbackfeld hin.
7. **Bestätigen:** `POST /api/ai/jobs/{id}/confirm` setzt `NeedsReview = false` für alle Einträge des
   Auftrags.
8. **Verwerfen/Neu anstoßen:**
   - `DELETE /api/ai/jobs/{id}` löscht den Auftrag samt seinen ungeprüften Einträgen.
   - `POST /api/ai/jobs/{id}/retry` setzt einen `Failed`-Auftrag zurück auf `Pending`.
9. **Abfrage:** `GET /api/ai/jobs` liefert **alle** offenen Aufträge des Nutzers, unabhängig vom Tag.
   Offen ist alles außer `Done` mit vollständig bestätigten oder gelöschten Einträgen. Pro Auftrag kommen
   mit: Zieltag, Ursprungseingabe (erste Nutzer-Nachricht), Status, letzte Frage bzw. Fehler und `entryIds`.
   Zusätzlich liefert die Summary pro Eintrag `needsReview` und `aiJobId`.

### Startseite (Mahlzeiten)

```
Mahlzeiten                                   2 zu prüfen
┌───────────────────────────────────────────────────────┐
│ ⏳ „2 Brötchen mit Butter und Kaffee“                  │
│    wird ausgewertet …                                 │
├───────────────────────────────────────────────────────┤
│ ✎ „Spaghetti Bolognese, große Portion“      [prüfen]   │
│    Spaghetti gekocht 300 g · 450 kcal                 │
│    Bolognese-Sauce 150 g · 180 kcal                   │
│    [✓ Passt]  [Rückmeldung an KI …]  [Verwerfen]      │
├───────────────────────────────────────────────────────┤
│ ? „Müsli“ – KI fragt: Mit Milch oder Joghurt?          │
│    [Antworten …]                                      │
├───────────────────────────────────────────────────────┤
│ ⚠ „Proteinriegel XY“ – KI nicht erreichbar seit 24 h   │
│    [Erneut versuchen]  [Verwerfen]                    │
└───────────────────────────────────────────────────────┘
Frühstück ▾
  Brötchen 120 g  [prüfen]   …   (normale Zeile, Badge)
```

- Oben in der Mahlzeitenliste steht ein Block „KI-Eingaben“. Er zeigt **immer alle offenen Aufträge**,
  egal welcher Tag angezeigt wird (Entscheidung des Nutzers). Jede Karte nennt ihren Zieltag („gestern“,
  „Mo 14.12.“). Aufträge eines anderen Tags zeigen ihre Posten aus den Job-Daten; ein Tipp auf das Datum
  springt zu diesem Tag.
- Einträge mit `NeedsReview` stehen zusätzlich normal in ihrer Mahlzeitengruppe, mit dem Badge „prüfen“.
  Bearbeiten und Löschen funktionieren wie bisher. Einzelnes Bearbeiten bestätigt den Auftrag nicht.
- Solange irgendein Auftrag `Pending` oder `Processing` ist, wird alle 10 s neu geladen, außerdem beim
  Zurückkehren in den Tab (`visibilitychange`).

### Eingabe

`AiEntryPage` wird auf das Einreihen umgestellt: Textfeld und Senden-Knopf bleiben, danach kommt eine
Bestätigung, und das Overlay schließt sich. Das synchrone Chat- und Bestätigungsformular entfällt, damit es
nur einen Weg gibt. Die Prüfung findet auf der Startseite statt.

## Festgelegt vom Nutzer

- Warteschlange auf dem Server.
- Ungeprüfte Einträge zählen sofort.
- Rückmeldung an die KI, nicht nur manuelle Korrektur.
- Der Block „KI-Eingaben“ zeigt alle offenen Aufträge aller Tage, jeweils mit Datum.

## Eigene Entscheidungen (korrigierbar)

- Der synchrone Modus wird vollständig ersetzt.
- Rückfragen werden als Status `NeedsInput` gelöst statt verboten.
- Backoff-Werte, das 24-h-Limit und das 10-s-Polling.
- Feedback ersetzt alle Einträge des Auftrags, auch manuell geänderte.
- Ratenbegrenzung: Einreihen und Feedback verbrauchen je einen Platz im bestehenden `AiRateLimiter`
  (30/h). Automatische Retries des Workers verbrauchen keinen. Zusätzlich gelten höchstens 20 offene
  Aufträge pro Nutzer.

- **Race-Fälle:** Kommen Feedback, Löschen oder Bestätigen, während der Auftrag `Processing` ist, prüft der
  Worker vor dem Schreiben, ob der Auftrag noch existiert und nicht verändert wurde (`UpdatedAt`). Wenn doch,
  verwirft er sein Ergebnis. Bei Feedback läuft der Auftrag danach erneut.
- **Schema-Fehler** (die KI liefert Unbrauchbares) laufen durch denselben Backoff wie Erreichbarkeitsfehler.
- **Verlaufsbezug:** Einträge des eigenen Auftrags werden aus dem `MealHistoryContext` ausgeschlossen, sonst
  bezieht sich die KI beim Feedback auf ihr eigenes Ergebnis.
- **Bezugsdatum:** Relative Angaben („gestern“, „heute Morgen“) beziehen sich auf den Eingabezeitpunkt
  (`CreatedAt`) und nicht auf den Verarbeitungszeitpunkt. Der Prompt bekommt dieses Datum mit.
- `POST /api/ai/parse-meal` bleibt bestehen (Umsetzung): Die Oberfläche nutzt ihn nicht mehr, aber rund 40 Tests sichern `AiMealAssistant` über ihn ab.

## Dem Umsetzer überlassen

- Name und Form der DTOs.
- Genaues Polling- und Signal-Muster im Worker.
- Styling der Karten im bestehenden Dashboard-Stil.
- Aufräumen alter, vollständig erledigter Aufträge (z. B. nach 30 Tagen).

## Nachtrag aus der Umsetzung

- Der Block „KI-Eingaben“ steht über den Tageskarten und ist in der Tages-, Wochen- und Monatsansicht sichtbar.
- „Passt“ löst die Einträge vom Auftrag (`AiJobId = null`) und löscht den Auftrag. Danach sind sie gewöhnliche Einträge.
- Ohne eingerichteten Anbieter wartet der Auftrag in 5-Minuten-Schritten. Das zählt nicht als Fehlschlag, und das 24-h-Limit greift dabei nicht.
