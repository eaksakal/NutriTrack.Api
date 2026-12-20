using Microsoft.EntityFrameworkCore;
using NutriTrack.Api.Contracts.Meals;
using NutriTrack.Domain.Entities;
using NutriTrack.Infrastructure.Data;

namespace NutriTrack.Api.Services;

/// <summary>
/// Find-or-create fuer den globalen Lebensmittelkatalog. Frueher stand das nur im POST von
/// MealEndpoints; seit der KI-Warteschlange legt auch der Hintergrund-Worker Eintraege an, und
/// beide Wege muessen dieselbe Wiederverwendungsregel haben - sonst entstuenden Dubletten.
/// </summary>
public static class FoodItemCatalog
{
    /// <summary>
    /// Liefert den passenden bestehenden FoodItem oder legt einen neuen an (nur Add, kein
    /// SaveChanges - der Aufrufer speichert zusammen mit seinem Eintrag).
    /// Auch noch ungespeicherte FoodItems im Change Tracker zaehlen: legt der Worker in einem
    /// Auftrag zweimal dasselbe neue Lebensmittel an, entstuende sonst ein Zwilling.
    /// </summary>
    public static async Task<FoodItem> FindOrAddAsync(AppDbContext db, CreateMealEntryRequest request)
    {
        var barcode = string.IsNullOrWhiteSpace(request.Barcode) ? null : request.Barcode;
        var pending = db.FoodItems.Local.FirstOrDefault(f =>
            db.Entry(f).State == EntityState.Added
            && (barcode is null
                ? f.Name == request.FoodName && f.Brand == request.Brand && f.Barcode == null
                : f.Barcode == barcode)
            && HasSameNutrients(f, request));
        if (pending is not null)
            return pending;

        var foodItem = await FindReusableFoodItemAsync(db, request);

        if (foodItem is null)
        {
            foodItem = new FoodItem
            {
                Id = Guid.NewGuid(),
                Name = request.FoodName,
                Brand = request.Brand,
                // Leerstring zu null normalisieren: die Suche unten behandelt "kein Barcode"
                // als NULL, ein gespeichertes "" waere fuer sie unerreichbar und wuerde bei
                // jedem weiteren Eintrag eine Dublette erzeugen.
                Barcode = string.IsNullOrWhiteSpace(request.Barcode) ? null : request.Barcode,
                Calories = request.Calories,
                Protein = request.Protein,
                Carbohydrates = request.Carbohydrates,
                Fat = request.Fat,
                Fiber = request.Fiber,
                Sugar = request.Sugar,
                SaturatedFat = request.SaturatedFat,
                Sodium = request.Sodium,
                VitaminA = request.VitaminA,
                VitaminC = request.VitaminC,
                VitaminD = request.VitaminD,
                Calcium = request.Calcium,
                Iron = request.Iron,
                Potassium = request.Potassium,
                // CreatedAt/UpdatedAt bleiben UTC: technische Zeitstempel, die der Konverter in
                // SqliteConventions als UTC ueber den Round-Trip haelt. Nur die fachlichen
                // Felder Date/Time sind Lokalzeit (siehe LocalToday).
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            db.FoodItems.Add(foodItem);
        }

        return foodItem;
    }

    /// <summary>
    /// Liefert einen bestehenden FoodItem, der zum Request passt - oder null, wenn ein neuer
    /// Datensatz angelegt werden muss.
    /// </summary>
    private static async Task<FoodItem?> FindReusableFoodItemAsync(AppDbContext db, CreateMealEntryRequest request)
    {
        // Identitaet des Produkts: der Barcode, wo er vorliegt - er unterscheidet zwei Produkte
        // zuverlaessig, die zufaellig denselben Namen und dieselbe Marke tragen. Ohne Barcode
        // bleibt nur Name+Marke, dann aber auch nur gegen barcodelose Datensaetze: ein Eintrag mit
        // Barcode gehoert zu einem konkreten Produkt und darf nicht von einer freien Namenseingabe
        // getroffen werden.
        var candidates = string.IsNullOrWhiteSpace(request.Barcode)
            ? db.FoodItems.Where(f => f.Name == request.FoodName && f.Brand == request.Brand && f.Barcode == null)
            : db.FoodItems.Where(f => f.Barcode == request.Barcode);

        // Der Naehrwertvergleich passiert bewusst im Speicher: decimal liegt unter SQLite als TEXT
        // (siehe SqliteConventions), ein Vergleich in SQL waere ein Stringvergleich und wuerde
        // "0.50" und "0.5" faelschlich als verschieden werten.
        var matching = await candidates.ToListAsync();
        return matching.FirstOrDefault(f => HasSameNutrients(f, request));
    }

    /// <summary>
    /// Wiederverwendet wird ein Datensatz nur, wenn ALLE Naehrwerte exakt uebereinstimmen.
    /// </summary>
    // Frueher wurde allein ueber Name+Marke gesucht und die mitgeschickten Naehrwerte still
    // verworfen: wer einen Namen zuerst belegt, bestimmte damit die Werte fuer alle anderen
    // Nutzer, und eine zwischenzeitliche Korrektur bei OpenFoodFacts kam nie an. Weichen die
    // Werte ab, entsteht deshalb ein NEUER Datensatz, statt den bestehenden zu ueberschreiben -
    // sonst wuerden sich rueckwirkend auch die Eintraege aller anderen Nutzer aendern.
    // Die Tabelle laeuft dadurch nicht voll: identische Wiederholungen - der Normalfall, weil die
    // Werte aus derselben Quelle stammen - treffen weiterhin denselben Datensatz.
    // Bewusst ohne Toleranz: eine echte Korrektur (0.9 statt 1.0 g Fett) faellt kleiner aus als
    // jede Toleranz, die Tippfehler abfangen wuerde, und waere damit genau der Fall, den eine
    // Toleranz verschluckt.
    private static bool HasSameNutrients(FoodItem food, CreateMealEntryRequest request) =>
        food.Calories == request.Calories
        && food.Protein == request.Protein
        && food.Carbohydrates == request.Carbohydrates
        && food.Fat == request.Fat
        && food.Fiber == request.Fiber
        && food.Sugar == request.Sugar
        && food.SaturatedFat == request.SaturatedFat
        && food.Sodium == request.Sodium
        && food.VitaminA == request.VitaminA
        && food.VitaminC == request.VitaminC
        && food.VitaminD == request.VitaminD
        && food.Calcium == request.Calcium
        && food.Iron == request.Iron
        && food.Potassium == request.Potassium;
}
