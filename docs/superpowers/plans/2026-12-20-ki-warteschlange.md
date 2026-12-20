# KI-Warteschlange Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Die Freitext-Eingabe wird als Auftrag gespeichert. Der Server wertet ihn im Hintergrund aus, wiederholt bei Ausfall und legt „ungeprüfte“ Einträge an. Diese Einträge prüft der Nutzer auf der Startseite, gibt Feedback, bestätigt sie oder verwirft sie.

**Architecture:**
- Neue Entität `AiMealJob` in SQLite und zwei neue Felder an `MealEntry`.
- `AiJobProcessor` (scoped) verarbeitet genau einen fälligen Auftrag pro Aufruf. `AiJobWorker` (`BackgroundService`) ruft ihn in einer Schleife auf und wird durch `AiJobSignal` geweckt.
- Endpunkte unter `/api/ai/jobs`.
- Im Frontend: Eingabe nur noch einreihen, ein Panel „KI-Eingaben“ auf dem Dashboard, und ein Badge „prüfen“ an den Einträgen.

**Tech Stack:** .NET 10 Minimal API, EF Core 10 / SQLite, xUnit + WebApplicationFactory, React 19 + TypeScript + axios.

**Spec:** `docs/superpowers/specs/2026-12-20-ki-warteschlange-design.md`

## Global Constraints

- Max. 10 Nachrichten pro Verlauf, jede mit 1–2000 Zeichen.
- Backoff nach dem n-ten Fehlschlag: 1, 5, 15, 30 min, danach 60 min. Bei Quota (429) mindestens 30 min. `Failed`, sobald seit `QueuedAt` 24 h vergangen sind.
- Höchstens 20 offene Aufträge (nicht `Done`) pro Nutzer. Einreihen und Feedback verbrauchen je einen `AiRateLimiter`-Platz, Worker-Retries keinen.
- Ungeprüfte Einträge zählen in Summary und Period voll mit.
- Datum und Uhrzeit sind lokal (`DateTime.Now`). Technische Zeitstempel sind UTC mit `SqliteConventions.UtcDateTime`.
- Kein Esstext in `AiFailures` und in Logs.
- Quelldateien ohne BOM. Bestehende Kommentare sind deutsch ohne Umlaute, im UI-Text stehen Umlaute.
- **Abweichung vom Spec (Builder-Entscheidung):** `POST /api/ai/parse-meal` bleibt bestehen. Die UI nutzt ihn nicht mehr, aber 40 Tests sichern darüber `AiMealAssistant` ab. Das Panel steht oberhalb der Tageskarten und ist in allen Ansichten (Tag, Woche, Monat) sichtbar.

## Review Focus

1. Ein Auftrag, der während `Processing` Feedback bekommt oder gelöscht wird, darf keine Einträge schreiben (Test in Task 2).
2. Ein Retry nach einem Absturz darf keine doppelten Einträge erzeugen, weil alte Einträge des Auftrags vor dem Schreiben gelöscht werden (Test in Task 2, Feedback-Lauf).
3. Fremde Aufträge sind nicht sichtbar oder bedienbar und liefern 404 (Test in Task 3).
4. Eine KI-Menge außerhalb von (0, 10000] darf nicht in der DB landen. Der Posten wird übersprungen und in `Notice` genannt (Test in Task 2).
5. Kein Anbieter konfiguriert: Der Auftrag bleibt `Pending`, ohne Fehlschlag und ohne `Failed` (Test in Task 2).

---

### Task 1: Datenmodell und Migration

**Files:**
- Create: `src/NutriTrack.Domain/Entities/AiMealJob.cs`
- Create: `src/NutriTrack.Infrastructure/Data/Configurations/AiMealJobConfiguration.cs`
- Modify: `src/NutriTrack.Domain/Entities/MealEntry.cs`, `MealEntryConfiguration.cs`, `AppDbContext.cs`
- Create: Migration `AiMealJobs` (`dotnet ef migrations add AiMealJobs -p src/NutriTrack.Infrastructure -s src/NutriTrack.Infrastructure`)

**Interfaces – Produces:**
- `AiMealJob { Guid Id; string UserId; DateOnly Date; TimeOnly Time; string OriginalText; string MessagesJson; AiJobStatus Status; int Attempts; DateTime QueuedAt; DateTime NextAttemptAt; string? LastError; string? Question; string? Notice; int Revision; DateTime CreatedAt; DateTime UpdatedAt }`
- `enum AiJobStatus { Pending, Processing, Done, NeedsInput, Failed }` als String gespeichert.
- `MealEntry.AiJobId` (Guid?, FK `OnDelete SetNull`) und `MealEntry.NeedsReview` (bool).
- `DbSet<AiMealJob> AiMealJobs`. Index auf `(UserId, Status)` und auf `(Status, NextAttemptAt)`.

- [ ] Entitäten und Konfigurationen schreiben (DateTime-Felder mit `UtcDateTime`-Konverter).
- [ ] Migration erzeugen. `dotnet build` muss grün sein.
- [ ] Bestehende Tests laufen grün (`dotnet test`).
- [ ] Commit.

