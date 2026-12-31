using HouseofTutorAPI.Models;
using Microsoft.EntityFrameworkCore;

namespace HouseofTutorAPI.Services;

/// <summary>
/// The Admin's settings, read at startup and replaced when the Admin saves them, so the many
/// rules that use them need no extra query. A change made by hand in SQL needs an API restart.
/// </summary>
public static class Limits
{
    public static AppSetting Current { get; private set; } = new();

    public static void Use(AppSetting settings) => Current = settings;

    public static async Task Load(IServiceProvider services)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<HouseofTutorContext>();
        Use(await db.AppSettings.AsNoTracking().SingleAsync());
    }
}
