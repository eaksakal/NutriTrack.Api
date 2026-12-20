using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace NutriTrack.Api.Tests.Infrastructure;

/// <summary>
/// Laesst einen Test unmittelbar vor einem SaveChanges eingreifen - etwa um eine Nutzeraktion
/// zu simulieren, die genau zwischen Lesen und Schreiben des Workers eintrifft. Ohne gesetzten
/// Hook wirkungslos.
/// </summary>
public sealed class BeforeSaveHook : SaveChangesInterceptor
{
    public Func<DbContext, Task>? Before { get; set; }

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        if (Before is { } hook && eventData.Context is { } context)
            await hook(context);
        return result;
    }
}