### Task 2: Verarbeitung (Processor, Assistent-Optionen, Food-Katalog)

**Files:**
- Create: `src/NutriTrack.Api/Services/FoodItemCatalog.cs` mit Find-or-create aus `MealEndpoints`.
- Create: `src/NutriTrack.Api/Services/AiJobProcessor.cs`, `AiJobSignal.cs`, `AiJobWorker.cs`
- Modify: `AiMealAssistant.cs`, `MealEndpoints.cs`, `Program.cs`
- Test: `tests/NutriTrack.Api.Tests/AiJobProcessorTests.cs`; die Factory setzt `AiJobs:WorkerEnabled=false`.

**Interfaces – Produces:**
- `static Task<FoodItem> FoodItemCatalog.FindOrAddAsync(AppDbContext db, CreateMealEntryRequest request)`: prüft auch `db.FoodItems.Local` und ruft nicht `SaveChanges` auf.
- `record AiParseOptions(DateTime ReferenceLocalTime, Guid? ExcludeJobId, bool Background)`
- `AiMealAssistant.ParseAsync(messages, userId, ct, AiParseOptions? options = null)`. Der Verlauf bezieht sich auf `ReferenceLocalTime` und schließt Einträge mit `AiJobId == ExcludeJobId` aus. Bei `Background` hängt er einen Hinweis an den Verlaufsblock: Eingabezeit, Hintergrundauswertung, und lieber schätzen als nachfragen.
- `AiJobProcessor.ProcessNextAsync(CancellationToken) -> Task<bool>`: gibt `true` zurück, wenn ein Auftrag angefasst wurde.
- `AiJobProcessor.ResetStuckAsync()`: setzt `Processing` auf `Pending` zurück.
- `AiJobProcessor.NextDelay(int attempts, bool quota) -> TimeSpan` (statisch)
- `AiJobSignal.Notify()` und `AiJobSignal.WaitAsync(TimeSpan, CancellationToken)`

Ablauf von `ProcessNextAsync`:
1. Den ältesten fälligen `Pending`-Auftrag holen, `Processing` setzen und speichern. Dabei `Revision` merken.
2. Ist kein Anbieter konfiguriert (`MissingSetting`): `Pending` setzen, `NextAttemptAt = jetzt + 5 min`, ohne Attempts.
3. Sonst `ParseAsync` mit den Options aufrufen.
4. Den Auftrag neu laden. Fehlt er oder hat sich `Revision` geändert, das Ergebnis verwerfen und `true` zurückgeben.
5. Erfolg mit Items:
   - Alte Einträge des Auftrags löschen.
   - Pro Item einen Eintrag mit `NeedsReview=true` anlegen:
     - `history` → `FoodItemId` des Quell-Eintrags des Nutzers (fehlt er, auf `Estimate` zurückfallen)
     - sonst Kandidat 0
     - sonst `Estimate`
     - Ungültige Mengen überspringen und in `Notice` nennen.
   - Assistenten-Nachricht „Erfasst: …“ anhängen, auf 10 kürzen, Status `Done`.
6. Frage: Assistenten-Nachricht anhängen, `Question` setzen, Status `NeedsInput`.
7. `AiException`: über `AiFailureRecorder` protokollieren, `Attempts++`, `LastError` setzen. Liegt `QueuedAt` ≥ 24 h zurück, Status `Failed`. Sonst `Pending` und `NextAttemptAt = jetzt + NextDelay`.

- [ ] Tests schreiben:
  - `Process_CreatesUnreviewedEntries_CountedInSummary`: Summary `totalEntries` = 1, `needsReview` = true
  - `Process_WithQuestion_SetsNeedsInput`
  - `Process_WhenProviderFails_SchedulesRetry`: Attempts = 1, `NextAttemptAt` > jetzt, keine Einträge
  - `Process_AfterTwentyFourHours_MarksFailed`: `QueuedAt` per DB auf −25 h setzen
  - `Process_DiscardsResult_WhenJobChangedDuringCall`: Der Responder erhöht `Revision` über einen eigenen Scope, danach keine Einträge.
  - `Process_SkipsInvalidQuantity_AndNamesIt`
  - `NextDelay_FollowsBackoff`: 1→1 min, 2→5, 3→15, 4→30, 5→60, quota(1)→30
- [ ] Tests laufen lassen: sie schlagen fehl.
- [ ] Implementieren. Den Worker nur registrieren, wenn `AiJobs:WorkerEnabled` ≠ false. Signal-Wartezeit 15 s.
- [ ] `dotnet test`: alles grün.
- [ ] Commit.

### Task 3: Endpunkte `/api/ai/jobs`

**Files:**
- Create: `src/NutriTrack.Api/Endpoints/AiJobEndpoints.cs`, `Contracts/Ai/AiJobContracts.cs`
- Modify: `Contracts/Meals/MealEntryResponse.cs` (`NeedsReview`, `AiJobId`), `MealEndpoints.MapToResponse`, `Program.cs`
- Test: `tests/NutriTrack.Api.Tests/AiJobEndpointTests.cs`

