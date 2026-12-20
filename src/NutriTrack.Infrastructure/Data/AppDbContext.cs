using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using NutriTrack.Domain.Entities;

namespace NutriTrack.Infrastructure.Data;

public class AppDbContext : IdentityDbContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }

    public DbSet<FoodItem> FoodItems => Set<FoodItem>();
    public DbSet<MealEntry> MealEntries => Set<MealEntry>();
    public DbSet<UserGoal> UserGoals => Set<UserGoal>();
    public DbSet<AiSettings> AiSettings => Set<AiSettings>();
    public DbSet<AiFailure> AiFailures => Set<AiFailure>();
    public DbSet<AiMealJob> AiMealJobs => Set<AiMealJob>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(AppDbContext).Assembly);
    }
}
