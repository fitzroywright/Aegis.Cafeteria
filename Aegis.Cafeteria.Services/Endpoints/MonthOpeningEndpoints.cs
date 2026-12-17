using Aegis.Cafeteria.Services.Workers;

namespace Aegis.Cafeteria.Services;

internal static class MonthOpeningEndpoints
{
    internal static void Map(WebApplication app)
    {
        app.MapPost("/api/month-opening/run", RunMonthOpeningAsync).RequireAuthorization("CafeteriaManagement");
        app.MapPost("/api/month-opening/recalculate", RecalculateMonthAsync).RequireAuthorization("CafeteriaManagement");
        app.MapPost("/api/month-closing/retry", RetryMonthCloseAsync).RequireAuthorization("CafeteriaManagement");

    }

    private static async Task<IResult> RunMonthOpeningAsync(int? year, int? month, MonthOpeningWorker worker, CancellationToken ct)
    {
        DateTime now = DateTime.Now;
        int selectedYear = year ?? now.Year;
        int selectedMonth = month ?? now.Month;
        if (selectedMonth is < 1 or > 12) return Results.BadRequest("Month must be 1-12.");
        return Results.Ok(new { created = await worker.EnsureMonthAsync(selectedYear, selectedMonth, ct), year = selectedYear, month = selectedMonth });
    }

    private static async Task<IResult> RecalculateMonthAsync(int? year, int? month, HttpContext http, MonthOpeningWorker worker, CancellationToken ct)
    {
        DateTime now = DateTime.Now;
        int selectedYear = year ?? now.Year;
        int selectedMonth = month ?? now.Month;
        if (selectedMonth is < 1 or > 12) return Results.BadRequest("Month must be 1-12.");
        try
        {
            MonthRecalculationResult result = await worker.RecalculateMonthAsync(selectedYear, selectedMonth, CafeteriaActor.Require(http), ct);
            return Results.Ok(result);
        }
        catch (InvalidOperationException exception)
        {
            return Results.Conflict(new { error = exception.Message });
        }
    }

    internal static async Task<IResult> RetryMonthCloseAsync(
        int? year,
        int? month,
        MonthClosingWorker worker,
        ILogger<MonthClosingWorker> logger,
        CancellationToken ct)
    {
        DateTime previous = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1).AddMonths(-1);
        int selectedYear = year ?? previous.Year;
        int selectedMonth = month ?? previous.Month;

        if (selectedYear < 2000 || selectedYear > 9999 || selectedMonth is < 1 or > 12)
        {
            return Results.BadRequest("A valid year and month are required.");
        }

        try
        {
            MonthCloseResult result = await worker.EnsureClosedAsync(selectedYear, selectedMonth, ct);
            return Results.Ok(result);
        }
        catch (MonthCloseConflictException exception)
        {
            return Results.Conflict(new { error = exception.Message });
        }
        catch (Exception exception) when (!ct.IsCancellationRequested)
        {
            logger.LogError(exception, "Manual month close failed for {Year}-{Month:D2}", selectedYear, selectedMonth);
            return Results.Text(
                $"Could not confirm month close for {selectedYear:D4}-{selectedMonth:D2}. Retry Month Close. " +
                "If it fails again, ask support to check the Cafeteria Services logs for this period.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

}
