namespace NutriTrack.Domain.Entities;

public class MealEntry
{
    public Guid Id { get; set; }
    public string UserId { get; set; } = string.Empty;
    public Guid FoodItemId { get; set; }
    public FoodItem FoodItem { get; set; } = null!;

    public decimal QuantityInGrams { get; set; }
    public MealType MealType { get; set; }
    public DateOnly Date { get; set; }
    public TimeOnly Time { get; set; }

    public DateTime CreatedAt { get; set; }

    /// <summary>Der KI-Auftrag, aus dem der Eintrag stammt, solange er noch nicht bestaetigt ist.</summary>
    public Guid? AiJobId { get; set; }

    /// <summary>Von der KI im Hintergrund angelegt und vom Nutzer noch nicht geprueft. Zaehlt
    /// trotzdem voll in die Summen (Entscheidung des Nutzers, Spec 2026-12-20).</summary>
    public bool NeedsReview { get; set; }
}

public enum MealType
{
    Breakfast,
    Lunch,
    Dinner,
    Snack
}
