using HouseofTutorAPI.Models;

namespace HouseofTutorAPI.Services
{
    // ============================================================
    // CLASS REMINDER SERVICE  (background service)
    //
    // Runs in the backend every 30 seconds and calls the shared
    // ClassReminderEngine (same logic as the controller safety
    // net in GET /api/Reminder/pending).
    //
    // STATIC OBSERVABILITY (read by GET /api/Reminder/diagnostics):
    //   LastRunAt  -> null means this service NEVER started
    //                 (usually: AddHostedService line missing
    //                  in Program.cs)
    //   LastError  -> last exception message, if any
    // ============================================================
    public class ClassReminderService : BackgroundService
    {
        // ===================== CONFIG =====================
        private const int PollSeconds = 30;
        // ================================================

        // ---- visible to GET /api/Reminder/diagnostics ----
        public static DateTime? LastRunAt;
        public static string? LastError;

        private readonly IServiceScopeFactory _scopeFactory;
        private readonly ILogger<ClassReminderService> _logger;

        public ClassReminderService(
            IServiceScopeFactory scopeFactory,
            ILogger<ClassReminderService> logger)
        {
            _scopeFactory = scopeFactory;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            // Seeing this line in the console proves the service
            // is registered and running.
            LastRunAt = DateTime.Now;
            LastError = null;

            _logger.LogInformation("Class Reminder Service started.");

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    LastRunAt = DateTime.Now;
                    LastError = null;

                    using var scope = _scopeFactory.CreateScope();

                    var db = scope.ServiceProvider
                        .GetRequiredService<HouseofTutorContext>();

                    await ClassReminderEngine.EnsureDueRemindersAsync(
                        db,
                        DateTime.Now,
                        _logger,
                        stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    LastError = ex.Message;

                    _logger.LogError(
                        ex,
                        "Error processing class reminders.");
                }

                // Lesson plan reminders. A problem here never stops the class reminders.
                try
                {
                    using var scope = _scopeFactory.CreateScope();
                    await scope.ServiceProvider.GetRequiredService<LessonReminders>()
                        .Run(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error processing lesson plan reminders.");
                }

                try
                {
                    await Task.Delay(
                        TimeSpan.FromSeconds(PollSeconds),
                        stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }
}