using HouseofTutorAPI.Services;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Models;

/// <summary>Every saved class request and schedule row uses <see cref="SlotFormat"/>.</summary>
public partial class HouseofTutorContext
{
    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        FormatSlots();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess,
        CancellationToken cancellationToken = default)
    {
        FormatSlots();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    private void FormatSlots()
    {
        foreach (var entry in ChangeTracker.Entries())
        {
            if (entry.State is not (EntityState.Added or EntityState.Modified)) continue;

            switch (entry.Entity)
            {
                case Request r:
                    (r.Day, r.Time) = (SlotFormat.Day(r.Day), SlotFormat.Time(r.Time));
                    break;
                case Schedule s:
                    (s.Day, s.Time) = (SlotFormat.Day(s.Day), SlotFormat.Time(s.Time));
                    break;
                case StudentSchedule s:
                    (s.Day, s.Time) = (SlotFormat.Day(s.Day), SlotFormat.Time(s.Time));
                    break;
            }
        }
    }
}
