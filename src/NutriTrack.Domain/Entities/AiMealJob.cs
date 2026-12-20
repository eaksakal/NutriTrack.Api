namespace NutriTrack.Domain.Entities;

/// <summary>
/// Eine Freitext-Eingabe, die im Hintergrund von der KI ausgewertet wird. Der Nutzer schickt ab und
/// muss nicht warten; ist keine KI erreichbar, versucht der Worker es spaeter erneut. Das Ergebnis
/// sind MealEntries mit NeedsReview = true, die auf der Startseite geprueft werden.
///
/// Anders als AiFailure traegt dieser Datensatz den Esstext - er IST die Eingabe des Nutzers, und
/// ohne ihn gaebe es nichts nachzuholen. Er gehoert dem Nutzer und verschwindet mit "Passt" oder
/// "Verwerfen".
/// </summary>
public class AiMealJob
{
    public Guid Id { get; set; }
    public string UserId { get; set; } = string.Empty;

    /// <summary>Zieltag der Einträge (lokal), wie ihn das Overlay mitgibt.</summary>
    public DateOnly Date { get; set; }

    /// <summary>Uhrzeit der Eingabe (lokal); wird zur Time der erzeugten Eintraege.</summary>
    public TimeOnly Time { get; set; }

    /// <summary>Die erste Eingabe, unabhaengig davon, wie weit der Verlauf spaeter gekuerzt wird.</summary>
    public string OriginalText { get; set; } = string.Empty;

    /// <summary>Gespraechsverlauf als JSON-Array aus { role, text }, hoechstens 10 Nachrichten.</summary>
    public string MessagesJson { get; set; } = "[]";

    public AiJobStatus Status { get; set; }
    public int Attempts { get; set; }

    /// <summary>UTC. Seit wann der aktuelle Anlauf wartet - Grundlage fuer das 24-h-Limit.</summary>
    public DateTime QueuedAt { get; set; }

    /// <summary>UTC. Frueheste Zeit fuer den naechsten Versuch.</summary>
    public DateTime NextAttemptAt { get; set; }

    public string? LastError { get; set; }
    public string? Question { get; set; }
    public string? Notice { get; set; }

    /// <summary>
    /// Wird bei jeder Nutzeraktion (Feedback, Retry) erhoeht. Der Worker merkt sich den Wert vor
    /// dem KI-Aufruf und verwirft sein Ergebnis, wenn er sich bis zum Schreiben geaendert hat.
    /// </summary>
    public int Revision { get; set; }

    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

public enum AiJobStatus
{
    Pending,
    Processing,
    Done,
    NeedsInput,
    Failed
}
