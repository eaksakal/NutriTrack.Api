using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using NutriTrack.Domain.Entities;

namespace NutriTrack.Infrastructure.Data.Configurations;

public class AiMealJobConfiguration : IEntityTypeConfiguration<AiMealJob>
{
    public void Configure(EntityTypeBuilder<AiMealJob> builder)
    {
        builder.HasKey(j => j.Id);

        builder.Property(j => j.UserId).HasMaxLength(450).IsRequired();
        builder.Property(j => j.OriginalText).IsRequired().HasMaxLength(2000);
        builder.Property(j => j.MessagesJson).IsRequired();
        builder.Property(j => j.Status).HasConversion<string>().HasMaxLength(20);
        builder.Property(j => j.LastError).HasMaxLength(200);
        builder.Property(j => j.Question).HasMaxLength(2000);
        builder.Property(j => j.Notice).HasMaxLength(1000);

        // Konkurrenz-Token: Speichert der Worker sein Ergebnis, waehrend der Nutzer schon Feedback
        // geschickt hat, scheitert das Update statt das Feedback zu ueberschreiben.
        builder.Property(j => j.Revision).IsConcurrencyToken();

        builder.Property(j => j.QueuedAt).HasConversion(SqliteConventions.UtcDateTime);
        builder.Property(j => j.NextAttemptAt).HasConversion(SqliteConventions.UtcDateTime);
        builder.Property(j => j.CreatedAt).HasConversion(SqliteConventions.UtcDateTime);
        builder.Property(j => j.UpdatedAt).HasConversion(SqliteConventions.UtcDateTime);

        // Startseite: "alle offenen Auftraege dieses Nutzers". Worker: "naechster faelliger".
        builder.HasIndex(j => new { j.UserId, j.Status });
        builder.HasIndex(j => new { j.Status, j.NextAttemptAt });
    }
}
