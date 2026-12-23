using Weather.Api;
using Weather.Data;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddWeatherData(builder.Configuration);
builder.Services.AddHybridCache();
builder.Services.AddSingleton<IFlightStore, FlightStore>();
builder.Services.AddSingleton<FlightForecasts>();

var app = builder.Build();

app.MapGet("/forecast", async Task<IResult> (double latitude, double longitude, DateTimeOffset at,
    FlightForecasts forecasts, CancellationToken ct) =>
{
    var cell = GridCell.At(latitude, longitude);
    if (cell is null || at.UtcDateTime.Year is < 2 or > 9998)
    {
        return Results.BadRequest("Use a latitude of 17 to 43, a longitude of -64 to -32 and a valid forecast date.");
    }

    var forecast = await forecasts.ReadAsync(cell.Value, at.UtcDateTime, ct);
    return forecast is null
        ? Results.NotFound("Both forecast hours and all four pressure fields must be published.")
        : Results.Ok(forecast);
});

await app.RunAsync();
