using NutriTrack.Api.Contracts.Meals;

namespace NutriTrack.Api.Contracts.Ai;

public class EnqueueAiJobRequest
{
    /// <summary>Zieltag; ohne Angabe heute (lokal).</summary>
    public DateOnly? Date { get; set; }
    public string Text { get; set; } = string.Empty;
}

public class AiJobFeedbackRequest
{
    public string Text { get; set; } = string.Empty;
}

public class AiJobResponse
{
    public Guid Id { get; set; }
    public DateOnly Date { get; set; }
    public TimeOnly Time { get; set; }
    public string OriginalText { get; set; } = string.Empty;

    /// <summary>"Pending", "Processing", "Done", "NeedsInput" oder "Failed".</summary>
    public string Status { get; set; } = string.Empty;
    public string? Question { get; set; }
    public string? LastError { get; set; }
    public string? Notice { get; set; }
    public int Attempts { get; set; }
    public DateTime NextAttemptAt { get; set; }
    public DateTime CreatedAt { get; set; }

    /// <summary>Die (ungeprueften) Eintraege dieses Auftrags, ueber alle Tage hinweg - die
    /// Startseite zeigt sie auch dann, wenn gerade ein anderer Tag offen ist.</summary>
    public List<MealEntryResponse> Entries { get; set; } = [];
}