**Interfaces – Produces (JSON, camelCase):**
- `POST /api/ai/jobs { date?: "yyyy-MM-dd", text }` → `202 AiJobResponse`. Fehler:
  - `400` bei leerem Text oder mehr als 2000 Zeichen
  - `429` bei Limiter-Überschreitung oder mehr als 20 offenen Aufträgen
- `GET /api/ai/jobs` → `AiJobResponse[]`. Enthalten sind alle Aufträge außer `Done` sowie `Done`-Aufträge, die keine Einträge oder ungeprüfte Einträge haben. Sortiert nach `CreatedAt` absteigend.
- `POST /api/ai/jobs/{id}/feedback { text }` → `200`. Hängt eine Nutzer-Nachricht an, kürzt auf 10, setzt `Pending`, `Attempts=0`, `QueuedAt=NextAttemptAt=jetzt`, `Revision++`, `Question=null` und ruft `Signal` auf.
- `POST /api/ai/jobs/{id}/confirm` → `204`. Setzt für die Einträge `NeedsReview=false` und `AiJobId=null` und löscht den Auftrag.
- `POST /api/ai/jobs/{id}/retry` → `200` (nur bei `Failed`, sonst `409`)
- `DELETE /api/ai/jobs/{id}` → `204`. Löscht die Einträge mit dieser `AiJobId` und den Auftrag.
- `AiJobResponse { id, date, time, originalText, status, question, lastError, notice, attempts, nextAttemptAt, entries: MealEntryResponse[] }`
- Alle Endpunkte geben bei fremden oder unbekannten IDs `404` zurück.

- [ ] Tests schreiben:
  - `Enqueue_ReturnsAccepted_AndListsPendingJob`
  - `Enqueue_WithEmptyText_Returns400`
  - `Enqueue_WithTwentyOpenJobs_Returns429`
  - `Feedback_RequeuesAndReplacesEntries`: zweite Verarbeitung → nur neue Einträge; der zweite Gemini-Request enthält „Erfasst:“
  - `Confirm_ClearsReviewAndHidesJob`
  - `Delete_RemovesJobAndEntries`
  - `Retry_OnlyForFailed`
  - `OtherUser_Gets404`
- [ ] Tests laufen lassen: sie schlagen fehl. Dann implementieren. `dotnet test` grün. Commit.

### Task 4: Frontend

**Files:**
- Create: `NutriTrack.Web/src/api/aiJobs.ts`, `NutriTrack.Web/src/components/AiJobsPanel.tsx`
- Modify: `api/meals.ts` (`needsReview?`, `aiJobId?`), `pages/AiEntryPage.tsx`, `pages/DashboardPage.tsx`, `App.css`

Inhalte:
- **`AiEntryPage`:** nur noch Textfeld und „Senden“ → `aiJobsApi.enqueue(date, text)`. Danach `onDone()` bzw. `navigate('/')`. Bei einem Fehler bleibt der Text im Feld.
- **`AiJobsPanel` (Props `jobs`, `onChanged`, `onJump(date)`):** eine Karte pro Auftrag. Pro Status:
  - `Pending`/`Processing`: „wird ausgewertet …“, bei Attempts > 0 „KI nicht erreichbar, nächster Versuch hh:mm“
  - `Done`: Postenliste, Summe in kcal, Knöpfe [Passt] [Rückmeldung an KI] [Verwerfen]
  - `NeedsInput`: die Frage, dazu [Antworten] [Verwerfen]
  - `Failed`: [Erneut versuchen] [Verwerfen]

  Das Datum wird als „heute“, „gestern“ oder „Mo 14.12.“ angezeigt und ist ein Link für `onJump`. Feedback läuft über ein Inline-Textfeld mit dem Hinweis, dass manuelle Änderungen ersetzt werden.
- **Dashboard:**
  - `loadJobs()` beim Start und nach jeder Aktion.
  - Solange ein Auftrag `Pending` oder `Processing` ist, alle 10 s `loadJobs` und `loadSummary(false)`. Bei `visibilitychange` (sichtbar) beides neu laden.
  - Das Panel steht über den Summary-Karten.
  - Badge „prüfen“ an Einträgen mit `needsReview`.
  - `onSaved` des Overlays lädt auch die Aufträge.

- [ ] Implementieren.
- [ ] `npm run build` und `npm run lint` müssen grün sein.
- [ ] Lokal gegen die API klicken: einreihen → Karte → Einträge mit Badge → Passt.
- [ ] Commit im Web-Repo.

### Task 5: Spec nachziehen, Review, Deploy

- [ ] Spec: Abweichungen eintragen (parse-meal bleibt, Panel-Ort, Confirm löst den Auftrag).
- [ ] Ein frischer Reviewer prüft beide Repos.
- [ ] `scripts/deploy.sh` ausführen. `/api/health` muss ok sein und die Migration im Log stehen.
