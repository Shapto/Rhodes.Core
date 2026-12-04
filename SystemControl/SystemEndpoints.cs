namespace Rhodes.Core.SystemControl;

/// <summary>
/// The home page's SYSTEM panel: the laptop's vitals and the sleep, shut down and restart buttons.
/// Behind the access token like everything else.
/// </summary>
public static class SystemEndpoints
{
    public static void Map(WebApplication app)
    {
        app.MapGet("/system/status", async (SystemStatusReader statusReader, CancellationToken cancellationToken) => await statusReader.ReadAsync(cancellationToken));
        app.MapPost("/system/power", (PowerRequest powerRequest, PowerControl powerControl) =>
            powerControl.Request(powerRequest.Action) is { } errorText ? Results.BadRequest(errorText) : Results.Accepted());
    }
}
